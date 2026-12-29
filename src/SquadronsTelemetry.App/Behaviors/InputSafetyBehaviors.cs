using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SquadronsTelemetry.App.Behaviors;

/// <summary>
/// Attached safety behaviors for Motion Forge WPF controls:
/// 1. Prevents mouse-wheel scrolling over closed ComboBoxes or Sliders from silently altering
///    output gates, hardware layouts, or live motion/FFB gains — forwarding wheel scroll cleanly
///    to the parent ScrollViewer instead.
/// 2. Provides safe numeric-pill double-click reset (<see cref="ResetTargetSliderProperty"/> +
///    <see cref="DefaultValueProperty"/>) so users can reset any slider cleanly without ever
///    clicking on the live slider track.
/// </summary>
public static class InputSafetyBehaviors
{
    public static readonly DependencyProperty PreventWheelHijackProperty =
        DependencyProperty.RegisterAttached(
            "PreventWheelHijack",
            typeof(bool),
            typeof(InputSafetyBehaviors),
            new PropertyMetadata(false, OnPreventWheelHijackChanged));

    public static bool GetPreventWheelHijack(DependencyObject obj) =>
        (bool)obj.GetValue(PreventWheelHijackProperty);

    public static void SetPreventWheelHijack(DependencyObject obj, bool value) =>
        obj.SetValue(PreventWheelHijackProperty, value);

    public static readonly DependencyProperty ResetTargetSliderProperty =
        DependencyProperty.RegisterAttached(
            "ResetTargetSlider",
            typeof(Slider),
            typeof(InputSafetyBehaviors),
            new PropertyMetadata(null, OnResetTargetSliderChanged));

    public static Slider? GetResetTargetSlider(DependencyObject obj) =>
        obj.GetValue(ResetTargetSliderProperty) as Slider;

    public static void SetResetTargetSlider(DependencyObject obj, Slider? value) =>
        obj.SetValue(ResetTargetSliderProperty, value);

    public static readonly DependencyProperty DefaultValueProperty =
        DependencyProperty.RegisterAttached(
            "DefaultValue",
            typeof(double),
            typeof(InputSafetyBehaviors),
            new PropertyMetadata(double.NaN));

    public static double GetDefaultValue(DependencyObject obj) =>
        (double)obj.GetValue(DefaultValueProperty);

    public static void SetDefaultValue(DependencyObject obj, double value) =>
        obj.SetValue(DefaultValueProperty, value);

    private static void OnPreventWheelHijackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        element.PreviewMouseWheel -= OnElementPreviewMouseWheel;
        if (e.NewValue is true)
        {
            element.PreviewMouseWheel += OnElementPreviewMouseWheel;
        }
    }

    private static void OnResetTargetSliderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        element.MouseLeftButtonDown -= OnPillMouseLeftButtonDown;
        if (e.NewValue is Slider)
        {
            element.MouseLeftButtonDown += OnPillMouseLeftButtonDown;
        }
    }

    private static void OnPillMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not DependencyObject dep)
            return;

        var slider = GetResetTargetSlider(dep);
        if (slider == null || !slider.IsEnabled)
            return;

        double targetVal = GetDefaultValue(dep);
        if (double.IsNaN(targetVal))
            targetVal = GetDefaultValue(slider);
        if (!double.IsFinite(targetVal))
            return;

        slider.Value = System.Math.Clamp(targetVal, slider.Minimum, slider.Maximum);
        e.Handled = true;
    }

    private static void OnElementPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
            return;

        // Allow wheel scrolling inside an OPEN ComboBox dropdown list
        if (sender is ComboBox combo && combo.IsDropDownOpen)
            return;

        // Block wheel from changing a closed ComboBox or any Slider; forward scroll cleanly to parent ScrollViewer
        if (sender is ComboBox || sender is Slider)
        {
            e.Handled = true;

            var parent = sender is DependencyObject dep
                ? VisualTreeHelper.GetParent(dep) as UIElement
                : null;

            if (parent != null)
            {
                var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                {
                    RoutedEvent = UIElement.MouseWheelEvent,
                    Source = sender
                };
                parent.RaiseEvent(forwarded);
            }
        }
    }
}
