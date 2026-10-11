using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using PsDoctor.Core.Observation;

namespace PsDoctor.App.Views;

/// <summary>
/// Уведомление «мало места» (Э6.7, спецификация интерфейса, №8): небольшое окно в правом нижнем углу поверх остальных, без
/// фокуса — ProShow не теряет клавиатуру, работа не блокируется. Само не исчезает: Оля, вернувшись, увидит его.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DiskWarningWindow : Window
{
    private const double Gap = 12;
    private readonly int slot;

    /// <param name="slot">Номер среди открытых уведомлений: второе встаёт над первым.</param>
    /// <param name="pressed">Нажатая кнопка, <see cref="DiskWarningKinds"/>; окно после неё закрывается.</param>
    public DiskWarningWindow(DiskSpace disk, int slot, WindowIcon? icon, Action<string> pressed)
    {
        Disk = disk;
        this.slot = slot;
        Title = "Мало места на диске";
        Icon = icon;
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowDecorations = WindowDecorations.None;

        var cleanup = MainWindow.DialogButton("Открыть очистку диска");
        cleanup.IsDefault = false;
        cleanup.Click += (_, _) => { pressed(DiskWarningKinds.Cleanup); Close(); };
        var ok = MainWindow.DialogButton("Понятно", primary: true);
        ok.IsDefault = false;
        ok.Click += (_, _) => { pressed(DiskWarningKinds.Dismissed); Close(); };
        Content = new Border
        {
            BorderThickness = new Thickness(1),
            Classes = { "card" },
            Child = MainWindow.Page("IconDisk", "warn", $"Мало места на диске {DiskName(disk)}", Text(disk), MainWindow.Buttons(cleanup, ok)),
        };
        Opened += (_, _) => Place();
        SizeChanged += (_, _) => Place();
    }

    public DiskSpace Disk { get; }

    /// <summary>Что случилось и что делать: без технических слов, звонок — если непонятно, что удалить.</summary>
    public static string Text(DiskSpace disk) =>
        $"Осталось {Gigabytes(disk.FreeBytes)}. Когда место кончится, ProShow не сможет сохранить проект или дописать фильм. " +
        "Освободите место: удалите ненужное или перенесите на другой диск. Если непонятно, что удалить, позвоните.";

    /// <summary>«C:» из «C:\».</summary>
    public static string DiskName(DiskSpace disk) => disk.Root.TrimEnd('\\', '/');

    /// <summary>Гигабайты двоичные — те же, что у порога правила, с одним знаком.</summary>
    public static string Gigabytes(long bytes) =>
        (bytes / (1024d * 1024 * 1024)).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ";

    /// <summary>Правый нижний угол рабочей области экрана, над панелью задач; следующее уведомление — выше.</summary>
    private void Place()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }
        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        var width = (int)Math.Ceiling(Bounds.Width * scaling);
        var height = (int)Math.Ceiling(Bounds.Height * scaling);
        var gap = (int)Math.Ceiling(Gap * scaling);
        Position = new PixelPoint(area.Right - width - gap, area.Bottom - (height + gap) * (slot + 1));
    }
}
