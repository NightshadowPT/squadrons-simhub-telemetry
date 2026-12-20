using System.Windows;
using System.Windows.Media.Animation;

namespace SquadronsTelemetry.App;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();

        // Keep splash safely within smaller laptop screens while preserving exact 9:16 aspect ratio
        double maxH = SystemParameters.WorkArea.Height * 0.86;
        if (Height > maxH && maxH > 320)
        {
            Height = Math.Round(maxH);
            Width = Math.Round(Height * (756.0 / 1344.0));
        }
    }

    public Task FadeOutAndCloseAsync(int durationMs = 320)
    {
        var tcs = new TaskCompletionSource();
        var anim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            try { Close(); } catch { }
            tcs.TrySetResult();
        };
        BeginAnimation(OpacityProperty, anim);
        return tcs.Task;
    }
}
