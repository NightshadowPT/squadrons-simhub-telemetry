using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// High-FPS industrial cockpit Artificial Horizon &amp; G-Ball framed inside the dedicated transparent
/// machined circular bezel (Assets/Textures/attitude_bezel_transparent.png) with external vertical
/// pitch scales, recessed HDG readout, aviation gradient sphere, glowing cyan horizon, molten orange
/// aircraft reticle, and dynamic Sway/Heave G-dot.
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

    private static readonly BitmapImage? AttitudeBezelImage = LoadTexture("pack://application:,,,/Assets/Textures/attitude_bezel_transparent.png");
    private static readonly Brush FrameBgBrush = new SolidColorBrush(Color.FromRgb(10, 12, 15));         // #0A0C0F
    private static readonly Pen FrameBorderPen = new(new SolidColorBrush(Color.FromRgb(39, 46, 58)), 1.2); // #272E3A
    private static readonly Brush HousingPlateBrush;
    private static readonly Pen HousingBevelPen = new(new SolidColorBrush(Color.FromRgb(62, 73, 91)), 1.5); // #3E495B
    private static readonly Brush RivetFillBrush = new SolidColorBrush(Color.FromRgb(52, 62, 78));
    private static readonly Pen RivetBorderPen = new(new SolidColorBrush(Color.FromRgb(14, 17, 20)), 1.0);
    private static readonly Brush SkyBrush;
    private static readonly Brush GroundBrush;
    private static readonly Brush GlassVignetteBrush;
    private static readonly Pen HorizonGlowPen = new(new SolidColorBrush(Color.FromArgb(95, 56, 189, 248)), 4.5);
    private static readonly Pen HorizonPen = new(new SolidColorBrush(Color.FromRgb(103, 214, 255)), 2.0);
    private static readonly Pen PitchLadderPen = new(new SolidColorBrush(Color.FromArgb(205, 224, 232, 240)), 1.15);
    private static readonly Pen ScaleTickPen = new(new SolidColorBrush(Color.FromRgb(110, 124, 142)), 1.1);
    private static readonly Pen OrangeZeroTickPen = new(new SolidColorBrush(Color.FromRgb(255, 85, 0)), 2.0);
    private static readonly Pen BezelOuterPen = new(new SolidColorBrush(Color.FromRgb(62, 73, 91)), 3.2);
    private static readonly Pen BezelInnerPen = new(new SolidColorBrush(Color.FromRgb(22, 26, 32)), 2.0);
    private static readonly Pen ReticleGlowPen = new(new SolidColorBrush(Color.FromArgb(110, 255, 85, 0)), 5.0);
    private static readonly Pen ReticlePen = new(new SolidColorBrush(Color.FromRgb(255, 115, 20)), 2.2);
    private static readonly Brush GDotGlowBrush = new SolidColorBrush(Color.FromArgb(110, 255, 165, 0));
    private static readonly Brush GDotBrush = new SolidColorBrush(Color.FromRgb(255, 180, 40));
    private static readonly Brush PillBgBrush = new SolidColorBrush(Color.FromRgb(14, 17, 20));
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(244, 246, 248));
    private static readonly Brush MutedScaleBrush = new SolidColorBrush(Color.FromRgb(142, 154, 168));
    private static readonly Typeface MonoTypeface = new(new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Share Tech Mono"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    static ArtificialHorizonControl()
    {
        HousingPlateBrush = new LinearGradientBrush(
            Color.FromRgb(38, 45, 56),
            Color.FromRgb(20, 24, 31),
            new Point(0, 0), new Point(1, 1));
        SkyBrush = new LinearGradientBrush(
            Color.FromRgb(24, 52, 82),
            Color.FromRgb(74, 134, 176),
            new Point(0.5, 0), new Point(0.5, 1));
        GroundBrush = new LinearGradientBrush(
            Color.FromRgb(138, 78, 22),
            Color.FromRgb(42, 22, 10),
            new Point(0.5, 0), new Point(0.5, 1));
        GlassVignetteBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.45),
            GradientOrigin = new Point(0.45, 0.35),
            RadiusX = 0.52,
            RadiusY = 0.52,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(24, 255, 255, 255), 0.0),
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.65),
                new GradientStop(Color.FromArgb(165, 6, 8, 12), 1.0)
            }
        };

        FrameBgBrush.Freeze();
        FrameBorderPen.Freeze();
        HousingPlateBrush.Freeze();
        HousingBevelPen.Freeze();
        RivetFillBrush.Freeze();
        RivetBorderPen.Freeze();
        SkyBrush.Freeze();
        GroundBrush.Freeze();
        GlassVignetteBrush.Freeze();
        HorizonGlowPen.Freeze();
        HorizonPen.Freeze();
        PitchLadderPen.Freeze();
        ScaleTickPen.Freeze();
        OrangeZeroTickPen.Freeze();
        BezelOuterPen.Freeze();
        BezelInnerPen.Freeze();
        ReticleGlowPen.Freeze();
        ReticlePen.Freeze();
        GDotGlowBrush.Freeze();
        GDotBrush.Freeze();
        PillBgBrush.Freeze();
        TextBrush.Freeze();
        MutedScaleBrush.Freeze();
    }

    public ArtificialHorizonControl()
    {
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    private static BitmapImage? LoadTexture(string packUri)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(packUri, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 64)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Recessed instrument cavity background
        dc.DrawRoundedRectangle(FrameBgBrush, FrameBorderPen, new Rect(0.5, 0.5, w - 1, h - 1), 4, 4);

        const double headerReserve = 24.0;
        double availH = Math.Max(48.0, h - headerReserve - 6.0);
        double outerDiameter = Math.Min(w - 92.0, availH);
        if (outerDiameter < 48.0)
            outerDiameter = Math.Min(w - 14.0, availH);
        double outerRadius = outerDiameter * 0.5;
        var center = new Point(w * 0.5, headerReserve + outerRadius + 2.0);

        // attitude_bezel_transparent.png (512x512): inner cutout = 186/256 (0.7266), outer ring = 236/256 (0.9219)
        const double pngInnerRatio = 186.0 / 256.0;
        const double pngOuterRatio = 236.0 / 256.0;

        bool hasBezelPng = AttitudeBezelImage != null;
        double bezelHalf = hasBezelPng ? (outerRadius / pngOuterRatio) : (outerRadius + 8.0);
        // Slightly exceed inner cutout (+1.5%) so the machined bezel lip cleanly overlaps the sphere rim with zero seam
        double radius = hasBezelPng ? (bezelHalf * (pngInnerRatio + 0.015)) : (outerRadius - 6.0);
        double size = radius * 2.0;

        if (!hasBezelPng)
        {
            // Fallback vector bolted housing when texture resource is unavailable
            var plateRect = new Rect(center.X - outerRadius, center.Y - outerRadius, outerDiameter, outerDiameter);
            dc.DrawRoundedRectangle(HousingPlateBrush, HousingBevelPen, plateRect, 10, 10);

            double boltInset = 6.5;
            Point[] bolts =
            [
                new(plateRect.Left + boltInset, plateRect.Top + boltInset),
                new(plateRect.Right - boltInset, plateRect.Top + boltInset),
                new(plateRect.Left + boltInset, plateRect.Bottom - boltInset),
                new(plateRect.Right - boltInset, plateRect.Bottom - boltInset)
            ];
            foreach (Point b in bolts)
            {
                dc.DrawEllipse(RivetFillBrush, RivetBorderPen, b, 3.3, 3.3);
                dc.DrawLine(RivetBorderPen, new Point(b.X - 1.6, b.Y - 1.2), new Point(b.X + 1.6, b.Y + 1.2));
            }
        }

        // External Left & Right Vertical Pitch Scale Rails (30, 20, 10, 0, -10, -20)
        if (w >= outerDiameter + 84.0)
        {
            double leftRailX = center.X - outerRadius - 10.0;
            double rightRailX = center.X + outerRadius + 10.0;
            double scaleSpan = outerRadius * 0.80;
            dc.DrawLine(ScaleTickPen, new Point(leftRailX, center.Y - scaleSpan), new Point(leftRailX, center.Y + scaleSpan));
            dc.DrawLine(ScaleTickPen, new Point(rightRailX, center.Y - scaleSpan), new Point(rightRailX, center.Y + scaleSpan));

            int[] scaleVals = [30, 20, 10, 0, -10, -20];
            foreach (int sv in scaleVals)
            {
                double frac = (sv - 5.0) / 25.0; // spreads 30..-20 evenly across the rail
                double ty = center.Y - frac * (scaleSpan * 0.92);
                Pen tickPen = sv == 0 ? OrangeZeroTickPen : ScaleTickPen;
                double tickLen = sv == 0 ? 7.0 : 4.5;

                dc.DrawLine(tickPen, new Point(leftRailX - tickLen, ty), new Point(leftRailX, ty));
                dc.DrawLine(tickPen, new Point(rightRailX, ty), new Point(rightRailX + tickLen, ty));

                var lft = new FormattedText(sv.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, MonoTypeface, 9.5, sv == 0 ? TextBrush : MutedScaleBrush, dpi);
                dc.DrawText(lft, new Point(leftRailX - tickLen - lft.Width - 3.0, ty - lft.Height * 0.5));
                dc.DrawText(lft, new Point(rightRailX + tickLen + 3.0, ty - lft.Height * 0.5));
            }
        }

        // Heading digital readout pill centered cleanly above the circular bezel
        string hdgText = $"HDG {YawDegrees:000.0}°";
        var ft = new FormattedText(hdgText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, TextBrush, dpi);
        double pillW = ft.Width + 16;
        var pillRect = new Rect(center.X - pillW * 0.5, 3, pillW, 18);
        dc.DrawRoundedRectangle(PillBgBrush, HousingBevelPen, pillRect, 3, 3);
        dc.DrawText(ft, new Point(pillRect.X + 8, pillRect.Y + 2));

        // Clip inside circular gyro sphere
        var clipGeo = new EllipseGeometry(center, radius, radius);
        dc.PushClip(clipGeo);

        // Rotate and shift horizon by Roll & Pitch (+Pitch = nose down -> horizon moves UP)
        dc.PushTransform(new RotateTransform(-RollDegrees, center.X, center.Y));

        double pxPerDeg = radius / 42.0;
        double pitchOffset = Math.Clamp(PitchDegrees, -85, 85) * pxPerDeg;
        double horizonY = center.Y - pitchOffset;

        dc.DrawRectangle(SkyBrush, null, new Rect(center.X - size, horizonY - size * 2, size * 2, size * 2));
        dc.DrawRectangle(GroundBrush, null, new Rect(center.X - size, horizonY, size * 2, size * 2));
        dc.DrawLine(HorizonGlowPen, new Point(center.X - size, horizonY), new Point(center.X + size, horizonY));
        dc.DrawLine(HorizonPen, new Point(center.X - size, horizonY), new Point(center.X + size, horizonY));

        // Fine vertical pitch center line & ladder bars every 10 degrees
        dc.DrawLine(PitchLadderPen, new Point(center.X, horizonY - size), new Point(center.X, horizonY + size));
        for (int deg = -60; deg <= 60; deg += 10)
        {
            if (deg == 0) continue;
            double y = horizonY - deg * pxPerDeg;
            double halfBar = (deg % 20 == 0) ? radius * 0.30 : radius * 0.16;
            dc.DrawLine(PitchLadderPen, new Point(center.X - halfBar, y), new Point(center.X + halfBar, y));
        }

        dc.Pop(); // RotateTransform

        // Subtle curved glass shading vignette
        dc.DrawEllipse(GlassVignetteBrush, null, center, radius, radius);

        // Dynamic glowing G-force vector ball (Sway = X, Heave = Y)
        double gx = Math.Clamp(SwayG / 3.0, -1.0, 1.0) * (radius * 0.62);
        double gy = Math.Clamp(-HeaveG / 3.0, -1.0, 1.0) * (radius * 0.62);
        var gPt = new Point(center.X + gx, center.Y + gy);
        dc.DrawEllipse(GDotGlowBrush, null, gPt, 7.0, 7.0);
        dc.DrawEllipse(GDotBrush, null, gPt, 3.8, 3.8);

        // Fixed glowing orange aircraft wings reticle
        double wingOut = Math.Min(22.0, radius * 0.44);
        double wingIn = Math.Min(7.5, radius * 0.16);
        dc.DrawLine(ReticleGlowPen, new Point(center.X - wingOut, center.Y), new Point(center.X - wingIn, center.Y));
        dc.DrawLine(ReticleGlowPen, new Point(center.X + wingIn, center.Y), new Point(center.X + wingOut, center.Y));
        dc.DrawLine(ReticlePen, new Point(center.X - wingOut, center.Y), new Point(center.X - wingIn, center.Y));
        dc.DrawLine(ReticlePen, new Point(center.X + wingIn, center.Y), new Point(center.X + wingOut, center.Y));
        dc.DrawLine(ReticlePen, new Point(center.X - wingIn, center.Y), new Point(center.X - wingIn, center.Y + 5.5));
        dc.DrawLine(ReticlePen, new Point(center.X + wingIn, center.Y), new Point(center.X + wingIn, center.Y + 5.5));
        dc.DrawEllipse(null, ReticlePen, center, 3.0, 3.0);

        // Top roll-bank ticks just inside the glass rim (bezel PNG provides the 0° orange index tick)
        int[] bankTicks = hasBezelPng ? [-60, -45, -30, -15, 15, 30, 45, 60] : [-60, -45, -30, -15, 0, 15, 30, 45, 60];
        double tickOuterR = hasBezelPng ? (bezelHalf * pngInnerRatio) : radius;
        foreach (int deg in bankTicks)
        {
            double rad = (deg - 90) * Math.PI / 180.0;
            double rIn = deg == 0 ? tickOuterR - 8.5 : tickOuterR - 5.0;
            dc.DrawLine(
                deg == 0 ? OrangeZeroTickPen : PitchLadderPen,
                new Point(center.X + Math.Cos(rad) * rIn, center.Y + Math.Sin(rad) * rIn),
                new Point(center.X + Math.Cos(rad) * tickOuterR, center.Y + Math.Sin(rad) * tickOuterR));
        }

        dc.Pop(); // Clip

        if (hasBezelPng)
        {
            // Dedicated transparent machined gunmetal circular bezel overlay (4 hex corner bolts + cardinal orange ticks)
            dc.DrawImage(AttitudeBezelImage!, new Rect(center.X - bezelHalf, center.Y - bezelHalf, bezelHalf * 2.0, bezelHalf * 2.0));
        }
        else
        {
            dc.DrawEllipse(null, BezelOuterPen, center, radius + 1.0, radius + 1.0);
            dc.DrawEllipse(null, BezelInnerPen, center, radius - 0.5, radius - 0.5);
        }
    }
}
