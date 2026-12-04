using System.ComponentModel;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PsDoctor.Workbench.ViewModels;

namespace PsDoctor.Workbench.Views;

public sealed partial class DiskActivityView : UserControl
{
    private DiskActivityViewModel model => (DiskActivityViewModel)DataContext!;
    private DiskActivityViewModel? attached;
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    public DiskActivityView()
    {
        AvaloniaXamlLoader.Load(this);
        Loaded += async (_, _) =>
        {
            if (DataContext is not DiskActivityViewModel current) return;
            attached = current;
            current.SetVisible(true);
            current.PropertyChanged += ЗахватИзменился;
            refreshTimer.Start();
            await current.RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            refreshTimer.Stop();
            if (attached is not { } current) return;
            attached = null;
            current.PropertyChanged -= ЗахватИзменился;
            current.SetVisible(false);
        };
        refreshTimer.Tick += async (_, _) =>
        {
            if (IsEffectivelyVisible && attached is { } current) await current.RefreshAsync(automatic: true);
        };
    }

    private void ЗахватИзменился(object? sender, PropertyChangedEventArgs e)
    {
        if (model.Busy || e.PropertyName != nameof(model.HasCaptureReport) ||
            this.FindControl<TabControl>("ДеталиДиска") is not { } details) return;
        details.SelectedIndex = model.HasCaptureReport ? 0 : 3;
    }

    private async void ИсточникВыбран(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is DiskActivityViewModel { ShowArchive: true } current &&
            sender is ComboBox { SelectedItem: DiskActivitySource source } && source != current.SelectedSource)
        {
            model.SelectedSource = source;
            await model.RefreshAsync();
        }
    }

    private async void ДобавитьПапку(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } window) return;
        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Папка журналов дисковой активности",
            AllowMultiple = false,
        });
        if (folders.Count != 1) return;
        using var folder = folders[0];
        var nameBox = this.FindControl<TextBox>("ИмяИсточника")!;
        model.AddSource(folder.Path.LocalPath, nameBox.Text);
        nameBox.Text = "";
        await model.RefreshAsync();
    }

    private async void УбратьИсточник(object? sender, RoutedEventArgs e)
    {
        model.RemoveSource();
        await model.RefreshAsync();
    }

    private async void Обновить(object? sender, RoutedEventArgs e) => await model.RefreshAsync();

    private async void ЗапуститьЗахват(object? sender, RoutedEventArgs e) => await model.CaptureAsync();

    private async void Разобрать(object? sender, RoutedEventArgs e)
    {
        await model.AnalyzeAsync();
        if (model.HasCaptureReport && this.FindControl<TabControl>("ДеталиДиска") is { } details)
            details.SelectedIndex = 0;
    }

    private async void СохранитьОтчёт(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } window || !model.CanExport) return;
        var contents = model.ExportMarkdown();
        using var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Отчёт о дисковой активности",
            SuggestedFileName = "Дисковая активность.md",
            DefaultExtension = "md",
            FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"] }],
        });
        if (file is null) return;
        try
        {
            await using var target = await file.OpenWriteAsync();
            if (target.CanSeek) target.SetLength(0);
            await using var writer = new StreamWriter(target, new UTF8Encoding(false), leaveOpen: true);
            await writer.WriteAsync(contents);
            model.ReportExport($"Отчёт сохранён — {file.Path.LocalPath}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            model.ReportExport($"Отчёт не сохранён: {error.Message}");
        }
    }
}
