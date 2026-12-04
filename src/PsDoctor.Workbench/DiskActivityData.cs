using System.Text.Json;

namespace PsDoctor.Workbench;

public sealed record DiskActivitySource(string Name, string Folder);

public sealed record DiskActivityMinute(int Disk, DateTimeOffset At, double Seconds,
    long ReadBytes, long WriteBytes, long ReadOps, long WriteOps, int Samples, int Missing, double PeakWriteBytesPerSecond,
    double? BusySeconds = null, double? BusySampleSeconds = null)
{
    public DateTimeOffset From => At.AddSeconds(-Seconds);
    public double ReadRate => Seconds > 0 ? ReadBytes / Seconds : 0;
    public double WriteRate => Seconds > 0 ? WriteBytes / Seconds : 0;
    public string TimeLabel => At.ToLocalTime().ToString("dd.MM HH:mm:ss");
    public string ReadSize => DiskActivityData.Size(ReadBytes);
    public string WriteSize => DiskActivityData.Size(WriteBytes);
    public string PeakWriteSize => DiskActivityData.Size(PeakWriteBytesPerSecond) + "/с";
    public string BusyLabel => BusySampleSeconds is > 0 ? $"{BusySeconds / BusySampleSeconds:P0}" : "—";
}

public sealed record DiskActivityWrite(string Process, int Pid, string? Path, double Bytes, double Operations,
    string? ImagePath = null, string? CommandLine = null, DateTimeOffset? StartedAt = null, int? ParentPid = null)
{
    public string Size => DiskActivityData.Size(Bytes);
    public string ProcessLabel => Pid < 0 ? Process : $"{Process} ({Pid})";
    public string OperationsLabel => Operations.ToString("N0");
    public string? Target => Path ?? ImagePath;
    public bool HasCommandLine => !string.IsNullOrEmpty(CommandLine);
}

public sealed record DiskActivityTraceReport(string? Trace, int? DiskNumber, double DurationSeconds, long EventsLost,
    double? DiskWriteBytes, double? DiskWriteOperations, DiskActivityWrite[]? DiskWritesByProcess,
    DiskActivityWrite[]? DiskWritesByFile, string? FileWriteVolume, DiskActivityWrite[]? FileWritesByFile,
    DiskActivitySecond[]? Timeline = null);

public sealed record DiskActivitySecond(DateTimeOffset At, long Bytes, long Operations)
{
    public string TimeLabel => At.ToLocalTime().ToString("dd.MM HH:mm:ss");
    public string Size => DiskActivityData.Size(Bytes);
}

public sealed record DiskActivityCapture(string Id, int Disk, DateTimeOffset? At, string State,
    string? LocalTrace, DiskActivityTraceReport? Report, string? Detail = null, long? Bytes = null, string? Origin = null)
{
    public string Label => At is { } time
        ? $"{time.ToLocalTime():dd.MM HH:mm:ss} · {ReportState}" +
          (Origin is null ? "" : Origin == "automatic" ? " · авто" : " · вручную")
        : $"{Id} · {ReportState}";

    private string ReportState => Report is not null && State != "частичный отчёт" ? "отчёт готов" : State switch
    {
        "сохранена" => "ждёт разбора",
        "запись" when At is { } time && DateTimeOffset.UtcNow - time > TimeSpan.FromMinutes(3) => "нет результата",
        _ => State,
    };
}

public sealed record DiskActivityPlot(DateTimeOffset From, DateTimeOffset To,
    IReadOnlyList<DiskActivityMinute> Minutes, IReadOnlyList<DiskActivityCapture> Captures);

