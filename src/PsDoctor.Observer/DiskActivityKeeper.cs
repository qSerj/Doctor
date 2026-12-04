using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PsDoctor.Core.Observation;
using PsDoctor.Infrastructure.Observation;

namespace PsDoctor.Observer;

internal sealed class DiskActivityKeeper : IDisposable
{
    public const int HistoryHours = 7 * 24;
    private const int MaxDailyBytes = 16 * 1024 * 1024;
    private const int MaxJournalBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly string directory;
    private readonly int[]? selected;
    private readonly DiskCaptureQueue captures;
    private readonly bool autoCapture;
    private readonly bool enabled;
    private readonly CancellationTokenSource stop = new();
    private Reading status = new(DiskTelemetryStates.Waiting, null, []);
    private string? lastJournal;

    public DiskActivityKeeper(string sessions, DiskTelemetrySettings settings)
    {
        directory = settings.Directory ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sessions)) ?? sessions, "disks");
        selected = settings.Disks;
        enabled = settings.Enabled;
        autoCapture = enabled && settings.AutoCapture;
        captures = new DiskCaptureQueue(sessions);
        if (!enabled) status = status with { State = DiskTelemetryStates.Disabled };
        if (selected is not null) status = status with { Disks = selected };
    }

    public void Start()
    {
        _ = Task.Run(() => SweepPeriodicallyAsync(stop.Token));
        if (enabled) _ = Task.Run(async () =>
        {
            try { await CollectAsync(stop.Token); }
            catch (Exception e)
            {
                Volatile.Write(ref status, new Reading(DiskTelemetryStates.Unavailable, $"Сбор прерван: {e.Message}", selected ?? []));
            }
        });
    }

    // Провайдер WMI может ещё возвращаться из запроса. Для остановки Observer ждать его не требуется.
    public void Dispose() => stop.Cancel();

    public DiskTelemetrySnapshot Snapshot(int hours)
    {
        var now = DateTimeOffset.UtcNow;
        var current = Volatile.Read(ref status);
        var from = now.AddHours(-hours);
        var minutes = new List<DiskMinute>();
        var error = current.Error;
        for (var day = from.Date; day <= now.Date; day = day.AddDays(1))
        {
            try
            {
                var path = DayFile(day);
                if (!File.Exists(path)) continue;
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length > MaxDailyBytes)
                {
                    error ??= "Дневной журнал превысил предел размера";
                    continue;
                }
                using var reader = new StreamReader(file);
                while (reader.ReadLine() is { } line)
                {
                    DiskMinute[]? rows;
                    if (line.Length == 0) continue;
                    try { rows = JsonSerializer.Deserialize<DiskMinute[]>(line, ObservationJson.Options); }
                    catch (JsonException) { continue; } // Последняя строка ещё может дописываться.
                    if (rows is not null) minutes.AddRange(rows.Where(row => row is not null && row.At > from && row.At <= now
                        && (selected is null || selected.Contains(row.Disk))));
                }
            }
            catch (Exception e) when (DiskJournalRetention.IsStorageError(e))
            {
                error ??= $"Не удалось прочитать дисковый журнал: {e.Message}";
            }
        }
        var helper = enabled ? captures.ActiveHelper : null;
        return new DiskTelemetrySnapshot(Environment.MachineName, current.State, error,
            current.Disks.Concat(minutes.Select(row => row.Disk)).Distinct().Order().ToArray(),
            minutes.OrderBy(row => row.At).ToArray(), now, captures.History(from), helper is not null, autoCapture,
            autoCapture ? helper?.DiskProcessState ?? "waiting" : null, autoCapture ? helper?.DiskProcessError : null);
    }

    public (DiskCaptureResult? Capture, string? Error) Capture(DiskCaptureRequest request)
    {
        if (!enabled) return (null, ObserverErrors.DiskMonitoringDisabled);
        if (!Volatile.Read(ref status).Disks.Contains(request.Disk))
            return (null, ObserverErrors.DiskNotMonitored);
        return captures.Request(request.Disk, request.Seconds);
    }

    public DiskCaptureResult? FindCapture(string id) => captures.Find(id);

    private async Task CollectAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Volatile.Write(ref status, new Reading(DiskTelemetryStates.Unavailable, "Счётчики дисков доступны в Windows", []));
            return;
        }

        using var timer = new PeriodicTimer(Interval);
        var totals = new Dictionary<int, Totals>();
        var previous = new Dictionary<int, PhysicalDiskCounters>();
        var last = Stopwatch.GetTimestamp();
        var lastAt = DateTimeOffset.UtcNow;
        var startAt = lastAt;
        var haveBaseline = false;
        string? storageError = null;
        try
        {
            do
            {
                Dictionary<int, PhysicalDiskCounters> raw;
                string? error = null;
                try { raw = PhysicalDiskCounters.Read(); }
                catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException)
                {
                    raw = [];
                    error = $"Не удалось прочитать счётчики Windows: {e.Message}";
                }
                cancellationToken.ThrowIfCancellationRequested();
                var current = selected is null ? raw : raw.Where(x => selected.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
                var known = selected ?? current.Keys.Concat(totals.Keys).Concat(previous.Keys).Distinct().Order().ToArray();
                if (current.Count == 0) error ??= "Windows не вернула счётчики выбранных дисков";
                var now = DateTimeOffset.UtcNow;
                var stamp = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(last, stamp);
                var continuous = elapsed > TimeSpan.Zero && elapsed <= Interval * 2
                    && Math.Abs((now - lastAt - elapsed).TotalSeconds) < Interval.TotalSeconds;
                if (haveBaseline && !continuous)
                {
                    Flush(lastAt);
                    startAt = now;
                }
                if (haveBaseline)
                {
                    foreach (var disk in known)
                    {
                        if (!totals.TryGetValue(disk, out var total)) totals.Add(disk, total = new Totals());
                        var delta = continuous && current.TryGetValue(disk, out var snapshot) && previous.TryGetValue(disk, out var before)
                            ? snapshot.Since(before)
                            : null;
                        if (delta is null) total.Missing++;
                        else total.Add(delta, elapsed.TotalSeconds);
                    }
                }
                if (now - startAt >= TimeSpan.FromMinutes(1))
                {
                    Flush(now);
                    startAt = now;
                }
                Volatile.Write(ref status, new Reading(error is null && storageError is null
                    ? DiskTelemetryStates.Recording : DiskTelemetryStates.Unavailable, error ?? storageError, known));
                previous = current;
                last = stamp;
                lastAt = now;
                haveBaseline = true;
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }

        void Flush(DateTimeOffset at)
        {
            if (totals.Count == 0) return;
            try
            {
                Store(at, totals);
                storageError = null;
            }
            catch (Exception e) when (DiskJournalRetention.IsStorageError(e)) { storageError = $"Дисковый журнал: {e.Message}"; }
            totals.Clear();
        }
    }

    private void Store(DateTimeOffset now, Dictionary<int, Totals> totals)
    {
        Directory.CreateDirectory(directory);
        var path = DayFile(now.UtcDateTime);
        var line = JsonSerializer.Serialize(totals.Select(item => item.Value.Row(item.Key, now)).ToArray(), ObservationJson.Options);
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (length + Encoding.UTF8.GetByteCount(line) + 2 * Environment.NewLine.Length > MaxDailyBytes)
            throw new IOException("дневной журнал превысил предел размера");
        using (var output = EtwFiles.OpenAppend(path))
        {
            // После принудительной остановки последняя строка могла остаться неполной.
            if (lastJournal != path && length > 0) output.WriteLine();
            output.WriteLine(line);
        }
        lastJournal = path;
        SweepMinutes(now);
    }

    private async Task SweepPeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            do
            {
                var now = DateTimeOffset.UtcNow;
                try { SweepMinutes(now); }
                catch (Exception e) when (DiskJournalRetention.IsStorageError(e)) { }
                try { captures.Sweep(now); }
                catch (Exception e) when (DiskJournalRetention.IsStorageError(e)) { }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void SweepMinutes(DateTimeOffset now) => DiskJournalRetention.Trim(directory, "disk-minutes-*.jsonl",
        file => DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file.Name)["disk-minutes-".Length..],
            "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        now.UtcDateTime.AddHours(-HistoryHours), MaxJournalBytes);

    private string DayFile(DateTime day) => Path.Combine(directory,
        "disk-minutes-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    private sealed record Reading(string State, string? Error, int[] Disks);

    private sealed class Totals
    {
        public int Missing { get; set; }
        private double seconds, peak, busySeconds, busySampleSeconds;
        private long read, written, reads, writes;
        private int samples;

        public void Add(PhysicalDiskDelta delta, double elapsed)
        {
            seconds += elapsed;
            read += delta.ReadBytes;
            written += delta.WrittenBytes;
            reads += delta.Reads;
            writes += delta.Writes;
            peak = Math.Max(peak, delta.WrittenBytes / elapsed);
            if (delta.BusyFraction is { } busy)
            {
                busySeconds += busy * elapsed;
                busySampleSeconds += elapsed;
            }
            samples++;
        }

        public DiskMinute Row(int disk, DateTimeOffset at) => new(disk, at, seconds, read, written, reads, writes, peak, Missing, samples,
            busySampleSeconds > 0 ? busySeconds : null, busySampleSeconds > 0 ? busySampleSeconds : null);
    }
}
