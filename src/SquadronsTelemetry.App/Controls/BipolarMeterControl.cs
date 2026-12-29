using System.Windows;
using System.Windows.Media;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// Center-zero bipolar deflection bar for signed telemetry and stick axes (Pitch, Roll, Yaw Rate,
/// Surge, Sway, Heave). Deflects left for negative values and right for positive values from a
/// crisp center zero notch so 0.0° / 0.00 G reads unmistakably as flat/centered instead of 50% full.
/// </summary>
public sealed class BipolarMeterControl : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(BipolarMeterControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxAbsValueProperty =
        DependencyProperty.Register(nameof(MaxAbsValue), typeof(double), typeof(BipolarMeterControl),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty =
        DependencyProperty.Register(nameof(FillBrush), typeof(Brush), typeof(BipolarMeterControl),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(56, 189, 248)), FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double MaxAbsValue
    {
        get => (double)GetValue(MaxAbsValueProperty);
        set => SetValue(MaxAbsValueProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    private static readonly Brush TrackBgBrush = new SolidColorBrush(Color.FromRgb(14, 18, 25)); // #0E1219 BgInset
    private static readonly Pen TrackBorderPen = new(new SolidColorBrush(Color.FromRgb(38, 48, 65)), 1.0); // #263041
    private static readonly Pen CenterNotchPen = new(new SolidColorBrush(Color.FromRgb(132, 148, 171)), 1.5); // #8494AB

    static BipolarMeterControl()
    {
        TrackBgBrush.Freeze();
        TrackBorderPen.Freeze();
        CenterNotchPen.Freeze();
    }

    public BipolarMeterControl()
    {
        Height = 10;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 6 || h < 4)
            return;

        dc.DrawRoundedRectangle(TrackBgBrush, TrackBorderPen, new Rect(0.5, 0.5, w - 1.0, h - 1.0), 4, 4);

        double maxAbs = MaxAbsValue > 0.0001 ? MaxAbsValue : 1.0;
        double norm = Math.Clamp(Value / maxAbs, -1.0, 1.0);
        double midX = w * 0.5;
        double halfTrack = Math.Max(0.0, midX - 2.0);
        double barLen = Math.Abs(norm) * halfTrack;

        if (barLen >= 1.0)
        {
            double x = norm >= 0.0 ? midX : midX - barLen;
            dc.DrawRoundedRectangle(FillBrush, null, new Rect(x, 2.0, barLen, Math.Max(2.0, h - 4.0)), 2, 2);
        }

        // Crisp center zero notch
        dc.DrawLine(CenterNotchPen, new Point(midX, 1.0), new Point(midX, h - 1.0));
    }
}