internal sealed record DiskActivityData(IReadOnlyList<DiskActivityMinute> Minutes,
    IReadOnlyList<DiskActivityCapture> Captures, int Unreadable)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly StringComparer TraceNames = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] SizeUnits = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
    private const string AnalysisDirectory = "Analysis";

    private sealed record JournalEntry(string? Kind, DateTimeOffset? AtUtc, int? Disk, double Seconds, long ReadBytes,
        long WriteBytes, long ReadOps, long WriteOps, int Samples, int Missing, double PeakWriteBytesPerSecond,
        string? Path, bool? Success, string? Reason, string? Message, long? Bytes);

    public static DiskActivityData Load(string folder)
    {
        var minutes = new List<DiskActivityMinute>();
        var captures = new Dictionary<string, DiskActivityCapture>(TraceNames);
        var unreadable = 0;
        var analysis = System.IO.Path.Combine(folder, AnalysisDirectory);
        var folders = new List<string> { folder };
        if (Directory.Exists(analysis)) folders.Add(analysis);
        var localTraces = folders.SelectMany(dir => Directory.EnumerateFiles(dir, "*.etl"))
            .GroupBy(TraceName, TraceNames).ToDictionary(group => group.Key, group => group.First(), TraceNames);

        foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl"))
        {
            try
            {
                using var input = new StreamReader(OpenShared(file));
                int? disk = null;
                while (input.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JournalEntry? entry;
                    try
                    {
                        entry = JsonSerializer.Deserialize<JournalEntry>(line, Json);
                    }
                    catch (JsonException)
                    {
                        // Сборщик мог ещё дописывать последнюю строку; остальные записи пригодны.
                        unreadable++;
                        continue;
                    }

                    if (entry?.Kind == "started") disk = entry.Disk;
                    if (entry is not { AtUtc: { } at } || disk is not { } number) continue;

                    switch (entry.Kind)
                    {
                        case "minute" when entry.Seconds is >= 0 and <= 3600 && entry.ReadBytes >= 0 &&
                                                   entry.WriteBytes >= 0 && entry.ReadOps >= 0 && entry.WriteOps >= 0:
                            minutes.Add(new DiskActivityMinute(number, at, entry.Seconds, entry.ReadBytes,
                                entry.WriteBytes, entry.ReadOps, entry.WriteOps, entry.Samples, entry.Missing,
                                entry.PeakWriteBytesPerSecond));
                            break;
                        case "trace-started" or "trace-stopped" when entry.Path is { Length: > 0 } path:
                            var key = TraceName(path);
                            captures.TryGetValue(key, out var previous);
                            var state = entry.Kind == "trace-started" ? "запись" :
                                entry.Success == true ? "сохранена" : "не сохранена";
                            captures[key] = new DiskActivityCapture(key, number, previous?.At ?? at, state,
                                localTraces.GetValueOrDefault(key), null, entry.Reason, entry.Bytes);
                            break;
                        case "trace-skipped" or "error":
                            var id = $"{TraceName(file)}-{at:O}";
                            captures[id] = new DiskActivityCapture(id, number, at,
                                entry.Kind == "trace-skipped" ? "захват пропущен" : "ошибка сбора", null, null,
                                entry.Reason ?? entry.Message);
                            break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                unreadable++;
            }
        }

        foreach (var file in folders.SelectMany(dir => Directory.EnumerateFiles(dir, "*.json")))
        {
            try
            {
                using var input = OpenShared(file);
                var report = JsonSerializer.Deserialize<DiskActivityTraceReport>(input, Json);
                if (report is not { Trace: { Length: > 0 } tracePath, DiskNumber: { } disk }) continue;
                var key = TraceName(tracePath);
                captures[key] = captures.TryGetValue(key, out var known)
                    ? known with { Report = report }
                    : new DiskActivityCapture(key, disk, null, "есть отчёт", localTraces.GetValueOrDefault(key), report);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                unreadable++;
            }
        }

        return new DiskActivityData(minutes.OrderBy(minute => minute.At).ToArray(),
            captures.Values.OrderByDescending(capture => capture.At).ToArray(), unreadable);
    }

    public static DiskActivityTraceReport ReadReport(string output) =>
        JsonSerializer.Deserialize<DiskActivityTraceReport>(output, Json) is { Trace.Length: > 0 } report
            ? report : throw new JsonException("Анализатор не вернул отчёт о трассе.");

    public static string ReportPath(string folder, DiskActivityCapture capture) =>
        System.IO.Path.Combine(folder, AnalysisDirectory, System.IO.Path.GetFileNameWithoutExtension(capture.Id) + ".json");

    public static string Size(double bytes)
    {
        var unit = 0;
        while (bytes >= 1000 && unit < SizeUnits.Length - 1)
        {
            bytes /= 1000;
            unit++;
        }
        return $"{bytes.ToString(unit == 0 ? "N0" : "0.##")} {SizeUnits[unit]}";
    }

    private static FileStream OpenShared(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    private static string TraceName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
}
