using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PsDoctor.Workbench.ViewModels;

public sealed record DiskActivityPeriod(string Name, TimeSpan? Window);

public sealed class DiskActivityViewModel : ObservableObject
{
    private readonly string settingsPath;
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
    private string summary = "";
    private string traceVolume = "C:";
    private bool busy;

    public DiskActivityViewModel(string settingsPath)
    {
        this.settingsPath = settingsPath;
        period = Periods[0];
        try
        {
            if (File.Exists(settingsPath))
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
    }

    public ObservableCollection<DiskActivitySource> Sources { get; } = [];
    public IReadOnlyList<DiskActivityPeriod> Periods { get; } =
        [new("Час", TimeSpan.FromHours(1)), new("Сутки", TimeSpan.FromDays(1)), new("Весь журнал", null)];

    public DiskActivitySource? SelectedSource
    {
        get => selectedSource;
        set
        {
            if (!SetProperty(ref selectedSource, value)) return;
            data = new([], [], 0);
            Disks = [];
            SelectedDisk = null;
            SelectedCapture = null;
            Status = value is null ? "Добавьте папку с журналами Doctor." : "";
            RebuildPlot();
            OnPropertyChanged(nameof(CanRefresh));
        }
    }

    public IReadOnlyList<int> Disks { get => disks; private set => SetProperty(ref disks, value); }

    public int? SelectedDisk
    {
        get => selectedDisk;
        set
        {
            if (SetProperty(ref selectedDisk, value)) RebuildPlot();
        }
    }

    public DiskActivityPeriod Period
    {
        get => period;
        set
        {
            if (value is not null && SetProperty(ref period, value)) RebuildPlot();
        }
    }

    public DiskActivityPlot? Plot { get => plot; private set => SetProperty(ref plot, value); }
    public IReadOnlyList<DiskActivityMinute> Minutes { get => minutes; private set => SetProperty(ref minutes, value); }
    public IReadOnlyList<DiskActivityCapture> Captures { get => captures; private set => SetProperty(ref captures, value); }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string Summary { get => summary; private set => SetProperty(ref summary, value); }
    public bool CanRefresh => !Busy && SelectedSource is not null;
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
        SelectedCapture is { State: "сохранена", LocalTrace: not null } &&
        TraceVolume is [var letter, ':'] && char.IsAsciiLetter(letter);

    public string CaptureStatus => SelectedCapture switch
    {
        null => "Выберите захват в списке или на графике.",
        { Report: { } result } => $"{result.DurationSeconds:0.#} с · запись на диск {DiskActivityData.Size(result.DiskWriteBytes ?? 0)}" +
            $" · потеряно событий {result.EventsLost:N0}" +
            (result.FileWriteVolume is { } volume ? $" · файловые запросы для {volume}" : ""),
        { Detail: { Length: > 0 } detail } => detail,
        { State: "сохранена", LocalTrace: null } => "Отчёт ещё не загружен. Скопируйте .etl или готовый отчёт JSON в папку источника.",
        { State: "сохранена" } when !OperatingSystem.IsWindows() => "Для этой трассы нужен готовый отчёт JSON или Workbench на Windows.",
        { State: "сохранена" } => "Трасса доступна. Укажите том для учёта файловых запросов и нажмите «Разобрать».",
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

    public async Task RefreshAsync()
    {
        if (SelectedSource is not { } source || Busy) return;
        Busy = true;
        Status = "Читаю журналы…";
        try
        {
            var loaded = await Task.Run(() => DiskActivityData.Load(source.Folder));
            if (SelectedSource != source) return;
            var oldDisk = SelectedDisk;
            var oldCapture = SelectedCapture?.Id;
            data = loaded;
            Disks = data.Minutes.Select(row => row.Disk).Concat(data.Captures.Select(row => row.Disk))
                .Distinct().Order().ToArray();
            SelectedDisk = oldDisk is { } disk && Disks.Contains(disk) ? disk : Disks.Count > 0 ? Disks[0] : null;
            RebuildPlot(oldCapture);
            Status = Disks.Count == 0 ? "В папке пока нет записей дискового наблюдения."
                : $"Прочитано минутных сводок: {data.Minutes.Count:N0}. Захватов и событий: {data.Captures.Count:N0}.";
            if (data.Unreadable > 0) Status += $" Непрочитанных записей и файлов: {data.Unreadable:N0}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = $"Папка не прочитана: {e.Message}";
        }
        finally { Busy = false; }
    }

    public async Task AnalyzeAsync()
    {
        if (!CanAnalyze || SelectedSource is not { } source || SelectedCapture is not { LocalTrace: { } path } capture)
            return;
        Busy = true;
        Status = "Разбираю файл ETL…";
        try
        {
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
            var analyzed = capture with { Report = report };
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
            Status = $"Не удалось запустить pwsh для разбора трассы: {e.Message}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Status = $"Разбор трассы или сохранение отчёта: {e.Message}";
        }
        finally { Busy = false; }
    }

    public string ExportMarkdown()
    {
        var report = new StringBuilder().AppendLine("# Дисковая активность")
            .AppendLine().AppendLine($"{SelectedSource?.Name} · диск {SelectedDisk}").AppendLine();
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
            var end = rows[^1].At;
            if (Period.Window is { } window && end - start > window) start = end - window;
            rows = rows.Where(row => row.At > start || row.At == end).ToArray();
            // Сводка неделима: начало отчёта совпадает с началом первой учтённой минуты.
            if (rows[0].From < start) start = rows[0].From;
            Minutes = rows.Reverse().ToArray();
            var plottedCaptures = allCaptures.Where(capture => capture.At >= start && capture.At <= end).ToArray();
            if (end > start) Plot = new DiskActivityPlot(start, end, rows, plottedCaptures);
            var covered = rows.Sum(row => row.Seconds);
            var gaps = Math.Max(0, (end - start).TotalSeconds - covered);
            Summary = $"Чтение {DiskActivityData.Size(rows.Sum(row => (double)row.ReadBytes))} · " +
                $"запись {DiskActivityData.Size(rows.Sum(row => (double)row.WriteBytes))} · " +
                $"операций записи {rows.Sum(row => row.WriteOps):N0} · " +
                $"пик записи {DiskActivityData.Size(rows.Max(row => row.PeakWriteBytesPerSecond))}/с · " +
                $"покрытие {covered / 60:0.#} мин";
            if (gaps >= 1) Summary += $" · без данных {gaps / 60:0.#} мин";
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
            .AppendLine("| Процесс | Файл | Объём | Операции |")
            .AppendLine("| --- | --- | ---: | ---: |");
        foreach (var row in rows)
            output.AppendLine($"| {Escape(row.ProcessLabel)} | {Escape(row.Path ?? "")} | {row.Size} | {row.Operations:N0} |");
        output.AppendLine();
    }

    private static string Escape(string value) => value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
