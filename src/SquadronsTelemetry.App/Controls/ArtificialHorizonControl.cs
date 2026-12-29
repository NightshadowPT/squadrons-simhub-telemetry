using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// High-FPS vector Starfighter Artificial Horizon (Attitude Indicator) showing live Pitch ladder,
/// Roll bank arc, Yaw compass heading, and dynamic Sway/Heave G-vector reticle.
/// </summary>
public sealed class ArtificialHorizonControl : FrameworkElement
{
    public static readonly DependencyProperty PitchDegreesProperty =
        DependencyProperty.Register(nameof(PitchDegrees), typeof(double), typeof(ArtificialHorizonControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RollDegreesProperty =
        DependencyProperty.Register(nameof(RollDegrees), typeof(double), typeof(ArtificialHorizonControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YawDegreesProperty =
        DependencyProperty.Register(nameof(YawDegrees), typeof(double), typeof(ArtificialHorizonControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SwayGProperty =
        DependencyProperty.Register(nameof(SwayG), typeof(double), typeof(ArtificialHorizonControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HeaveGProperty =
        DependencyProperty.Register(nameof(HeaveG), typeof(double), typeof(ArtificialHorizonControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double PitchDegrees { get => (double)GetValue(PitchDegreesProperty); set => SetValue(PitchDegreesProperty, value); }
    public double RollDegrees { get => (double)GetValue(RollDegreesProperty); set => SetValue(RollDegreesProperty, value); }
    public double YawDegrees { get => (double)GetValue(YawDegreesProperty); set => SetValue(YawDegreesProperty, value); }
    public double SwayG { get => (double)GetValue(SwayGProperty); set => SetValue(SwayGProperty, value); }
    public double HeaveG { get => (double)GetValue(HeaveGProperty); set => SetValue(HeaveGProperty, value); }

    private static readonly Brush SkyBrush = new SolidColorBrush(Color.FromRgb(18, 33, 48));
    private static readonly Brush GroundBrush = new SolidColorBrush(Color.FromRgb(30, 22, 18));
    private static readonly Brush FrameBgBrush = new SolidColorBrush(Color.FromRgb(14, 18, 25)); // #0E1219 BgInset
    private static readonly Pen HorizonPen = new(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 2.0);
    private static readonly Pen PitchLadderPen = new(new SolidColorBrush(Color.FromArgb(185, 154, 168, 188)), 1.2);
    private static readonly Pen RingPen = new(new SolidColorBrush(Color.FromRgb(64, 80, 102)), 2.0);
    private static readonly Pen ReticlePen = new(new SolidColorBrush(Color.FromRgb(249, 115, 22)), 2.4); // #F97316 BrandEmber
    private static readonly Brush GDotBrush = new SolidColorBrush(Color.FromRgb(74, 222, 128)); // #4ADE80
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(230, 237, 246)); // #E6EDF6
    private static readonly Typeface MonoTypeface = new("Consolas");

    static ArtificialHorizonControl()
    {
        SkyBrush.Freeze();
        GroundBrush.Freeze();
        FrameBgBrush.Freeze();
        HorizonPen.Freeze();
        PitchLadderPen.Freeze();
        RingPen.Freeze();
        ReticlePen.Freeze();
        GDotBrush.Freeze();
        TextBrush.Freeze();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 52)
            return;

        // Reserve top 26 px cleanly for the HDG pill so the 0 deg bank tick on the bezel is NEVER obscured
        const double headerReserve = 26.0;
        double availH = Math.Max(40.0, h - headerReserve - 6.0);
        double size = Math.Min(w - 16.0, availH);
        double radius = size * 0.5;
        var center = new Point(w * 0.5, headerReserve + radius + 3.0);

        dc.DrawRoundedRectangle(FrameBgBrush, null, new Rect(0, 0, w, h), 6, 6);

        // Heading pill centered cleanly above the circular bezel
        string hdgText = $"HDG {YawDegrees:000.0}°";
        var ft = new FormattedText(
            hdgText,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            12,
            TextBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        double pillW = ft.Width + 16;
        var pillRect = new Rect(center.X - pillW * 0.5, 2, pillW, 20);
        dc.DrawRoundedRectangle(FrameBgBrush, RingPen, pillRect, 4, 4);
        dc.DrawText(ft, new Point(pillRect.X + 8, pillRect.Y + 2));

        // Clip inside circular instrument bezel
        var clipGeo = new EllipseGeometry(center, radius, radius);
        dc.PushClip(clipGeo);

        // Rotate and shift horizon by Roll & Pitch (SimHub convention: +Pitch = nose down -> horizon moves UP)
        dc.PushTransform(new RotateTransform(-RollDegrees, center.X, center.Y));

        double pxPerDeg = radius / 45.0;
        double pitchOffset = Math.Clamp(PitchDegrees, -85, 85) * pxPerDeg;
        double horizonY = center.Y - pitchOffset;

        dc.DrawRectangle(SkyBrush, null, new Rect(center.X - size, horizonY - size * 2, size * 2, size * 2));
        dc.DrawRectangle(GroundBrush, null, new Rect(center.X - size, horizonY, size * 2, size * 2));
        dc.DrawLine(HorizonPen, new Point(center.X - size, horizonY), new Point(center.X + size, horizonY));

        // Pitch ladder bars every 10 degrees
        for (int deg = -60; deg <= 60; deg += 10)
        {
            if (deg == 0) continue;
            double y = horizonY - deg * pxPerDeg;
            double halfBar = (deg % 20 == 0) ? radius * 0.28 : radius * 0.16;
            dc.DrawLine(PitchLadderPen, new Point(center.X - halfBar, y), new Point(center.X + halfBar, y));
        }

        dc.Pop(); // RotateTransform

        // Dynamic G-force vector ball (Sway = X, Heave = Y)
        double gx = Math.Clamp(SwayG / 3.0, -1.0, 1.0) * (radius * 0.65);
        double gy = Math.Clamp(-HeaveG / 3.0, -1.0, 1.0) * (radius * 0.65);
        dc.DrawEllipse(GDotBrush, null, new Point(center.X + gx, center.Y + gy), 5, 5);

        // Fixed center wings reticle
        dc.DrawLine(ReticlePen, new Point(center.X - 28, center.Y), new Point(center.X - 9, center.Y));
        dc.DrawLine(ReticlePen, new Point(center.X + 9, center.Y), new Point(center.X + 28, center.Y));
        dc.DrawLine(ReticlePen, new Point(center.X - 9, center.Y), new Point(center.X - 9, center.Y + 7));
        dc.DrawLine(ReticlePen, new Point(center.X + 9, center.Y), new Point(center.X + 9, center.Y + 7));
        dc.DrawEllipse(null, ReticlePen, center, 3.5, 3.5);

        dc.Pop(); // Clip

        // Outer instrument bezel + roll tick marks
        dc.DrawEllipse(null, RingPen, center, radius, radius);
        int[] bankTicks = [-60, -45, -30, -15, 0, 15, 30, 45, 60];
        foreach (int deg in bankTicks)
        {
            double rad = (deg - 90) * Math.PI / 180.0;
            double rOut = radius;
            double rIn = deg == 0 ? radius - 10 : radius - 6;
            dc.DrawLine(
                deg == 0 ? ReticlePen : PitchLadderPen,
                new Point(center.X + Math.Cos(rad) * rIn, center.Y + Math.Sin(rad) * rIn),
                new Point(center.X + Math.Cos(rad) * rOut, center.Y + Math.Sin(rad) * rOut));
        }
    }
}
