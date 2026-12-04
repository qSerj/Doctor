using PsDoctor.Core.Observation;

namespace PsDoctor.Observer;

internal sealed class DiskWriter(int pid, string name, string? imagePath = null, string? commandLine = null,
    DateTimeOffset? startedAt = null, int? parentPid = null)
{
    public static DiskWriter Unknown { get; } = new(-1, "(процесс неизвестен)");
    public static DiskWriter Unranked { get; } = new(-1, "(предел учёта процессов)");
    public int Pid { get; } = pid;
    public string Name { get; } = name;
    public string? ImagePath { get; private set; } = imagePath;
    public string? CommandLine { get; private set; } = commandLine;
    public DateTimeOffset? StartedAt { get; } = startedAt;
    public int? ParentPid { get; private set; } = parentPid;

    public void AddRundown(string? image, string? command, int? parent)
    {
        ImagePath ??= image;
        CommandLine ??= command;
        ParentPid ??= parent;
    }
}

/// <summary>Секундные суммы записи хранятся в памяти. На диск попадают только выбранные эпизоды.</summary>
internal sealed class DiskWriteEpisodes(DateTimeOffset started)
{
    private const int HistorySeconds = 120;
    private const int WritersPerSecond = 256;
    private const long BurstBytes = 64L * 1024 * 1024;
    private const long SustainedBytes = 16L * 1024 * 1024;
    private readonly SortedDictionary<long, Bucket> seconds = [];
    private readonly Dictionary<(int Disk, string Image), DateTimeOffset> saved = [];
    private DateTimeOffset nextReport;
    private long latestSecond = long.MinValue + HistorySeconds;
    private Bucket? latestBucket;
    private long bufferedBytes;

    public void Add(DateTimeOffset at, int disk, DiskWriter writer, int bytes)
    {
        if (bytes <= 0) return;
        var second = at.ToUnixTimeSeconds();
        if (second <= latestSecond - HistorySeconds) return;
        var bucket = latestSecond == second ? latestBucket : seconds.GetValueOrDefault(second);
        if (bucket is null)
        {
            ForgetBefore(second - HistorySeconds + 1);
            seconds.Add(second, bucket = new Bucket());
        }
        if (second >= latestSecond)
        {
            latestSecond = second;
            latestBucket = bucket;
        }
        var key = (disk, writer);
        if (bucket.Writes.Count >= WritersPerSecond && !bucket.Writes.ContainsKey(key))
            key = (disk, DiskWriter.Unranked);
        bucket.Writes[key] = bucket.Writes.GetValueOrDefault(key).Add(bytes);
        bucket.Bytes += bytes;
        bufferedBytes += bytes;
    }

    public DiskCaptureResult? Take(DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - HistorySeconds + 1;
        ForgetBefore(cutoff);
        if (now < nextReport || bufferedBytes < SustainedBytes) return null;

        var writers = new Dictionary<(int Disk, DiskWriter Writer), Window>();
        foreach (var (second, bucket) in seconds)
        {
            foreach (var (key, sum) in bucket.Writes)
            {
                if (!writers.TryGetValue(key, out var window)) writers.Add(key, window = new Window());
                window.Add(second, sum);
            }
        }

        foreach (var key in saved.Where(item => item.Value <= now).Select(item => item.Key).ToArray())
            saved.Remove(key);
        var candidate = writers.Where(item => item.Value.Significant &&
                !saved.ContainsKey((item.Key.Disk, item.Key.Writer.ImagePath ?? item.Key.Writer.Name)))
            .OrderByDescending(item => item.Value.Peak >= BurstBytes)
            .ThenByDescending(item => item.Value.Bytes).FirstOrDefault();
        if (candidate.Value is not { } episode) return null;

        var (disk, writer) = candidate.Key;
        var onDisk = writers.Where(item => item.Key.Disk == disk).ToArray();
        var totals = onDisk.Select(item => item.Value);
        var otherWriters = onDisk.Where(item => item.Key.Writer != writer).OrderByDescending(item => item.Value.Bytes).Take(14);
        var known = new[] { Row(writer, episode, true) }.Concat(otherWriters.Select(item => Row(item.Key.Writer, item.Value, false))).ToArray();
        var unknown = onDisk.Where(item => item.Key.Writer == DiskWriter.Unknown).Sum(item => item.Value.Bytes);
        var unranked = onDisk.Where(item => item.Key.Writer == DiskWriter.Unranked).Sum(item => item.Value.Bytes);
        var burst = episode.Peak >= BurstBytes;
        var at = burst ? episode.PeakAt : episode.Timeline[^1].At;
        var from = DateTimeOffset.FromUnixTimeSeconds(Math.Max(cutoff, started.ToUnixTimeSeconds()));
        saved[(disk, writer.ImagePath ?? writer.Name)] = now.AddMinutes(10);
        nextReport = now.AddMinutes(1);
        return new DiskCaptureResult(Guid.NewGuid().ToString("N"), disk, at, "complete", "automatic",
            burst ? "Всплеск записи за 5 секунд." : "Продолжительная запись за последние 2 минуты.",
            Seconds: Math.Max(0, (now - from).TotalSeconds), WriteBytes: totals.Sum(window => window.Bytes),
            WriteOps: totals.Sum(window => window.Operations),
            UnknownProcessBytes: unknown, UnrankedBytes: unranked, Processes: known, Timeline: [.. episode.Timeline]);
    }

    private void ForgetBefore(long second)
    {
        while (seconds.Count > 0)
        {
            var first = seconds.First();
            if (first.Key >= second) break;
            bufferedBytes -= first.Value.Bytes;
            if (first.Key == latestSecond) latestBucket = null;
            seconds.Remove(first.Key);
        }
    }

    private static DiskCaptureWrite Row(DiskWriter writer, Window window, bool includeLaunch) =>
        new(writer.Pid, writer.Name, null, window.Bytes, window.Operations,
            writer.ImagePath, includeLaunch ? writer.CommandLine : null, writer.StartedAt, writer.ParentPid);

    private sealed class Bucket
    {
        public Dictionary<(int Disk, DiskWriter Writer), Volume> Writes { get; } = [];
        public long Bytes { get; set; }
    }

    private readonly record struct Volume(long Bytes, long Operations)
    {
        public Volume Add(int bytes) => new(Bytes + bytes, Operations + 1);
    }

    private sealed class Window
    {
        public List<DiskWriteSecond> Timeline { get; } = [];
        public long Bytes { get; private set; }
        public long Operations { get; private set; }
        public long Peak { get; private set; }
        public DateTimeOffset PeakAt { get; private set; }
        public bool Significant => Peak >= BurstBytes || Bytes >= SustainedBytes && Timeline.Count >= 30;
        private int first;
        private long recent;

        public void Add(long second, Volume sum)
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(second);
            Bytes += sum.Bytes;
            Operations += sum.Operations;
            recent += sum.Bytes;
            Timeline.Add(new DiskWriteSecond(at, sum.Bytes, sum.Operations));
            var cutoff = at.AddSeconds(-5);
            while (Timeline[first].At <= cutoff)
                recent -= Timeline[first++].Bytes;
            if (recent <= Peak) return;
            Peak = recent;
            PeakAt = at;
        }
    }
}
