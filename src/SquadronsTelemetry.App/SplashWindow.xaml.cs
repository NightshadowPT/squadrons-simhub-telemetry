using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SquadronsTelemetry.App;

public partial class SplashWindow : Window
{
    private const double MaxBarWidth = 609.0;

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

        var asm = typeof(SplashWindow).Assembly;
        var infoAttr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm);
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            string raw = infoAttr.InformationalVersion.Split('+')[0].Trim();
            SplashVersionText.Text = raw.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? raw : $"v{raw}";
        }
        else
        {
            var v = asm.GetName().Version;
            SplashVersionText.Text = v != null ? $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "v2.16.0-alpha.1";
        }

        Loaded += (_, _) => StartLoadingAnimations();
    }

    private void StartLoadingAnimations()
    {
        // Continuous glowing shimmer sweep across the filled bar
        var shimmerAnim = new DoubleAnimation(-140, MaxBarWidth + 40, TimeSpan.FromMilliseconds(950))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        ShimmerTranslate.BeginAnimation(TranslateTransform.XProperty, shimmerAnim);

        // Begin smooth fill right away so the bar is visibly moving from frame 1
        AnimateProgressTo(0.32, 420);
    }

    public void AnimateProgressTo(double progress01, int durationMs = 450)
    {
        double targetWidth = Math.Clamp(progress01, 0.0, 1.0) * MaxBarWidth;
        var widthAnim = new DoubleAnimation
        {
            To = targetWidth,
            Duration = TimeSpan.FromMilliseconds(Math.Max(80, durationMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        LoadingBarFill.BeginAnimation(WidthProperty, widthAnim);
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
