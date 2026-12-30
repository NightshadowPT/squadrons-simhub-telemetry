using System.Windows;
using System.Windows.Media;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// Industrial segmented horizontal LED bargraph for signed 6DOF telemetry axes (Pitch, Roll,
/// Yaw Rate, Surge, Sway, Heave). Displays recessed dark unlit LED segments with a crisp center
/// zero notch and illuminates LED cells outward from center (with optional dual-color gradient
/// toward peak deflection) so 0.0 reads unmistakably as level/centered.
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

    public static readonly DependencyProperty PeakFillBrushProperty =
        DependencyProperty.Register(nameof(PeakFillBrush), typeof(Brush), typeof(BipolarMeterControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public Brush? PeakFillBrush
    {
        get => (Brush?)GetValue(PeakFillBrushProperty);
        set => SetValue(PeakFillBrushProperty, value);
    }

    private static readonly Brush TrackBgBrush = new SolidColorBrush(Color.FromRgb(10, 12, 15));          // #0A0C0F
    private static readonly Pen TrackBorderPen = new(new SolidColorBrush(Color.FromRgb(39, 46, 58)), 1.0); // #272E3A
    private static readonly Brush UnlitSegmentBrush = new SolidColorBrush(Color.FromRgb(27, 33, 42));      // Dim hardware LED cell
    private static readonly Brush SpecularStripBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255));
    private static readonly Pen CenterNotchPen = new(new SolidColorBrush(Color.FromRgb(142, 154, 168)), 1.5); // #8E9AA8

    static BipolarMeterControl()
    {
        TrackBgBrush.Freeze();
        TrackBorderPen.Freeze();
        UnlitSegmentBrush.Freeze();
        SpecularStripBrush.Freeze();
        CenterNotchPen.Freeze();
    }

    public BipolarMeterControl()
    {
        Height = 13;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 14 || h < 6)
            return;

        dc.DrawRoundedRectangle(TrackBgBrush, TrackBorderPen, new Rect(0.5, 0.5, w - 1.0, h - 1.0), 2, 2);

        double maxAbs = MaxAbsValue > 0.0001 ? MaxAbsValue : 1.0;
        double norm = Math.Clamp(Value / maxAbs, -1.0, 1.0);

        // Compute symmetrical segmented LED layout on left & right of center zero notch
        double midX = Math.Round(w * 0.5);
        double halfInnerW = Math.Max(0.0, midX - 4.0);
        const double segPitch = 6.0;
        const double segWidth = 4.0;
        int cellsPerSide = Math.Max(1, (int)(halfInnerW / segPitch));
        int litCells = (int)Math.Round(Math.Abs(norm) * cellsPerSide);
        if (Math.Abs(norm) > 0.015 && litCells == 0)
            litCells = 1;

        double segY = 2.5;
        double segH = Math.Max(3.0, h - 5.0);
        Brush primary = FillBrush;
        Brush peak = PeakFillBrush ?? primary;

        // Draw left half (-1.0 .. 0) and right half (0 .. +1.0) LED cells
        for (int i = 0; i < cellsPerSide; i++)
        {
            double distFromCenter = 2.5 + i * segPitch;
            double frac = (double)(i + 1) / cellsPerSide;
            Brush activeBrush = frac >= 0.65 ? peak : primary;

            // Left segment (negative deflection)
            double lx = midX - distFromCenter - segWidth;
            bool leftLit = norm < 0.0 && i < litCells;
            if (lx >= 2.0)
            {
                var rLeft = new Rect(lx, segY, segWidth, segH);
                dc.DrawRectangle(leftLit ? activeBrush : UnlitSegmentBrush, null, rLeft);
                if (leftLit)
                    dc.DrawRectangle(SpecularStripBrush, null, new Rect(lx, segY, segWidth, 1.5));
            }

            // Right segment (positive deflection)
            double rx = midX + distFromCenter;
            bool rightLit = norm > 0.0 && i < litCells;
            if (rx + segWidth <= w - 2.0)
            {
                var rRight = new Rect(rx, segY, segWidth, segH);
                dc.DrawRectangle(rightLit ? activeBrush : UnlitSegmentBrush, null, rRight);
                if (rightLit)
                    dc.DrawRectangle(SpecularStripBrush, null, new Rect(rx, segY, segWidth, 1.5));
            }
        }

        // Crisp center zero notch
        dc.DrawLine(CenterNotchPen, new Point(midX, 1.0), new Point(midX, h - 1.0));
    }
}
