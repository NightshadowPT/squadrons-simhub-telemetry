using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// Real-time 60 FPS industrial CRT oscilloscope visualizing either Orientation (Pitch / Roll / YawRate)
/// or Linear G-Forces (Surge / Sway / Heave) with dark graticule grid, subtle CRT scanline texture,
/// dedicated vintage CRT glass vignette overlay (Assets/Textures/crt_bezel_overlay.png),
/// and glowing dual-pass phosphor cyan/amber/green wave traces.
/// </summary>
public sealed class TelemetryWaveformControl : FrameworkElement
{
    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.Register(nameof(Mode), typeof(string), typeof(TelemetryWaveformControl),
            new FrameworkPropertyMetadata("Forces", FrameworkPropertyMetadataOptions.AffectsRender));

    public string Mode
    {
        get => (string)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    private TelemetryFrame[] _frames = Array.Empty<TelemetryFrame>();

    private static readonly BitmapImage? CrtBezelImage = LoadTexture("pack://application:,,,/Assets/Textures/crt_bezel_overlay.png");
    private static readonly Brush CrtBgBrush;
    private static readonly Brush ScanlineOverlayBrush;
    private static readonly Pen OuterBezelPen = new(new SolidColorBrush(Color.FromRgb(39, 46, 58)), 1.5);    // #272E3A
    private static readonly Pen InnerShadowPen = new(new SolidColorBrush(Color.FromRgb(5, 7, 10)), 1.5);
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(145, 32, 46, 62)), 0.85);
    private static readonly Pen CenterPen = new(new SolidColorBrush(Color.FromArgb(200, 62, 82, 104)), 1.0);

    // Dual-pass glowing phosphor pens (outer bloom + crisp core)
    private static readonly Pen TraceAGlowPen = new(new SolidColorBrush(Color.FromArgb(72, 56, 189, 248)), 4.4);
    private static readonly Pen TraceAPen = new(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 1.75);    // Cyan
    private static readonly Pen TraceBGlowPen = new(new SolidColorBrush(Color.FromArgb(72, 255, 165, 0)), 4.4);
    private static readonly Pen TraceBPen = new(new SolidColorBrush(Color.FromRgb(255, 165, 0)), 1.75);     // Amber #FFA500
    private static readonly Pen TraceCGlowPen = new(new SolidColorBrush(Color.FromArgb(72, 34, 197, 94)), 4.4);
    private static readonly Pen TraceCPen = new(new SolidColorBrush(Color.FromRgb(34, 197, 94)), 1.75);     // Tactical Green

    private static readonly Brush LegendCyanBrush = new SolidColorBrush(Color.FromRgb(103, 214, 255));
    private static readonly Brush LegendScaleBrush = new SolidColorBrush(Color.FromRgb(142, 154, 168));
    private static readonly Typeface MonoTypeface = new(new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Share Tech Mono"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    static TelemetryWaveformControl()
    {
        CrtBgBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.55),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.72,
            RadiusY = 0.75,
            GradientStops =
            {
                new GradientStop(Color.FromRgb(14, 21, 28), 0.0),
                new GradientStop(Color.FromRgb(10, 14, 19), 0.68),
                new GradientStop(Color.FromRgb(7, 10, 14), 1.0)
            }
        };

        // Subtle repeating horizontal CRT scanlines (every 3px)
        var scanGroup = new DrawingGroup();
        scanGroup.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromArgb(26, 0, 0, 0)),
            null,
            new RectangleGeometry(new Rect(0, 0, 4, 1))));
        ScanlineOverlayBrush = new DrawingBrush(scanGroup)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 4, 3),
            ViewportUnits = BrushMappingMode.Absolute
        };

        CrtBgBrush.Freeze();
        ScanlineOverlayBrush.Freeze();
        OuterBezelPen.Freeze();
        InnerShadowPen.Freeze();
        GridPen.Freeze();
        CenterPen.Freeze();
        TraceAGlowPen.Freeze();
        TraceAPen.Freeze();
        TraceBGlowPen.Freeze();
        TraceBPen.Freeze();
        TraceCGlowPen.Freeze();
        TraceCPen.Freeze();
        LegendCyanBrush.Freeze();
        LegendScaleBrush.Freeze();
    }

    public TelemetryWaveformControl()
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

    public void UpdateSamples(TelemetryFrame[] frames)
    {
        _frames = frames;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 24 || h < 24)
            return;

        var outerRect = new Rect(0.5, 0.5, w - 1.0, h - 1.0);
        dc.DrawRoundedRectangle(CrtBgBrush, OuterBezelPen, outerRect, 4, 4);

        var innerRect = new Rect(2, 2, Math.Max(1, w - 4), Math.Max(1, h - 4));
        var clipRect = new RectangleGeometry(innerRect, 3, 3);
        dc.PushClip(clipRect);

        double topPad = 21.0;
        double plotH = Math.Max(16.0, h - topPad - 4.0);
        double midY = topPad + plotH * 0.5;

        // Oscilloscope vertical graticule columns (10 divisions)
        const int vDivs = 10;
        for (int i = 1; i < vDivs; i++)
        {
            double gx = Math.Round(w * i / vDivs) + 0.5;
            dc.DrawLine(GridPen, new Point(gx, topPad - 2), new Point(gx, h - 2));
        }

        // Oscilloscope horizontal graticule rows (25%, 50% center crosshair, 75%)
        dc.DrawLine(GridPen, new Point(2, Math.Round(topPad + plotH * 0.25) + 0.5), new Point(w - 2, Math.Round(topPad + plotH * 0.25) + 0.5));
        dc.DrawLine(CenterPen, new Point(2, Math.Round(midY) + 0.5), new Point(w - 2, Math.Round(midY) + 0.5));
        dc.DrawLine(GridPen, new Point(2, Math.Round(topPad + plotH * 0.75) + 0.5), new Point(w - 2, Math.Round(topPad + plotH * 0.75) + 0.5));

        bool isAngles = string.Equals(Mode, "Angles", StringComparison.OrdinalIgnoreCase);
        double scaleMax = isAngles ? 90.0 : 3.0; // +/- 90 deg or +/- 3 G

        if (_frames.Length >= 2)
        {
            // Subtle ±1.5px separation at zero so all 3 channels stay visibly distinct at idle
            DrawGlowingTrace(dc, w, midY, plotH * 0.43, scaleMax, -1.5, TraceAGlowPen, TraceAPen, f => isAngles ? f.PitchDegrees : f.SurgeG);
            DrawGlowingTrace(dc, w, midY, plotH * 0.43, scaleMax, 0.0, TraceBGlowPen, TraceBPen, f => isAngles ? f.RollDegrees : f.SwayG);
            DrawGlowingTrace(dc, w, midY, plotH * 0.43, scaleMax, +1.5, TraceCGlowPen, TraceCPen, f => isAngles ? f.YawRateDegPerSec * 0.5f : f.HeaveG);
        }

        // Subtle CRT scanline texture overlay across the phosphor screen
        dc.DrawRectangle(ScanlineOverlayBrush, null, innerRect);

        // Dedicated vintage CRT glass bezel vignette & edge shading overlay
        if (CrtBezelImage != null)
            dc.DrawImage(CrtBezelImage, innerRect);

        // Crisp CRT top-left channel legend + right-aligned scale range
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string legend = isAngles
            ? "[PITCH (cyan)  ·  ROLL (gold)  ·  YAW RATE (green)]"
            : "[SURGE G (cyan)  ·  SWAY G (gold)  ·  HEAVE G (green)]";
        string scaleTag = isAngles ? "[±90°]" : "[±3.0 G]";

        var ftLegend = new FormattedText(legend, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LegendCyanBrush, dpi);
        var ftScale = new FormattedText(scaleTag, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LegendScaleBrush, dpi);
        dc.DrawText(ftLegend, new Point(8, 3));
        dc.DrawText(ftScale, new Point(Math.Max(8, w - ftScale.Width - 8), 3));

        dc.Pop();

        // Recessed inner CRT glass rim shadow
        dc.DrawRoundedRectangle(null, InnerShadowPen, new Rect(1.5, 1.5, w - 3.0, h - 3.0), 3, 3);
    }

    private void DrawGlowingTrace(
        DrawingContext dc,
        double w,
        double midY,
        double halfH,
        double maxVal,
        double restingOffsetPx,
        Pen glowPen,
        Pen corePen,
        Func<TelemetryFrame, float> selector)
    {
        int count = _frames.Length;
        double stepX = w / Math.Max(1, count - 1);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < count; i++)
            {
                double x = i * stepX;
                double norm = Math.Clamp(selector(_frames[i]) / maxVal, -1.0, 1.0);
                double y = midY - norm * halfH + restingOffsetPx;
                if (i == 0)
                    ctx.BeginFigure(new Point(x, y), false, false);
                else
                    ctx.LineTo(new Point(x, y), true, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, glowPen, geo);
        dc.DrawGeometry(null, corePen, geo);
    }
}
