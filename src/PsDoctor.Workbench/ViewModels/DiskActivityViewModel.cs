using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PsDoctor.Core.Observation;
using PsDoctor.Observer.Client;

namespace PsDoctor.Workbench.ViewModels;

public sealed record DiskActivityPeriod(string Name, TimeSpan? Window);

public sealed class DiskActivityViewModel : ObservableObject
{
    private readonly string? settingsPath;
    private DiskActivityData data = new([], [], 0);
    private DiskActivitySource? selectedSource;
    private IReadOnlyList<int> disks = [];
    private int? selectedDisk;
    private DiskActivityPeriod period;
    private DiskActivityPlot? plot;
    private IReadOnlyList<DiskActivityMinute> minutes = [];
    private IReadOnlyList<DiskActivityCapture> captures = [];
    private DiskActivityCapture? selectedCapture;
    private string status = "Добавьте папку с журналами Doctor.";
    private string sourceStatus = "";
    private string summary = "";
    private string traceVolume = "C:";
    private bool busy;
    private DiskActivitySftp? remote;
    private ObserverClient? observer;
    private string? observerName;
    private CancellationTokenSource? liveRequest;
    private CancellationTokenSource? captureRequest;
    private bool visible;
    private bool showArchive;
    private DateTimeOffset? observedAt;
    private int loadedHours;
    private bool canRequestCapture;
    private bool autoCapture;
    private string? processState;
    private string? processError;
    private int captureSeconds = 60;

