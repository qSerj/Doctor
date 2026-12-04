using System.Diagnostics;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using PsDoctor.Core.Observation;

namespace PsDoctor.Observer;

/// <summary>Сводка DiskIO в памяти. Сырые события на диск не пишутся.</summary>
internal sealed class DiskWriteCapture(DiskCaptureCommand command)
{
    private const int ProcessLimit = 1024;
    private const int FileLimit = 4096;
    private const int Top = 15;
    private readonly Dictionary<(int Pid, string Process), Count> processes = [];
    private readonly Dictionary<(int Pid, string Process, string File), Count> files = [];
    private readonly Stopwatch clock = new();
    private readonly Lock gate = new();
    private TraceEventSession? session;
    private Thread? reader;
    private string? readerIssue;
    private long writeBytes, writeOps, unknownProcessBytes, unknownFileBytes, unrankedBytes;
    private bool finished;

    public DiskCaptureCommand Command => command;
    public bool Expired => clock.Elapsed >= TimeSpan.FromSeconds(command.Seconds);
    public string? ReaderIssue => Volatile.Read(ref readerIssue);

    public void Start()
    {
        var active = new TraceEventSession(EtwCapture.SessionPrefix + "disk-" + command.Id)
        {
            StopOnDispose = true,
            BufferSizeMB = 16,
        };
        session = active;
        active.EnableKernelProvider(KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread |
            KernelTraceEventParser.Keywords.DiskIO | KernelTraceEventParser.Keywords.DiskIOInit |
            KernelTraceEventParser.Keywords.DiskFileIO);
        var source = active.Source;
        source.Kernel.DiskIOWrite += data =>
        {
            if (data.DiskNumber == command.Disk && data.TransferSize >= 0)
                Add(data.ProcessID, data.ProcessName, data.FileName, data.TransferSize);
        };
        clock.Start();
        reader = new Thread(() =>
        {
            try { source.Process(); }
            catch (Exception e) { Volatile.Write(ref readerIssue, e.Message); }
        }) { IsBackground = true, Name = "psdoctor-disk-etw" };
        reader.Start();
    }

    public DiskCaptureResult Finish(string? reason)
    {
        clock.Stop();
        long lost = 0;
        try
        {
            if (session is { } active)
            {
                try
                {
                    active.Flush();
                    lost = active.EventsLost;
                }
                finally
                {
                    try { active.Stop(noThrow: true); }
                    finally
                    {
                        if (reader is { IsAlive: true } thread && !thread.Join(TimeSpan.FromSeconds(2)))
                            reason ??= "Не удалось дочитать буферы ETW.";
                        active.Dispose();
                    }
                }
            }
        }
        catch (Exception e) { reason ??= e.Message; }
        reason ??= ReaderIssue;
        lock (gate)
        {
            finished = true;
            var result = command.Result(reason is null ? "complete" : clock.Elapsed > TimeSpan.Zero ? "partial" : "failed", reason);
            return result with
            {
                Seconds = clock.Elapsed.TotalSeconds,
                Lost = lost,
                WriteBytes = writeBytes,
                WriteOps = writeOps,
                UnknownProcessBytes = unknownProcessBytes,
                UnknownFileBytes = unknownFileBytes,
                UnrankedBytes = unrankedBytes,
                Processes = processes.OrderByDescending(row => row.Value.Bytes).Take(Top)
                    .Select(row => new DiskCaptureWrite(row.Key.Pid, row.Key.Process, null, row.Value.Bytes, row.Value.Operations)).ToArray(),
                Files = files.OrderByDescending(row => row.Value.Bytes).Take(Top)
                    .Select(row => new DiskCaptureWrite(row.Key.Pid, row.Key.Process, row.Key.File, row.Value.Bytes, row.Value.Operations)).ToArray(),
            };
        }
    }

    private void Add(int pid, string? process, string? file, long bytes)
    {
        lock (gate)
        {
            if (finished) return;
            writeBytes += bytes;
            writeOps++;
            var image = string.IsNullOrEmpty(process) ? "(процесс неизвестен)" : Limit(process);
            if (string.IsNullOrEmpty(process)) unknownProcessBytes += bytes;
            if (!CountWrite(processes, (pid, image), bytes, ProcessLimit)) unrankedBytes += bytes;
            if (string.IsNullOrEmpty(file)) unknownFileBytes += bytes;
            else CountWrite(files, (pid, image, Limit(file)), bytes, FileLimit);
        }
    }

    private static bool CountWrite<TKey>(Dictionary<TKey, Count> table, TKey key, long bytes, int limit) where TKey : notnull
    {
        if (!table.TryGetValue(key, out var count))
        {
            if (table.Count >= limit) return false;
            table.Add(key, count = new Count());
        }
        count.Bytes += bytes;
        count.Operations++;
        return true;
    }

    private static string Limit(string name) => name.Length <= 512 ? name : name[..512];

    private sealed class Count
    {
        public long Bytes { get; set; }
        public long Operations { get; set; }
    }
}
