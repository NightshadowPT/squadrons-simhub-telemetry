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

    private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(10, 15, 22));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(65, 96, 130, 170)), 1.0);
    private static readonly Pen CenterPen = new(new SolidColorBrush(Color.FromArgb(130, 120, 160, 200)), 1.0);
    private static readonly Pen TraceAPen = new(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 1.7);  // Cyan
    private static readonly Pen TraceBPen = new(new SolidColorBrush(Color.FromRgb(245, 158, 11)), 1.7);  // Amber
    private static readonly Pen TraceCPen = new(new SolidColorBrush(Color.FromRgb(34, 197, 94)), 1.7);   // Emerald
    private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(150, 170, 195));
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

        double midY = h * 0.5;
        dc.DrawLine(CenterPen, new Point(0, midY), new Point(w, midY));
        dc.DrawLine(GridPen, new Point(0, h * 0.25), new Point(w, h * 0.25));
        dc.DrawLine(GridPen, new Point(0, h * 0.75), new Point(w, h * 0.75));

        bool isAngles = string.Equals(Mode, "Angles", StringComparison.OrdinalIgnoreCase);
        double scaleMax = isAngles ? 90.0 : 3.0; // +/- 90 deg or +/- 3 G

        if (_frames.Length >= 2)
        {
            DrawTrace(dc, w, h, scaleMax, TraceAPen, f => isAngles ? f.PitchDegrees : f.SurgeG);
            DrawTrace(dc, w, h, scaleMax, TraceBPen, f => isAngles ? f.RollDegrees : f.SwayG);
            DrawTrace(dc, w, h, scaleMax, TraceCPen, f => isAngles ? f.YawRateDegPerSec * 0.5f : f.HeaveG);
        }

        // Legend overlay
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string legend = isAngles
            ? "PITCH (cyan)  ROLL (amber)  YAW RATE (green)   [±90°]"
            : "SURGE G (cyan)  SWAY G (amber)  HEAVE G (green)   [±3.0 G]";

        var ft = new FormattedText(legend, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 10, LabelBrush, dpi);
        dc.DrawText(ft, new Point(8, 4));
    }

    private void DrawTrace(DrawingContext dc, double w, double h, double maxVal, Pen pen, Func<TelemetryFrame, float> selector)
    {
        int count = _frames.Length;
        double stepX = w / Math.Max(1, count - 1);
        double midY = h * 0.5;
        double halfH = h * 0.42;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < count; i++)
            {
                double x = i * stepX;
                double norm = Math.Clamp(selector(_frames[i]) / maxVal, -1.0, 1.0);
                double y = midY - norm * halfH;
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
