using System.Text.Json;
using PsDoctor.Core.Observation;

namespace PsDoctor.Observer;

internal sealed record DiskCaptureCommand(string Id, int Disk, int Seconds, string Origin,
    DateTimeOffset At, int ObserverPid, int HelperPid)
{
    public DiskCaptureResult Result(string state, string? reason = null) => new(Id, Disk, At, state, Origin, reason);
}

/// <summary>Отдельный канал того же помощника. Команда не содержит путей, имён сессий Windows или аргументов.</summary>
internal sealed class DiskCaptureQueue(string sessions)
{
    private const int DailyManualLimit = 12;
    private const int MaxReportBytes = 128 * 1024;
    private const int MaxReportsBytes = 8 * 1024 * 1024;
    private readonly Lock gate = new();
    private string DirectoryPath => Path.Combine(EtwFiles.Directory(sessions), "disk-captures");
    private string CommandPath => Path.Combine(DirectoryPath, "request.json");

    public EtwHeartbeat? ActiveHelper => Helper();

    public (DiskCaptureResult? Capture, string? Error) Request(int disk, int seconds)
    {
        lock (gate)
        {
            if (Helper() is not { } helper) return (null, ObserverErrors.EtwUnavailable);
            var now = DateTimeOffset.UtcNow;
            var history = History(now.AddDays(-1), helper);
            if (history.Any(item => item.State is "queued" or "running")) return (null, ObserverErrors.DiskCapturePending);
            if (history.Count(item => item.Origin == "manual") >= DailyManualLimit)
                return (null, ObserverErrors.DiskCaptureLimit);
            var command = new DiskCaptureCommand(Guid.NewGuid().ToString("N"), disk, seconds, "manual", now,
                Environment.ProcessId, helper.Pid);
            try
            {
                var previous = ReadCommand();
                if (previous is not null && (ReadResult(previous.Id) is null or { State: "queued" or "running" }))
                    Save(previous.Result("failed", "Захват прерван или помощник не подтвердил запуск."));
                EtwFiles.WriteAtomically(CommandPath, command);
            }
            catch (Exception e) when (StorageError(e)) { return (null, ObserverErrors.DiskCaptureNotStored); }
            return (command.Result("queued"), null);
        }
    }

    public DiskCaptureResult[] History(DateTimeOffset from) => History(from, Helper());

    private DiskCaptureResult[] History(DateTimeOffset from, EtwHeartbeat? helper)
    {
        var items = new Dictionary<string, DiskCaptureResult>(StringComparer.Ordinal);
        if (Directory.Exists(DirectoryPath))
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(DirectoryPath, "capture-*.json"))
                {
                    if (File.GetLastWriteTimeUtc(path) < from.UtcDateTime.AddMinutes(-5)) continue;
                    if (Read<DiskCaptureResult>(path) is { } result && ValidId(result.Id) && result.At >= from)
                        items[result.Id] = result;
                }
            }
            catch (Exception e) when (StorageError(e)) { }
        }
        if (ReadCommand() is { } command && command.At >= from)
            items[command.Id] = CurrentResult(command, items.GetValueOrDefault(command.Id), helper);
        return items.Values.OrderByDescending(item => item.At).ToArray();
    }

    public DiskCaptureCommand? ReadCommand() => Read<DiskCaptureCommand>(CommandPath) is { } command
        && ValidId(command.Id) && command.Seconds is >= 15 and <= 120 && command.Disk >= 0
        && command.Origin is "manual" or "automatic" ? command : null;

    public DiskCaptureResult? ReadResult(string id) => ValidId(id) ? Read<DiskCaptureResult>(ResultPath(id)) : null;

    public DiskCaptureResult? Find(string id)
    {
        var stored = ReadResult(id);
        if (ReadCommand() is not { } command || command.Id != id) return stored;
        return CurrentResult(command, stored, Helper());
    }

    private static DiskCaptureResult CurrentResult(DiskCaptureCommand command, DiskCaptureResult? stored, EtwHeartbeat? helper)
    {
        if (stored is { State: not ("queued" or "running") }) return stored;
        var active = helper?.Pid == command.HelperPid &&
            DateTimeOffset.UtcNow - command.At <= TimeSpan.FromSeconds(command.Seconds + 20);
        return active ? stored ?? command.Result("queued")
            : command.Result("failed", "Захват прерван или помощник не подтвердил запуск.");
    }

    public void Save(DiskCaptureResult result)
    {
        if (!ValidId(result.Id)) return;
        EtwFiles.WriteAtomically(ResultPath(result.Id), result);
        TrimReports(DateTimeOffset.UtcNow);
    }

    public void Sweep(DateTimeOffset now)
    {
        TrimReports(now);
        DiskJournalRetention.Trim(DirectoryPath, "*.tmp", file =>
        {
            var parts = file.Name.Split('.');
            return parts is ["request", "json", var id, "tmp"] && ValidId(id) ||
                   parts is [var capture, "json", var suffix, "tmp"] &&
                   capture.StartsWith("capture-", StringComparison.Ordinal) && ValidId(capture["capture-".Length..]) && ValidId(suffix);
        }, now.UtcDateTime.AddHours(-1), long.MaxValue);
    }

    private void TrimReports(DateTimeOffset now) => DiskJournalRetention.Trim(DirectoryPath, "capture-*.json",
        file => ValidId(Path.GetFileNameWithoutExtension(file.Name)["capture-".Length..]),
        now.UtcDateTime.AddDays(-7), MaxReportsBytes);

    private string ResultPath(string id) => Path.Combine(DirectoryPath, $"capture-{id}.json");
    private static bool ValidId(string? id) => Guid.TryParseExact(id, "N", out _);

    private EtwHeartbeat? Helper() => EtwBridge.ReadHeartbeat(sessions) is { } heartbeat
        && DateTime.UtcNow - heartbeat.TimeUtc is { TotalSeconds: >= -2 and <= 10 } ? heartbeat : null;

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return file.Length <= MaxReportBytes ? JsonSerializer.Deserialize<T>(file, ObservationJson.Options) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static bool StorageError(Exception e) => DiskJournalRetention.IsStorageError(e);
}