    public DiskActivityViewModel(string? settingsPath, bool openArchive = true)
    {
        this.settingsPath = settingsPath;
        showArchive = openArchive;
        period = Periods[1];
        try
        {
            if (settingsPath is not null && File.Exists(settingsPath))
            {
                var items = JsonSerializer.Deserialize<DiskActivitySource[]>(File.ReadAllText(settingsPath)) ?? [];
                foreach (var item in items)
                {
                    if (item is not null && !string.IsNullOrWhiteSpace(item.Folder)) Sources.Add(item);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Status = $"Не удалось прочитать список папок: {e.Message}";
        }
        SelectedSource = Sources.FirstOrDefault();
        if (!ShowArchive) Status = "Выберите машину вверху окна и подключитесь к Observer.";
    }

    public ObservableCollection<DiskActivitySource> Sources { get; } = [];
    public IReadOnlyList<DiskActivityPeriod> Periods { get; } =
        [new("Час", TimeSpan.FromHours(1)), new("Сутки", TimeSpan.FromDays(1)), new("Вся история", null)];

    public bool ShowArchive
    {
        get => showArchive;
        set
        {
            if (!SetProperty(ref showArchive, value)) return;
            liveRequest?.Cancel();
            captureRequest?.Cancel();
            ResetData();
            OnPropertyChanged(nameof(CanRefresh));
            _ = RefreshAsync();
        }
    }

    public void SetObserver(ObserverClient? client, string label)
    {
        observer = client;
        observerName = label;
        if (ShowArchive) return;
        liveRequest?.Cancel();
        captureRequest?.Cancel();
        ResetData();
        OnPropertyChanged(nameof(CanRefresh));
        if (visible) _ = RefreshObserverAsync();
    }

    public void SetVisible(bool value)
    {
        visible = value;
        if (!visible)
        {
            liveRequest?.Cancel();
            captureRequest?.Cancel();
        }
    }

    private void ResetData()
    {
        data = new([], [], 0);
        observedAt = null;
        loadedHours = 0;
        remote = null;
        canRequestCapture = false;
        autoCapture = false;
        processState = null;
        processError = null;
        Disks = [];
        SelectedDisk = null;
        SelectedCapture = null;
        SourceStatus = ShowArchive ? "" : observerName ?? "";
        Status = ShowArchive ? "Выберите папку с архивом." : "Выберите машину вверху окна и подключитесь к Observer.";
        RebuildPlot();
        OnPropertyChanged(nameof(CanCapture));
        OnPropertyChanged(nameof(CaptureMode));
    }

    public DiskActivitySource? SelectedSource
    {
        get => selectedSource;
        set
        {
            if (!SetProperty(ref selectedSource, value)) return;
            if (ShowArchive) ResetData();
            OnPropertyChanged(nameof(CanRefresh));
        }
    }

    public IReadOnlyList<int> Disks { get => disks; private set => SetProperty(ref disks, value); }

    public int? SelectedDisk
    {
        get => selectedDisk;
        set
        {
            if (!SetProperty(ref selectedDisk, value)) return;
            RebuildPlot();
            OnPropertyChanged(nameof(CanCapture));
        }
    }

    public DiskActivityPeriod Period
    {
        get => period;
        set
        {
            if (value is null || !SetProperty(ref period, value)) return;
            RebuildPlot();
            if (!ShowArchive && visible && loadedHours < RequestedHours) _ = RefreshObserverAsync();
        }
    }

    public DiskActivityPlot? Plot { get => plot; private set => SetProperty(ref plot, value); }
    public IReadOnlyList<DiskActivityMinute> Minutes { get => minutes; private set => SetProperty(ref minutes, value); }
    public IReadOnlyList<DiskActivityCapture> Captures { get => captures; private set => SetProperty(ref captures, value); }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string SourceStatus { get => sourceStatus; private set => SetProperty(ref sourceStatus, value); }
    public string Summary { get => summary; private set => SetProperty(ref summary, value); }
    public bool CanRefresh => !Busy && (ShowArchive ? SelectedSource is not null : observer is not null);
    public bool CanExport => Plot is not null || SelectedCapture?.Report is not null;

    public DiskActivityCapture? SelectedCapture
    {
        get => selectedCapture;
        set
        {
            if (!SetProperty(ref selectedCapture, value)) return;
            if (value?.Report?.FileWriteVolume is { Length: > 0 } volume) TraceVolume = volume;
            OnPropertyChanged(nameof(CaptureStatus));
            OnPropertyChanged(nameof(CanAnalyze));
            OnPropertyChanged(nameof(CanExport));
            OnPropertyChanged(nameof(HasCaptureReport));
            OnPropertyChanged(nameof(HasTimeline));
            OnPropertyChanged(nameof(TraceAction));
        }
    }

    public string TraceVolume
    {
        get => traceVolume;
        set
        {
            if (SetProperty(ref traceVolume, value ?? "")) OnPropertyChanged(nameof(CanAnalyze));
        }
    }

    public bool Busy
    {
        get => busy;
        private set
        {
            if (!SetProperty(ref busy, value)) return;
            OnPropertyChanged(nameof(CanRefresh));
            OnPropertyChanged(nameof(CanAnalyze));
        }
    }

    public bool CanAnalyze => OperatingSystem.IsWindows() && !Busy &&
        SelectedCapture is { State: "сохранена", Report: null } capture &&
        (capture.LocalTrace is not null || remote is not null) &&
        TraceVolume is [var letter, ':'] && char.IsAsciiLetter(letter);

    public bool HasCaptureReport => SelectedCapture?.Report is not null;
    public bool HasTimeline => SelectedCapture?.Report?.Timeline is { Length: > 0 };
    public bool CanCapture => !ShowArchive && canRequestCapture && captureRequest is null && SelectedDisk is not null &&
        !data.Captures.Any(item => item.State is "в очереди" or "запись");
    public IReadOnlyList<int> CaptureDurations { get; } = [15, 30, 60, 120];
    public int CaptureSeconds { get => captureSeconds; set => SetProperty(ref captureSeconds, value); }
    public string CaptureMode => (autoCapture, processState) switch
    {
        (false, _) => canRequestCapture ? "Захваты запускаются по кнопке." : "",
        (true, "unavailable") => processError ?? "Учёт процессов недоступен.",
        (true, "waiting") => "Ожидаю помощника для учёта процессов.",
        (true, _) when processError is not null => processError,
        _ => "Эпизоды записи по процессам сохраняются автоматически.",
    };
    public string TraceAction => SelectedCapture?.LocalTrace is null && remote is not null
        ? "Скачать и разобрать трассу" : "Разобрать трассу";

    public string CaptureStatus => SelectedCapture switch
    {
        null => "Выберите захват в списке или на графике.",
        { Report: { } result } capture => $"{result.DurationSeconds:0.#} с · запись на диск {DiskActivityData.Size(result.DiskWriteBytes ?? 0)}" +
            $" · потеряно событий {result.EventsLost:N0}" +
            (capture.Origin == "automatic" ? " за сеанс ETW" : "") +
            (result.FileWriteVolume is { } volume ? $" · файловые запросы для {volume}" : "") +
            (capture.Detail is { Length: > 0 } note ? $"\n{note}" : ""),
        { Detail: { Length: > 0 } detail } => detail,
        { State: "сохранена" } when !OperatingSystem.IsWindows() => "Для этой трассы нужен готовый отчёт JSON или Workbench на Windows.",
        { State: "сохранена", LocalTrace: null } capture when remote is not null => "Отчёт ещё не готов. " +
            (capture.Bytes is { } bytes ? $"Размер трассы {DiskActivityData.Size(bytes)}. " : "") +
            "Чтобы увидеть процессы и файлы, скачайте и разберите трассу.",
        { State: "сохранена", LocalTrace: null } => "В этой копии есть отметка о захвате. Для разбора нужен файл ETL или готовый отчёт JSON.",
        { State: "сохранена" } => "Трасса ещё не разобрана. После разбора здесь появятся процессы и файлы.",
        { } capture => capture.State,
    };

    public void AddSource(string folder, string? name)
    {
        var existing = Sources.FirstOrDefault(item =>
            string.Equals(item.Folder, folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        var label = string.IsNullOrWhiteSpace(name) ? existing?.Name ?? folder : name.Trim();
        var source = new DiskActivitySource(label, folder);
        if (existing is null) Sources.Add(source);
        else Sources[Sources.IndexOf(existing)] = source;
        SelectedSource = source;
        SaveSources();
    }

    public void RemoveSource()
    {
        if (SelectedSource is not { } source) return;
        Sources.Remove(source);
        SelectedSource = Sources.FirstOrDefault();
        SaveSources();
    }

    public async Task RefreshAsync(bool automatic = false)
    {
        if (!ShowArchive)
        {
            if (!automatic || liveRequest is null) await RefreshObserverAsync(automatic);
            return;
        }
        if (SelectedSource is not { } source || Busy) return;
        Busy = true;
        if (!automatic) Status = "Читаю журналы…";
        try
        {
            string? syncError = null;
            remote = null;
            try
            {
                remote = DiskActivitySftp.Load(source.Folder);
                if (remote is not null) await remote.RefreshAsync(source.Folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
            {
                syncError = e.Message;
            }
            finally
            {
                OnPropertyChanged(nameof(CaptureStatus));
                OnPropertyChanged(nameof(TraceAction));
            }
            var loaded = await Task.Run(() => DiskActivityData.Load(source.Folder));
            if (SelectedSource != source) return;
            var oldDisk = SelectedDisk;
            var oldCapture = SelectedCapture?.Id;
            data = loaded;
            Disks = data.Minutes.Select(row => row.Disk).Concat(data.Captures.Select(row => row.Disk))
                .Distinct().Order().ToArray();
            SelectedDisk = oldDisk is { } disk && Disks.Contains(disk) ? disk : Disks.Count > 0 ? Disks[0] : null;
            RebuildPlot(oldCapture);
            var transport = syncError is not null ? "Ошибка SSH · показана последняя локальная копия"
                : remote is not null ? "Обновлено по SSH" : "Папка на этом компьютере";
            SourceStatus = data.Minutes.LastOrDefault() is { } last
                ? $"{transport} · последний замер {last.At.ToLocalTime():dd.MM.yyyy HH:mm:ss} · " +
                    (DateTimeOffset.UtcNow - last.At > TimeSpan.FromMinutes(3) ? "история" : "свежие данные")
                : $"{transport} · минутных сводок пока нет";
            Status = Disks.Count == 0 ? "В папке пока нет записей дискового наблюдения."
                : $"Прочитано минутных сводок: {data.Minutes.Count:N0}. Захватов и событий: {data.Captures.Count:N0}.";
            if (data.Unreadable > 0) Status += $" Непрочитанных записей и файлов: {data.Unreadable:N0}.";
            if (syncError is not null) Status += $" {syncError}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = $"Папка не прочитана: {e.Message}";
        }
        finally { Busy = false; }
    }

    private int RequestedHours => Period.Window is { } window ? (int)window.TotalHours : 168;

    private async Task RefreshObserverAsync(bool automatic = false)
    {
        if (observer is not { } client || ShowArchive) return;
        liveRequest?.Cancel();
        using var request = new CancellationTokenSource();
        liveRequest = request;
        var hours = RequestedHours;
        try
        {
            if (!automatic) Status = "Загружаю сводки с выбранной машины…";
            var snapshot = await client.DiskActivityAsync(hours, request.Token);
            if (request.IsCancellationRequested) return;
            var oldDisk = SelectedDisk;
            observedAt = snapshot.AsOf;
            loadedHours = hours;
            canRequestCapture = snapshot.CanCapture;
            autoCapture = snapshot.AutoCapture;
            processState = snapshot.ProcessState;
            processError = snapshot.ProcessError;
            data = new DiskActivityData(snapshot.Minutes.Select(row => new DiskActivityMinute(row.Disk, row.At,
                row.Seconds, row.ReadBytes, row.WriteBytes, row.ReadOps, row.WriteOps, row.Samples, row.Missing,
                row.PeakWriteBytesPerSecond, row.BusySeconds, row.BusySampleSeconds)).ToArray(),
                (snapshot.Captures ?? []).Select(LiveCapture).ToArray(), 0);
            Disks = snapshot.Disks;
            SelectedDisk = oldDisk is { } disk && Disks.Contains(disk) ? disk : Disks.Count > 0 ? Disks[0] : null;
            RebuildPlot();
            OnPropertyChanged(nameof(CanCapture));
            OnPropertyChanged(nameof(CaptureMode));
            SourceStatus = snapshot.Computer;
            Status = snapshot.State switch
            {
                DiskTelemetryStates.Disabled => "Сбор выключен в настройках Doctor на этой машине.",
                DiskTelemetryStates.Unavailable => snapshot.Error ?? "Счётчики дисков недоступны.",
                _ => snapshot.Error ?? (data.Minutes.LastOrDefault() is { } last
                    ? $"Сбор включён. Последняя сводка {last.At.ToLocalTime():dd.MM HH:mm:ss}." +
                        (snapshot.CanCapture ? "" : " Помощник ETW недоступен.")
                    : "Сбор включён. Ожидаю первую минутную сводку."),
            };
        }
        catch (Exception e) when (e is HttpRequestException or ObserverException or OperationCanceledException or JsonException or IOException)
        {
            if (!request.IsCancellationRequested)
                Status = e is ObserverException { Error.Error: ObserverErrors.DiskMonitoringUnsupported }
                    ? "У этой версии Observer ещё нет вкладки «Диски» по сети."
                    : $"Данные дисков не обновились. {e.Message}";
        }
        finally
        {
            if (ReferenceEquals(liveRequest, request)) liveRequest = null;
        }
    }

    public async Task CaptureAsync()
    {
        if (!CanCapture || observer is not { } client || SelectedDisk is not { } disk) return;
        using var request = new CancellationTokenSource();
        captureRequest = request;
        OnPropertyChanged(nameof(CanCapture));
        try
        {
            var result = await client.CaptureDiskAsync(new DiskCaptureRequest(disk, CaptureSeconds), request.Token);
            while (!request.IsCancellationRequested)
            {
                var capture = LiveCapture(result);
                if (observedAt < result.At) observedAt = result.At;
                data = data with { Captures = data.Captures.Where(item => item.Id != result.Id).Prepend(capture).ToArray() };
                RebuildPlot(result.Id);
                if (result.State is not ("queued" or "running")) break;
                await Task.Delay(TimeSpan.FromSeconds(2), request.Token);
                result = await client.DiskCaptureAsync(result.Id, request.Token);
            }
        }
        catch (Exception e) when (e is HttpRequestException or ObserverException or OperationCanceledException or JsonException or IOException)
        {
            if (!request.IsCancellationRequested)
                Status = e is ObserverException refusal ? refusal.Error?.Error switch
                {
                    ObserverErrors.DiskMonitoringDisabled => "Сбор выключен на этой машине.",
                    ObserverErrors.DiskNotMonitored => "Observer сейчас не видит выбранный диск.",
                    ObserverErrors.EtwUnavailable => "Помощник ETW недоступен.",
                    ObserverErrors.DiskCapturePending => "Захват уже запрошен.",
                    ObserverErrors.DiskCaptureLimit => "Достигнут предел захватов за сутки.",
                    ObserverErrors.DiskCaptureNotStored => "Observer не смог сохранить запрос захвата.",
                    _ => $"Захват: {e.Message}",
                } : $"Захват: {e.Message}";
        }
        finally
        {
            if (ReferenceEquals(captureRequest, request)) captureRequest = null;
            OnPropertyChanged(nameof(CanCapture));
        }
    }

    private static DiskActivityCapture LiveCapture(DiskCaptureResult result)
    {
        var state = result.State switch
        {
            "queued" => "в очереди",
            "running" => "запись",
            "complete" => "отчёт готов",
            "partial" => "частичный отчёт",
            "busy" => "помощник занят",
            _ => "захват не удался",
        };
        var report = result.State is "complete" or "partial"
            ? new DiskActivityTraceReport(null, result.Disk, result.Seconds, result.Lost, result.WriteBytes, result.WriteOps,
                result.Processes?.Select(WriteRow).ToArray(), result.Files?.Select(WriteRow).ToArray(), null, null,
                result.Timeline?.Select(second => new DiskActivitySecond(second.At, second.Bytes, second.Operations)).ToArray())
            : null;
        var detail = report is null ? result.Reason :
            $"Без процесса: {DiskActivityData.Size(result.UnknownProcessBytes)}." +
            (result.Timeline is null ? $" Без имени файла: {DiskActivityData.Size(result.UnknownFileBytes)}." : "") +
            (result.UnrankedBytes > 0 ? $" За пределами таблицы процессов: {DiskActivityData.Size(result.UnrankedBytes)}." : "") +
            (result.Reason is { } reason ? $" {reason}" : "");
        return new DiskActivityCapture(result.Id, result.Disk, result.At, state, null, report, detail, Origin: result.Origin);

        static DiskActivityWrite WriteRow(DiskCaptureWrite row) => new(row.Process, row.Pid, row.Path, row.Bytes, row.Operations,
            row.ImagePath, row.CommandLine, row.StartedAt, row.ParentPid);
    }

    public async Task AnalyzeAsync()
    {
        if (!CanAnalyze || SelectedSource is not { } source || SelectedCapture is not { } capture)
            return;
        Busy = true;
        try
        {
            var path = capture.LocalTrace;
            if (path is null)
            {
                Status = "Скачиваю трассу по SSH…";
                path = await remote!.DownloadTraceAsync(source.Folder, capture.Id);
            }
            Status = "Разбираю файл ETL…";
            var start = new ProcessStartInfo("pwsh")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                         Path.Combine(AppContext.BaseDirectory, "Tools", "Read-DiskActivityTrace.ps1"),
                         "-TracePath", path, "-TraceEventDirectory", AppContext.BaseDirectory,
                         "-DiskNumber", capture.Disk.ToString(System.Globalization.CultureInfo.InvariantCulture),
                         "-Volume", TraceVolume })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell не запустился.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException((await errors).Trim());

            var json = await output;
            var report = DiskActivityData.ReadReport(json);
            var analyzed = capture with { LocalTrace = path, Report = report };
            if (SelectedSource == source)
            {
                data = data with { Captures = data.Captures.Select(item => item.Id == capture.Id ? analyzed : item).ToArray() };
                RebuildPlot(capture.Id);
            }
            var destination = DiskActivityData.ReportPath(source.Folder, capture);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllTextAsync(destination, json);
            Status = $"Отчёт сохранён — {destination}";
        }
        catch (Win32Exception e)
        {
            Status = $"Не удалось запустить инструмент разбора или передачи: {e.Message}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            Status = $"Разбор трассы или сохранение отчёта: {e.Message}";
        }
        finally { Busy = false; }
    }

    public string ExportMarkdown()
    {
        var report = new StringBuilder().AppendLine("# Дисковая активность")
            .AppendLine().AppendLine($"{(ShowArchive ? SelectedSource?.Name : SourceStatus)} · диск {SelectedDisk}").AppendLine();
        if (Plot is { } current)
        {
            report.AppendLine($"{current.From.ToLocalTime():dd.MM.yyyy HH:mm} — {current.To.ToLocalTime():dd.MM.yyyy HH:mm}")
                .AppendLine().AppendLine(Summary).AppendLine();
        }
        if (SelectedCapture is { Report: { } trace } capture)
        {
            report.AppendLine($"## {capture.Label}").AppendLine().AppendLine(CaptureStatus).AppendLine();
            AppendWrites(report, "Процессы по записи на диск", trace.DiskWritesByProcess);
            AppendWrites(report, "Файлы по записи на диск", trace.DiskWritesByFile);
            AppendWrites(report, "Файловые запросы записи", trace.FileWritesByFile);
            if (trace.Timeline is { Length: > 0 } timeline)
            {
                report.AppendLine("### Запись процесса по секундам").AppendLine()
                    .AppendLine("| Время | Запись | Операции |").AppendLine("| --- | ---: | ---: |");
                foreach (var second in timeline)
                    report.AppendLine($"| {second.TimeLabel} | {second.Size} | {second.Operations:N0} |");
                report.AppendLine();
            }
        }
        return report.ToString();
    }

    public void ReportExport(string message) => Status = message;

    private void RebuildPlot(string? captureId = null)
    {
        captureId ??= SelectedCapture?.Id;
        var rows = data.Minutes.Where(row => row.Disk == SelectedDisk).ToArray();
        var allCaptures = data.Captures.Where(capture => capture.Disk == SelectedDisk).ToArray();
        Plot = null;
        Minutes = [];
        Summary = "Минутных сводок за выбранный период пока нет.";
        if (rows.Length > 0)
        {
            var start = rows.Min(row => row.From);
            var end = observedAt ?? rows[^1].At;
            if (Period.Window is { } window && end - start > window) start = end - window;
            rows = rows.Where(row => row.At > start || row.At == end).ToArray();
            // Сводка неделима: начало отчёта совпадает с началом первой учтённой минуты.
            if (rows.Length == 0)
            {
                Captures = [];
                SelectedCapture = null;
                OnPropertyChanged(nameof(CanExport));
                return;
            }
            if (rows[0].From < start) start = rows[0].From;
            Minutes = rows.Reverse().ToArray();
            var plottedCaptures = allCaptures.Where(capture => capture.At >= start && capture.At <= end).ToArray();
            if (end > start) Plot = new DiskActivityPlot(start, end, rows, plottedCaptures);
            var covered = rows.Sum(row => row.Seconds);
            var gaps = Math.Max(0, (end - start).TotalSeconds - covered);
            Summary = $"{start.ToLocalTime():dd.MM HH:mm} — {end.ToLocalTime():dd.MM HH:mm}  ·  " +
                $"Чтение {DiskActivityData.Size(rows.Sum(row => (double)row.ReadBytes))} · " +
                $"запись {DiskActivityData.Size(rows.Sum(row => (double)row.WriteBytes))} · " +
                $"операций записи {rows.Sum(row => row.WriteOps):N0} · " +
                $"пик записи {DiskActivityData.Size(rows.Max(row => row.PeakWriteBytesPerSecond))}/с · " +
                $"покрытие {covered / 60:0.#} мин";
            if (gaps >= 1) Summary += $" · без данных {gaps / 60:0.#} мин";
            var busySample = rows.Sum(row => row.BusySampleSeconds ?? 0);
            if (busySample > 0)
                Summary += $" · диск занят {rows.Sum(row => row.BusySeconds ?? 0) / busySample:P0} ({busySample / 60:0.#} мин замера)";
            var missing = rows.Sum(row => row.Missing);
            if (missing > 0) Summary += $" · пропущено замеров {missing:N0}";
            allCaptures = allCaptures.Where(capture => capture.At is null || capture.At >= start).ToArray();
        }
        Captures = allCaptures;
        SelectedCapture = Captures.FirstOrDefault(item => item.Id == captureId)
            ?? Captures.FirstOrDefault(item => item.Report is not null)
            ?? Captures.FirstOrDefault();
        OnPropertyChanged(nameof(CanExport));
    }

    private void SaveSources()
    {
        if (settingsPath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(Sources));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = $"Список папок не сохранён: {e.Message}";
        }
    }

    private static void AppendWrites(StringBuilder output, string heading, DiskActivityWrite[]? rows)
    {
        if (rows is not { Length: > 0 }) return;
        output.AppendLine($"### {heading}").AppendLine()
            .AppendLine("| Процесс | Путь | Объём | Операции |")
            .AppendLine("| --- | --- | ---: | ---: |");
        foreach (var row in rows)
            output.AppendLine($"| {Escape(row.ProcessLabel)} | {Escape(row.Target ?? "")} | {row.Size} | {row.Operations:N0} |");
        foreach (var row in rows.Where(row => row.HasCommandLine))
            output.AppendLine().AppendLine($"Команда запуска {Escape(row.ProcessLabel)}").AppendLine().AppendLine(Escape(row.CommandLine!));
        output.AppendLine();
    }

    private static string Escape(string value) => value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
