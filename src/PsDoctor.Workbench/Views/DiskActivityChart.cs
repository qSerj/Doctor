using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace PsDoctor.Workbench.Views;

public sealed class DiskActivityChart : Control
{
    public static readonly StyledProperty<DiskActivityPlot?> PlotProperty =
        AvaloniaProperty.Register<DiskActivityChart, DiskActivityPlot?>(nameof(Plot));

    public static readonly StyledProperty<DiskActivityCapture?> SelectedCaptureProperty =
        AvaloniaProperty.Register<DiskActivityChart, DiskActivityCapture?>(nameof(SelectedCapture),
            defaultBindingMode: BindingMode.TwoWay);

    private static readonly IBrush Caption = new SolidColorBrush(Color.Parse("#AEB8C5"));
    private static readonly IBrush ReadColor = new SolidColorBrush(Color.Parse("#81BAE8"));
    private static readonly IBrush WriteColor = new SolidColorBrush(Color.Parse("#EDA36D"));
    private static readonly IBrush TraceColor = new SolidColorBrush(Color.Parse("#CCB4EE"));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#343C46")));
    private static readonly IPen ReadPen = new Pen(ReadColor, 1.5);
    private static readonly IPen WritePen = new Pen(WriteColor, 1.75);
    private static readonly IPen TracePen = new Pen(TraceColor);
    private static readonly IPen SelectedTracePen = new Pen(TraceColor, 2.5);
    private static readonly Typeface CaptionTypeface = new(FontFamily.Default);

    static DiskActivityChart() => AffectsRender<DiskActivityChart>(PlotProperty, SelectedCaptureProperty);

    public DiskActivityPlot? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }
    public DiskActivityCapture? SelectedCapture
    {
        get => GetValue(SelectedCaptureProperty);
        set => SetValue(SelectedCaptureProperty, value);
    }

    private Rect Area => new(56, 22, Math.Max(0, Bounds.Width - 72), Math.Max(0, Bounds.Height - 47));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        if (Plot is not { } plot)
        {
            DrawText(context, "График появится после загрузки минутных сводок.", new Point(12, 12), Caption);
            return;
        }
        var area = Area;
        if (area.Width <= 0 || area.Height <= 0) return;

        var fastest = plot.Minutes.Max(minute => Math.Max(minute.ReadRate, minute.WriteRate));
        var scale = fastest >= 1_000_000 ? 1_000_000 : 1000;
        var max = Math.Max(1, fastest / scale);
        for (var index = 0; index <= 4; index++)
        {
            var y = area.Bottom - area.Height * index / 4;
            context.DrawLine(GridPen, new Point(area.Left, y), new Point(area.Right, y));
            DrawText(context, (max * index / 4).ToString("0.##"), new Point(5, y - 7), Caption);
        }
        DrawText(context, scale == 1000 ? "КБ/с" : "МБ/с", new Point(5, 1), Caption);
        DrawText(context, "Чтение", new Point(area.Left, 1), ReadColor);
        DrawText(context, "Запись", new Point(area.Left + 62, 1), WriteColor);
        DrawText(context, "Захваты", new Point(area.Left + 124, 1), TraceColor);

        var duration = plot.To - plot.From;
        var timeFormat = duration < TimeSpan.FromMinutes(5) ? "HH:mm:ss" :
            duration < TimeSpan.FromDays(1) ? "HH:mm" : "dd.MM HH:mm";
        for (var index = 0; index <= 4; index++)
        {
            var at = plot.From + duration * (index / 4.0);
            var label = Text(at.ToLocalTime().ToString(timeFormat), Caption);
            var x = X(at, area, plot) - label.Width / 2;
            context.DrawText(label, new Point(Math.Clamp(x, 0, Math.Max(0, Bounds.Width - label.Width)), area.Bottom + 5));
        }

        using (context.PushClip(area))
        {
            foreach (var minute in plot.Minutes.Where(minute => minute.Seconds > 0))
            {
                var to = X(minute.At, area, plot);
                var from = minute.Missing > 0 ? Math.Max(area.Left, to - 3) : X(minute.From, area, plot);
                DrawMinute(context, ReadPen, area, from, to, minute.ReadRate / scale / max);
                DrawMinute(context, WritePen, area, from, to, minute.WriteRate / scale / max);
            }
            foreach (var capture in plot.Captures)
            {
                if (capture.At is not { } at) continue;
                var x = X(at, area, plot);
                var pen = capture.Id == SelectedCapture?.Id ? SelectedTracePen : TracePen;
                context.DrawLine(pen, new Point(x, area.Top), new Point(x, area.Bottom));
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var area = Area;
        var position = e.GetPosition(this);
        if (Plot is not { } plot || area.Width <= 0 || !area.Contains(position)) return;
        var candidate = plot.Captures.Where(capture => capture.At.HasValue)
            .MinBy(capture => Math.Abs(X(capture.At!.Value, area, plot) - position.X));
        if (candidate?.At is not { } at || Math.Abs(X(at, area, plot) - position.X) > 8) return;
        SetCurrentValue(SelectedCaptureProperty, candidate);
        e.Handled = true;
    }

    private static double X(DateTimeOffset at, Rect area, DiskActivityPlot plot) =>
        area.Left + area.Width * Math.Clamp((at - plot.From).TotalSeconds / (plot.To - plot.From).TotalSeconds, 0, 1);

    private static void DrawMinute(DrawingContext context, IPen pen, Rect area, double from, double to, double ratio)
    {
        var y = area.Bottom - 1 - (area.Height - 2) * ratio;
        context.DrawLine(pen, new Point(from, y), new Point(to, y));
    }

    private static FormattedText Text(string text, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, Avalonia.Media.FlowDirection.LeftToRight, CaptionTypeface, 11, brush);

    private static void DrawText(DrawingContext context, string text, Point position, IBrush brush) =>
        context.DrawText(Text(text, brush), position);
}
