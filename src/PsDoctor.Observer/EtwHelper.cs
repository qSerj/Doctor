using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using PsDoctor.Core.Observation;

namespace PsDoctor.Observer;

/// <summary>Команды повышенному помощнику лежат только в его каталоге; пути чужих файлов он из команды не принимает.</summary>
public sealed record EtwCommand(string Id, string Session, string Action, int RootPid, int ObserverPid, string ProgramImage, int[]? InitialPids = null);
/// <summary>Ответ помощника о записи сеанса.</summary>
/// <param name="Command">
/// Номер команды, на которую это ответ. Мост узнаёт свой ответ по нему, а не по времени записи файла: у Windows оно
/// грубое, часы ВМ прыгают, а в файле сеанса может лежать ответ прежнему помощнику. Нет номера — не ответ ни на что.
/// </param>
public sealed record EtwStatus(string State, string? Error = null, long LostEvents = 0, string? Command = null);
public sealed record EtwRawEvent(DateTime TimeUtc, int ProcessId, string Operation, string? File, long Bytes, int? Status);
/// <summary>Строка сводки помощника: старт процесса, загрузка модуля или файловые операции минуты (<see cref="FileActivity"/>).</summary>
/// <param name="TimeUtc">Время события; у файловых операций — первой операции минуты.</param>
/// <param name="ProcessId">Процесс события; у файловых операций — первый из процессов образа, трогавших файл в эту минуту.</param>
/// <param name="CommandLine">Командная строка процесса из события старта: у воркера ProShow она называет входной файл.</param>
/// <param name="Module">Процесс загрузил этот модуль (Э6.3, часть Г).</param>
/// <param name="Image">Имя образа процесса, загрузившего <paramref name="Module"/> или трогавшего <paramref name="File"/>.</param>
/// <param name="LastUtc">Файловые операции: время последней операции минуты.</param>
/// <param name="Seconds">Файловые операции: в скольких секундах минуты файл трогали.</param>
/// <param name="Processes">Файловые операции: сколько процессов образа трогали файл в эту минуту.</param>
public sealed record EtwSummary(DateTime TimeUtc, int ProcessId, string? File, int Opens, int Reads, long ReadBytes,
    int Writes, long WriteBytes, int SharingViolations, string? ProcessStart = null, int? ParentProcessId = null,
    string? CommandLine = null, string? Module = null, string? Image = null, DateTime? LastUtc = null, int? Seconds = null,
    int? Processes = null);

/// <summary>Сердцебиение помощника: раз в секунду новое время. По его смене мост знает, что помощник жив.</summary>
public sealed record EtwHeartbeat(int Pid, DateTime TimeUtc, string? DiskProcessState = null, string? DiskProcessError = null);

public static class EtwFiles
{
    public const int SegmentCount = 4;
    public const int SegmentBytes = 16 * 1024 * 1024;

    public static string Directory(string sessions) => Path.Combine(sessions, "etw");
    public static string Command(string sessions) => Path.Combine(Directory(sessions), "command.json");
    public static string Heartbeat(string sessions) => Path.Combine(Directory(sessions), "helper.json");
    public static string Status(string sessions, string id) => Path.Combine(Directory(sessions), id + ".status.json");
    public static string Summary(string sessions, string id) => Path.Combine(Directory(sessions), id + ".summary.jsonl");
    public static string Raw(string sessions, string id, int segment = 0) =>
        Path.Combine(Directory(sessions), id + ".raw." + segment + ".jsonl");

    /// <summary>Сколько раз пробовать подменить файл, пока его держит читатель: до 200 мс.</summary>
    private const int ReplaceAttempts = 10;

    private static readonly TimeSpan ReplacePause = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Пишет файл целиком и подменяет им прежний. На NTFS открытый файл не подменить, как бы его ни открыли, даже с
    /// <see cref="FileShare.Delete"/>; а другая сторона канала читает его каждые 100 мс–1 с. Читатель держит файл мгновение,
    /// поэтому несколько попыток. Не вышло — временный файл убирается, исключение уходит выше.
    /// </summary>
    public static void WriteAtomically<T>(string path, T value)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, ObservationJson.Options), new UTF8Encoding(false));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, true);
                return;
            }
            catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < ReplaceAttempts)
            {
                Thread.Sleep(ReplacePause);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    /// <summary>
    /// Файл записи сеанса открывается дозаписью: помощник, поднятый посреди сеанса или после перезагрузки,
    /// не должен укоротить то, что записал прежний.
    /// </summary>
    public static StreamWriter OpenAppend(string path) => new(
        new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
        new UTF8Encoding(false));
}

