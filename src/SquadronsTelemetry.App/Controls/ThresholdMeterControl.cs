using System.Windows;
using System.Windows.Media;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// Crisp lightweight sensor progress meter with an illuminated vertical threshold tick marker
/// so users can see exactly where live Audio Spike, Screen Flash, or Shield Drop readings cross
/// their configured trigger sensitivity.
/// </summary>
public sealed class ThresholdMeterControl : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(ThresholdMeterControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(ThresholdMeterControl),
            new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThresholdPercentProperty =
        DependencyProperty.Register(nameof(ThresholdPercent), typeof(double), typeof(ThresholdMeterControl),
            new FrameworkPropertyMetadata(50.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty =
        DependencyProperty.Register(nameof(FillBrush), typeof(Brush), typeof(ThresholdMeterControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThresholdBrushProperty =
        DependencyProperty.Register(nameof(ThresholdBrush), typeof(Brush), typeof(ThresholdMeterControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush TrackBg = Freeze(new SolidColorBrush(Color.FromRgb(0x0E, 0x12, 0x19)));
    private static readonly Pen TrackBorder = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x26, 0x30, 0x41))), 1.0));
    private static readonly Brush DefaultFill = Freeze(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)));
    private static readonly Brush DefaultThreshold = Freeze(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double ThresholdPercent { get => (double)GetValue(ThresholdPercentProperty); set => SetValue(ThresholdPercentProperty, value); }
    public Brush? FillBrush { get => (Brush?)GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }
    public Brush? ThresholdBrush { get => (Brush?)GetValue(ThresholdBrushProperty); set => SetValue(ThresholdBrushProperty, value); }

    public ThresholdMeterControl()
    {
        Height = 12;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 8 || h < 4)
            return;

        double barY = 2.0;
        double barH = Math.Max(4.0, h - 4.0);
        dc.DrawRoundedRectangle(TrackBg, TrackBorder, new Rect(0.5, barY, w - 1.0, barH), 3, 3);

        double max = Maximum > 0.0001 ? Maximum : 100.0;
        double valRatio = double.IsFinite(Value) ? Math.Clamp(Value / max, 0.0, 1.0) : 0.0;
        double innerW = Math.Max(0.0, w - 3.0);

        if (valRatio > 0.002)
        {
            double fillW = Math.Max(2.0, innerW * valRatio);
            dc.DrawRoundedRectangle(FillBrush ?? DefaultFill, null, new Rect(1.5, barY + 1.0, fillW, Math.Max(2.0, barH - 2.0)), 2, 2);
        }

        double threshRatio = double.IsFinite(ThresholdPercent) ? Math.Clamp(ThresholdPercent / 100.0, 0.02, 0.98) : -1.0;
        if (threshRatio > 0.0)
        {
            double tx = Math.Round(1.5 + innerW * threshRatio) + 0.5;
            var tickPen = new Pen(ThresholdBrush ?? DefaultThreshold, 2.0);
            dc.DrawLine(tickPen, new Point(tx, 0.0), new Point(tx, h));
        }
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        if (obj.CanFreeze) obj.Freeze();
        return obj;
    }
}
