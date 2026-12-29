using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App.Controls;

/// <summary>
/// Real-time 60 FPS multi-channel oscilloscope waveform visualizing either
/// Orientation (Pitch / Roll / YawRate) or Linear G-Forces (Surge / Sway / Heave).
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

    private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(14, 18, 25)); // #0E1219 BgInset
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(38, 48, 65)), 1.0); // #263041 BorderSubtle
    private static readonly Pen CenterPen = new(new SolidColorBrush(Color.FromRgb(86, 105, 130)), 1.0); // #566982
    private static readonly Pen TraceAPen = new(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 1.8);   // Cyan
    private static readonly Pen TraceBPen = new(new SolidColorBrush(Color.FromRgb(250, 204, 21)), 1.8);   // Signal Gold
    private static readonly Pen TraceCPen = new(new SolidColorBrush(Color.FromRgb(74, 222, 128)), 1.8);   // Emerald
    private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(154, 168, 188)); // #9AA8BC TextSecondary
    private static readonly Typeface MonoTypeface = new("Consolas");

    static TelemetryWaveformControl()
    {
        BgBrush.Freeze();
        GridPen.Freeze();
        CenterPen.Freeze();
        TraceAPen.Freeze();
        TraceBPen.Freeze();
        TraceCPen.Freeze();
        LabelBrush.Freeze();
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
        if (w < 20 || h < 20)
            return;

        dc.DrawRoundedRectangle(BgBrush, GridPen, new Rect(0, 0, w, h), 6, 6);

        double topPad = 20.0;
        double plotH = Math.Max(16.0, h - topPad - 4.0);
        double midY = topPad + plotH * 0.5;
        dc.DrawLine(CenterPen, new Point(0, midY), new Point(w, midY));
        dc.DrawLine(GridPen, new Point(0, topPad + plotH * 0.25), new Point(w, topPad + plotH * 0.25));
        dc.DrawLine(GridPen, new Point(0, topPad + plotH * 0.75), new Point(w, topPad + plotH * 0.75));

        bool isAngles = string.Equals(Mode, "Angles", StringComparison.OrdinalIgnoreCase);
        double scaleMax = isAngles ? 90.0 : 3.0; // +/- 90 deg or +/- 3 G

        if (_frames.Length >= 2)
        {
            // Subtle ±1.5px visual separation at zero so all 3 channels stay visibly alive instead of hiding under Trace C
            DrawTrace(dc, w, midY, plotH * 0.44, scaleMax, -1.5, TraceAPen, f => isAngles ? f.PitchDegrees : f.SurgeG);
            DrawTrace(dc, w, midY, plotH * 0.44, scaleMax, 0.0, TraceBPen, f => isAngles ? f.RollDegrees : f.SwayG);
            DrawTrace(dc, w, midY, plotH * 0.44, scaleMax, +1.5, TraceCPen, f => isAngles ? f.YawRateDegPerSec * 0.5f : f.HeaveG);
        }

        // Crisp 12px legend overlay
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string legend = isAngles
            ? "PITCH (cyan)  ·  ROLL (gold)  ·  YAW RATE (green)   [±90°]"
            : "SURGE G (cyan)  ·  SWAY G (gold)  ·  HEAVE G (green)   [±3.0 G]";

        var ft = new FormattedText(legend, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 12, LabelBrush, dpi);
        dc.DrawText(ft, new Point(8, 3));
    }

    private void DrawTrace(
        DrawingContext dc,
        double w,
        double midY,
        double halfH,
        double maxVal,
        double restingOffsetPx,
        Pen pen,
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
        dc.DrawGeometry(null, pen, geo);
    }
}
