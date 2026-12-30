using System.Windows;
using System.Windows.Media;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// Scalable sharp-cornered segmented horizontal LED progress bar (0..Maximum)
/// for Propulsion Throttle, Boost Cap, and ButtKicker/ShakeIt intensity meters.
/// Interpolates lit LED segments from molten orange (#FF5500) to amber (#FFA500).
/// </summary>
public sealed class SegmentedBarControl : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(SegmentedBarControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(SegmentedBarControl),
            new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StartColorProperty =
        DependencyProperty.Register(nameof(StartColor), typeof(Color), typeof(SegmentedBarControl),
            new FrameworkPropertyMetadata(Color.FromRgb(0xFF, 0x55, 0x00), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EndColorProperty =
        DependencyProperty.Register(nameof(EndColor), typeof(Color), typeof(SegmentedBarControl),
            new FrameworkPropertyMetadata(Color.FromRgb(0xFF, 0xA5, 0x00), FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public Color StartColor { get => (Color)GetValue(StartColorProperty); set => SetValue(StartColorProperty, value); }
    public Color EndColor { get => (Color)GetValue(EndColorProperty); set => SetValue(EndColorProperty, value); }

    private static readonly Brush TrackBgBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x0C, 0x0F));
    private static readonly Pen TrackBorderPen = new(new SolidColorBrush(Color.FromRgb(0x27, 0x2E, 0x3A)), 1.0);
    private static readonly Brush UnlitCellBrush = new SolidColorBrush(Color.FromRgb(0x1F, 0x26, 0x31));
    private static readonly Brush TopGlossBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));

    static SegmentedBarControl()
    {
        TrackBgBrush.Freeze();
        TrackBorderPen.Freeze();
        UnlitCellBrush.Freeze();
        TopGlossBrush.Freeze();
    }

    public SegmentedBarControl()
    {
        Height = 12;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 12 || h < 6)
            return;

        // Sharp-edged recessed LED housing (#0A0C0F cavity, 1px #272E3A frame)
        dc.DrawRectangle(TrackBgBrush, TrackBorderPen, new Rect(0.5, 0.5, w - 1.0, h - 1.0));

        double max = Maximum > 0.0001 ? Maximum : 100.0;
        double frac = Math.Clamp(Value / max, 0.0, 1.0);

        const double pad = 2.5;
        const double cellW = 6.0;
        const double gap = 2.0;
        const double pitch = cellW + gap;

        double innerW = Math.Max(0.0, w - pad * 2.0);
        int totalCells = Math.Max(1, (int)((innerW + gap) / pitch));
        int litCells = (int)Math.Round(frac * totalCells);
        if (frac > 0.005 && litCells == 0)
            litCells = 1;

        double cellH = Math.Max(3.0, h - pad * 2.0);
        Color c0 = StartColor;
        Color c1 = EndColor;

        for (int i = 0; i < totalCells; i++)
        {
            double x = pad + i * pitch;
            if (x + cellW > w - 1.5)
                break;

            var rect = new Rect(x, pad, cellW, cellH);
            if (i < litCells)
            {
                double t = totalCells > 1 ? (double)i / (totalCells - 1) : 0.0;
                byte r = (byte)Math.Round(c0.R + (c1.R - c0.R) * t);
                byte g = (byte)Math.Round(c0.G + (c1.G - c0.G) * t);
                byte b = (byte)Math.Round(c0.B + (c1.B - c0.B) * t);
                var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
                brush.Freeze();
                dc.DrawRectangle(brush, null, rect);
                dc.DrawRectangle(TopGlossBrush, null, new Rect(x, pad, cellW, 1.5));
            }
            else
            {
                dc.DrawRectangle(UnlitCellBrush, null, rect);
            }
        }
    }
}
