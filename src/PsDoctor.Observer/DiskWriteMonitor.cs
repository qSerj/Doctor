using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using PsDoctor.Core.Observation;

namespace PsDoctor.Observer;

/// <summary>Пассивная ETW-сессия пишет только сводки значительных эпизодов, без ETL и файловых событий.</summary>
internal sealed class DiskWriteMonitor(int[]? selected) : IDisposable
{
    private const int MaxProcesses = 8192;
    private readonly HashSet<int>? disks = selected?.ToHashSet();
    private readonly DiskWriteEpisodes episodes = new(DateTimeOffset.UtcNow);
    private readonly Dictionary<int, DiskWriter> processes = [];
    private readonly Dictionary<int, string> pendingImages = [];
    private readonly Lock gate = new();
    private TraceEventSession? session;
    private Thread? reader;
    private string? readerIssue;

    public string? ReaderIssue => Volatile.Read(ref readerIssue);

    public void Start()
    {
        var active = new TraceEventSession(EtwCapture.SessionPrefix + "disk-monitor")
        {
            StopOnDispose = true,
            BufferSizeMB = 16,
        };
        session = active;
        active.EnableKernelProvider(KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread |
            KernelTraceEventParser.Keywords.DiskIO | KernelTraceEventParser.Keywords.DiskIOInit |
            KernelTraceEventParser.Keywords.ImageLoad);
        var source = active.Source;
        var kernel = source.Kernel;
        kernel.ProcessStart += data => Remember(data.ProcessID, data.ProcessName, data.ImageFileName, data.CommandLine,
            data.TimeStamp.ToUniversalTime(), data.ParentID);
        kernel.ProcessDCStart += data => Remember(data.ProcessID, data.ProcessName, data.ImageFileName, data.CommandLine,
            null, data.ParentID);
        kernel.ProcessStop += data =>
        {
            lock (gate)
            {
                processes.Remove(data.ProcessID);
                pendingImages.Remove(data.ProcessID);
            }
        };
        kernel.ImageLoadGroup += data => RememberImage(data.ProcessID, data.FileName);
        kernel.DiskIOWrite += data =>
        {
            if (data.TransferSize <= 0 || (disks is not null && !disks.Contains(data.DiskNumber))) return;
            lock (gate)
            {
                var pid = data.ProcessID;
                if (!processes.TryGetValue(pid, out var writer) && pid > 0 && processes.Count < MaxProcesses &&
                    Limit(data.ProcessName, 256) is { } name)
                    processes[pid] = writer = new DiskWriter(pid, name);
                episodes.Add(data.TimeStamp.ToUniversalTime(), data.DiskNumber, writer ?? DiskWriter.Unknown, data.TransferSize);
            }
        };
        reader = new Thread(() =>
        {
            try
            {
                source.Process();
                Volatile.Write(ref readerIssue, "Поток событий ETW завершился.");
            }
            catch (Exception e) { Volatile.Write(ref readerIssue, e.Message); }
        }) { IsBackground = true, Name = "psdoctor-disk-monitor" };
        reader.Start();
    }

    public DiskCaptureResult? Take(DateTimeOffset now)
    {
        DiskCaptureResult? report;
        lock (gate) report = episodes.Take(now);
        return report is null ? null : report with { Lost = session?.EventsLost ?? 0 };
    }

    public void Dispose()
    {
        if (session is not { } active) return;
        session = null;
        try { active.Stop(noThrow: true); }
        finally
        {
            if (reader is { IsAlive: true } thread) thread.Join(TimeSpan.FromSeconds(2));
            active.Dispose();
        }
    }

    private void Remember(int pid, string? name, string? image, string? commandLine, DateTimeOffset? started, int parent)
    {
        if (pid <= 0) return;
        lock (gate)
        {
            var processName = Limit(name, 256) ?? Path.GetFileNameWithoutExtension(image) ?? "(процесс неизвестен)";
            var path = IsFullImagePath(image) ? Limit(image, 1024) : null;
            if (pendingImages.Remove(pid, out var loaded) && SameImage(processName, loaded))
                path ??= loaded;
            var command = Limit(commandLine, 4096);
            int? parentPid = parent > 0 ? parent : null;
            if (started is null && processes.TryGetValue(pid, out var existing))
            {
                existing.AddRundown(path, command, parentPid);
                return;
            }
            if (processes.Count >= MaxProcesses && !processes.ContainsKey(pid)) return;
            processes[pid] = new DiskWriter(pid, processName, path, command, started, parentPid);
        }
    }

    private void RememberImage(int pid, string? image)
    {
        if (pid <= 0 || image is null || image.Length > 1024 || !IsFullImagePath(image)) return;
        var extension = Path.GetExtension(image.AsSpan());
        if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".com", StringComparison.OrdinalIgnoreCase)) return;
        lock (gate)
        {
            if (processes.TryGetValue(pid, out var writer))
            {
                if (writer.ImagePath is null && SameImage(writer.Name, image))
                    writer.AddRundown(image, null, null);
            }
            else if (pendingImages.Count < MaxProcesses)
                pendingImages.TryAdd(pid, image);
        }
    }

    private static bool SameImage(string name, string path) =>
        string.Equals(Path.GetFileNameWithoutExtension(name), Path.GetFileNameWithoutExtension(path),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsFullImagePath(string? image) => !string.IsNullOrEmpty(image) &&
        (Path.IsPathFullyQualified(image) || image.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ||
         image.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase));

    private static string? Limit(string? value, int length) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length > length ? value[..length] : value;
}