/// <summary>Отдельный процесс с повышенными правами держит ETW, а обычный Observer читает его файлы.</summary>
public static class EtwHelper
{
    public static async Task<int> RunAsync(string sessions, CancellationToken cancellationToken = default,
        DiskTelemetrySettings? diskSettings = null)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        System.IO.Directory.CreateDirectory(EtwFiles.Directory(sessions));
        StopOrphanSessions();
        // Команда, лежащая в файле до старта помощника, — от прежнего сеанса Windows или прежнего помощника. Исполнить её
        // значило бы заново открыть запись оборванного сеанса поверх его файлов. Живой сеанс возобновит запись сам:
        // его мост увидит сердцебиение и пришлёт новую команду.
        string? seen = CurrentCommandId(sessions);
        EtwCapture? capture = null;
        var diskQueue = new DiskCaptureQueue(sessions);
        DiskWriteCapture? diskCapture = null;
        DiskWriteMonitor? diskMonitor = null;
        DiskCaptureResult? pendingEpisode = null;
        var monitorEnabled = diskSettings is { Enabled: true, AutoCapture: true };
        DateTimeOffset retryMonitorAt = default;
        string? monitorError = null;
        string? episodeError = null;
        DateTimeOffset retrySaveAt = default;
        string? seenDisk = null;
        var beat = Stopwatch.StartNew();
        WriteHeartbeat(sessions);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var pollDisks = beat.Elapsed >= TimeSpan.FromSeconds(1);
                if (pollDisks)
                {
                    beat.Restart();
                }
                EtwCommand? command = null;
                try
                {
                    var path = EtwFiles.Command(sessions);
                    if (File.Exists(path))
                        command = JsonSerializer.Deserialize<EtwCommand>(File.ReadAllText(path), ObservationJson.Options);
                }
                catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
                {
                    // Атомарная замена обычно исключает неполный файл; следующий опрос повторит чтение.
                }
                if (command is not null && command.Id != seen)
                {
                    seen = command.Id;
                    capture?.Dispose();
                    capture = null;
                    if (command.Action == "start" && SessionIds.IsValid(command.Session)
                        && command.ObserverPid > 0 && command.RootPid >= 0)
                    {
                        FinishDisk("Захват уступил сеансу наблюдения за ProShow.");
                        try
                        {
                            capture = new EtwCapture(sessions, command);
                            capture.Start();
                            EtwFiles.WriteAtomically(EtwFiles.Status(sessions, command.Session), new EtwStatus("ready", Command: command.Id));
                        }
                        catch (Exception error)
                        {
                            capture?.Dispose();
                            capture = null;
                            EtwFiles.WriteAtomically(EtwFiles.Status(sessions, command.Session),
                                new EtwStatus("failed", error.ToString(), Command: command.Id));
                        }
                    }
                    else if (command.Action == "stop" && SessionIds.IsValid(command.Session))
                    {
                        EtwFiles.WriteAtomically(EtwFiles.Status(sessions, command.Session),
                            new EtwStatus("stopped", LostEvents: ReadLost(sessions, command.Session), Command: command.Id));
                    }
                }
                capture?.Flush();
                if (capture is not null && !IsAlive(capture.ObserverPid))
                {
                    capture.Dispose();
                    capture = null;
                }
                if (diskCapture is { } current)
                {
                    var reason = current.ReaderIssue;
                    if (!IsAlive(current.Command.ObserverPid)) reason = "Observer остановился во время захвата.";
                    if (reason is not null || current.Expired) FinishDisk(reason);
                }
                if (pollDisks && diskQueue.ReadCommand() is { } disk && disk.Id != seenDisk && disk.HelperPid == Environment.ProcessId)
                {
                    seenDisk = disk.Id;
                    if (diskQueue.ReadResult(disk.Id) is null)
                    {
                        var age = DateTimeOffset.UtcNow - disk.At;
                        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(15) || disk.ObserverPid <= 0 || !IsAlive(disk.ObserverPid))
                            SaveDisk(disk.Result("failed", "Запрос захвата устарел."));
                        else if (capture is not null || diskCapture is not null)
                            SaveDisk(disk.Result("busy", "Помощник ETW занят другим захватом."));
                        else
                        {
                            try
                            {
                                diskCapture = new DiskWriteCapture(disk);
                                diskCapture.Start();
                                diskQueue.Save(disk.Result("running"));
                            }
                            catch (Exception e) { FinishDisk(e.Message); }
                        }
                    }
                }
                if (pollDisks)
                {
                    if (monitorEnabled) PollMonitor();
                    var state = !monitorEnabled ? null : diskMonitor is not null ? "recording"
                        : monitorError is not null ? "unavailable" : "waiting";
                    WriteHeartbeat(sessions, state, monitorError ?? episodeError);
                }
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            StopMonitor();
            FinishDisk("Помощник ETW остановился.");
            capture?.Dispose();
        }
        return 0;

        void PollMonitor()
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                if (diskMonitor?.ReaderIssue is { } issue)
                {
                    StopMonitor();
                    monitorError = issue;
                    retryMonitorAt = now.AddMinutes(1);
                }
                if (diskMonitor is null && now >= retryMonitorAt)
                {
                    diskMonitor = new DiskWriteMonitor(diskSettings?.Disks);
                    diskMonitor.Start();
                    monitorError = null;
                }
                pendingEpisode ??= diskMonitor?.Take(now);
                if (pendingEpisode is { } report && now >= retrySaveAt)
                {
                    try
                    {
                        diskQueue.Save(report);
                        pendingEpisode = null;
                        episodeError = null;
                    }
                    catch (Exception error) when (DiskCaptureQueue.StorageError(error))
                    {
                        episodeError = $"Не удалось сохранить эпизод: {error.Message}";
                        retrySaveAt = now.AddSeconds(15);
                    }
                }
            }
            catch (Exception error) when (IsTraceError(error))
            {
                StopMonitor();
                monitorError = error.Message;
                retryMonitorAt = now.AddMinutes(1);
            }
        }

        void StopMonitor()
        {
            var monitor = diskMonitor;
            diskMonitor = null;
            try { monitor?.Dispose(); }
            catch (Exception error) when (IsTraceError(error)) { }
        }

        void FinishDisk(string? reason)
        {
            if (diskCapture is not { } current) return;
            diskCapture = null;
            SaveDisk(current.Finish(reason));
        }

        void SaveDisk(DiskCaptureResult result)
        {
            try { diskQueue.Save(result); }
            catch (Exception e) when (DiskCaptureQueue.StorageError(e)) { }
        }
    }

    /// <summary>Номер команды, лежащей в файле сейчас; нет файла или он не читается — <c>null</c>.</summary>
    public static string? CurrentCommandId(string sessions)
    {
        try
        {
            var path = EtwFiles.Command(sessions);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<EtwCommand>(File.ReadAllText(path), ObservationJson.Options)?.Id
                : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsTraceError(Exception error) => error is InvalidOperationException or
        System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception ||
        DiskJournalRetention.IsStorageError(error);

    private static void WriteHeartbeat(string sessions, string? diskProcessState = null, string? diskProcessError = null)
    {
        try { EtwFiles.WriteAtomically(EtwFiles.Heartbeat(sessions),
            new EtwHeartbeat(Environment.ProcessId, DateTime.UtcNow, diskProcessState, diskProcessError)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Пропущенный удар мост переживёт: помощник пропавшим считается только после десяти секунд без смены.
        }
    }

    /// <summary>
    /// Ядерные сессии прежнего помощника, снятого без остановки записи, живут до перезагрузки и держат буферы.
    /// Своих у нового помощника ещё нет, поэтому останавливаются все с нашим префиксом.
    /// </summary>
    private static void StopOrphanSessions()
    {
        try
        {
            foreach (var name in TraceEventSession.GetActiveSessionNames())
            {
                if (!name.StartsWith(EtwCapture.SessionPrefix, StringComparison.Ordinal)) continue;
                try { TraceEventSession.GetActiveSession(name)?.Stop(noThrow: true); }
                catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
    }

    private static long ReadLost(string sessions, string id)
    {
        try
        {
            var text = File.ReadAllText(EtwFiles.Status(sessions, id));
            return JsonSerializer.Deserialize<EtwStatus>(text, ObservationJson.Options)?.LostEvents ?? 0;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return 0; }
    }
    private static bool IsAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}

/// <summary>Сырые файловые события и минутная сводка одного сеанса; загрузки модулей процессами куста.</summary>
internal sealed class EtwCapture : IDisposable
{
    public const string SessionPrefix = "PsDoctor-";

    private readonly string sessions;
    private readonly EtwCommand command;
    private readonly HashSet<int> processes = [];
    private readonly Dictionary<string, (int Pid, string? File)> pending = [];
    private readonly Dictionary<string, string> fileObjects = [];
    private readonly FileActivity files = new();
    private readonly Dictionary<int, string> images = [];
    private readonly ModuleLoads modules = new();
    private readonly Lock gate = new();
    private readonly StreamWriter summary;
    private StreamWriter raw;
    private TraceEventSession? session;
    private Thread? reader;
    private bool stopping;
    private bool disposed;
    private long lastLost;

    public EtwCapture(string sessions, EtwCommand command)
    {
        this.sessions = sessions;
        this.command = command;
        ObserverPid = command.ObserverPid;
        if (command.RootPid > 0) processes.Add(command.RootPid);
        foreach (var pid in command.InitialPids ?? []) if (pid > 0) processes.Add(pid);
        summary = EtwFiles.OpenAppend(EtwFiles.Summary(sessions, command.Session));
        raw = EtwFiles.OpenAppend(EtwFiles.Raw(sessions, command.Session));
    }

    public int ObserverPid { get; }

    public void Start()
    {
        session = new TraceEventSession(SessionPrefix + command.Session) { StopOnDispose = true };
        session.EnableKernelProvider(KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.ImageLoad |
            KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit);
        var kernel = session.Source.Kernel;
        kernel.ProcessStart += data =>
        {
            lock (gate)
            {
                if (command.RootPid == 0 && Path.GetFileName(data.ImageFileName)
                    .Equals(command.ProgramImage, StringComparison.OrdinalIgnoreCase))
                    processes.Add(data.ProcessID);
                else if (!processes.Contains(data.ParentID)) return;
                processes.Add(data.ProcessID);
                images[data.ProcessID] = Path.GetFileName(data.ImageFileName);
                WriteSummary(new EtwSummary(data.TimeStamp.ToUniversalTime(), data.ProcessID, null, 0, 0, 0, 0, 0, 0,
                    data.ImageFileName, data.ParentID, data.CommandLine));
            }
        };
        kernel.ProcessStop += data =>
        {
            lock (gate)
            {
                processes.Remove(data.ProcessID);
                images.Remove(data.ProcessID);
            }
        };
        // Процессы, живые до начала записи, приходят перечислением; имя образа нужно их загрузкам модулей.
        kernel.ProcessDCStart += data =>
        {
            lock (gate)
            {
                if (processes.Contains(data.ProcessID)) images[data.ProcessID] = Path.GetFileName(data.ImageFileName);
            }
        };
        // Загрузка после начала записи и перечисление уже загруженных при подключении к живой программе.
        kernel.ImageLoadGroup += data =>
        {
            lock (gate)
            {
                if (disposed || !processes.Contains(data.ProcessID) || string.IsNullOrEmpty(data.FileName)) return;
                var image = images.GetValueOrDefault(data.ProcessID) ?? data.ProcessName;
                if (!modules.Add(image, data.ProcessID, data.FileName)) return;
                WriteSummary(new EtwSummary(data.TimeStamp.ToUniversalTime(), data.ProcessID, null, 0, 0, 0, 0, 0, 0,
                    Module: data.FileName, Image: image));
            }
        };
        kernel.FileIOName += data =>
        {
            lock (gate)
            {
                if (!string.IsNullOrEmpty(data.FileName))
                    fileObjects[data.FileKey.ToString()] = data.FileName;
            }
        };
        kernel.FileIOFileRundown += data =>
        {
            lock (gate)
            {
                if (!string.IsNullOrEmpty(data.FileName))
                    fileObjects[data.FileKey.ToString()] = data.FileName;
            }
        };
        kernel.FileIOClose += data =>
        {
            lock (gate)
            {
                fileObjects.Remove(data.FileObject.ToString());
                fileObjects.Remove(data.FileKey.ToString());
            }
        };
        kernel.FileIOCreate += data =>
        {
            lock (gate)
            {
                if (!processes.Contains(data.ProcessID)) return;
                pending[data.IrpPtr.ToString()] = (data.ProcessID, data.FileName);
                if (!string.IsNullOrEmpty(data.FileName)) fileObjects[data.FileObject.ToString()] = data.FileName;
                Add(data.TimeStamp.ToUniversalTime(), data.ProcessID, data.FileName, "open", 0, null);
            }
        };
        kernel.FileIORead += data =>
        {
            lock (gate)
            {
                if (!processes.Contains(data.ProcessID)) return;
                Add(data.TimeStamp.ToUniversalTime(), data.ProcessID, ResolveFile(data.FileName, data.FileObject.ToString(), data.FileKey.ToString()), "read", data.IoSize, null);
            }
        };
        kernel.FileIOWrite += data =>
        {
            lock (gate)
            {
                if (!processes.Contains(data.ProcessID)) return;
                Add(data.TimeStamp.ToUniversalTime(), data.ProcessID, ResolveFile(data.FileName, data.FileObject.ToString(), data.FileKey.ToString()), "write", data.IoSize, null);
            }
        };
        kernel.FileIOOperationEnd += data =>
        {
            lock (gate)
            {
                if (!pending.Remove(data.IrpPtr.ToString(), out var request)) return;
                if (data.NtStatus == unchecked((int)0xC0000043))
                    Add(data.TimeStamp.ToUniversalTime(), request.Pid, request.File, "sharing-violation", 0, data.NtStatus);
            }
        };
        reader = new Thread(() =>
        {
            try { session.Source.Process(); }
            catch (Exception error)
            {
                EtwFiles.WriteAtomically(EtwFiles.Status(sessions, command.Session),
                    new EtwStatus("failed", error.ToString(), Command: command.Id));
            }
        }) { IsBackground = true, Name = "psdoctor-etw" };
        reader.Start();
    }

    public void Flush()
    {
        lock (gate)
        {
            if (disposed) return;
            foreach (var value in files.Due(DateTime.UtcNow)) WriteSummary(value);
            raw.Flush();
            summary.Flush();
            var lost = session?.EventsLost ?? 0;
            if (lost > lastLost)
            {
                lastLost = lost;
                EtwFiles.WriteAtomically(EtwFiles.Status(sessions, command.Session),
                    new EtwStatus("degraded", LostEvents: lost, Command: command.Id));
            }
        }
    }

    private string? ResolveFile(string? name, string fileObject, string fileKey) =>
        !string.IsNullOrEmpty(name) ? name : fileObjects.GetValueOrDefault(fileObject) ?? fileObjects.GetValueOrDefault(fileKey);
    private void Add(DateTime time, int pid, string? file, string operation, long bytes, int? status)
    {
        if (disposed) return;
        files.Add(time, pid, images.GetValueOrDefault(pid), file, operation, bytes);
        raw.WriteLine(JsonSerializer.Serialize(new EtwRawEvent(time, pid, operation, file, bytes, status), ObservationJson.Options));
        if (raw.BaseStream.Position >= EtwFiles.SegmentBytes) Rotate();
    }

    private void Rotate()
    {
        raw.Dispose();
        for (var i = EtwFiles.SegmentCount - 1; i >= 1; i--)
        {
            var prior = EtwFiles.Raw(sessions, command.Session, i - 1);
            var next = EtwFiles.Raw(sessions, command.Session, i);
            if (File.Exists(prior)) File.Move(prior, next, true);
        }
        raw = EtwFiles.OpenAppend(EtwFiles.Raw(sessions, command.Session));
    }

    private void WriteSummary(EtwSummary value) =>
        summary.WriteLine(JsonSerializer.Serialize(value, ObservationJson.Options));

    public void Dispose()
    {
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
        }
        // События доходят до потребителя с задержкой буфера ETW, до секунды. Закрытие программы — ровно
        // последняя секунда перед stop (e42-load-001: 260 записей .pxc при выходе). Поэтому буферы сначала
        // сливаются и дочитываются, и только потом Add перестаёт принимать события.
        lastLost = Math.Max(lastLost, session?.EventsLost ?? 0);
        try { session?.Flush(); }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        session?.Stop(noThrow: true);
        if (reader is { IsAlive: true } && reader != Thread.CurrentThread) reader.Join(TimeSpan.FromSeconds(5));
        session?.Dispose();
        lock (gate)
        {
            disposed = true;
            foreach (var value in files.All()) WriteSummary(value);
            raw.Dispose();
            summary.Dispose();
        }
        EtwFiles.WriteAtomically(EtwFiles.Status(sessions, command.Session),
            new EtwStatus("stopped", LostEvents: lastLost, Command: command.Id));
    }
}
