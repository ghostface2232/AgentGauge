using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace Gauge.Views.Controls;

/// <summary>
/// Hover and press feedback for the borderless icon buttons, set from their style. The
/// hover/press fill fades instead of snapping (quicker toward a stronger fill than back,
/// like Fluent's own buttons), and a press shrinks the button slightly and springs it back
/// on release. Both follow the template's CommonStates, so pointer, touch and keyboard
/// presses all get the same feedback. The template must set the fill with Setters on an
/// element named RootGrid: a BrushTransition does not run for storyboard-animated values.
/// </summary>
public static class PressFeedback
{
    private static readonly TimeSpan FillIn = TimeSpan.FromMilliseconds(83);
    private static readonly TimeSpan FillOut = TimeSpan.FromMilliseconds(150);
    private const float PressedScale = 0.95f;

    private static readonly ConditionalWeakTable<ButtonBase, object> Hooked = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(PressFeedback), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button || e.NewValue is not true) return;
        // Loaded repeats whenever the button re-enters the tree; Hook ignores it once it has
        // found the states.
        button.Loaded += (_, _) => Hook(button);
        if (button.IsLoaded) Hook(button);
    }

    private static void Hook(ButtonBase button)
    {
        // A style can turn this on before a local False is applied, and that change does
        // not unhook; checking here makes the final value win.
        if (!GetIsEnabled(button) || Hooked.TryGetValue(button, out _)) return;
        // A button inside a collapsed view (settings, before it is first shown) is loaded but
        // never measured, so its template would otherwise not exist yet.
        button.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(button) == 0
            || VisualTreeHelper.GetChild(button, 0) is not Panel root
            || VisualStateManager.GetVisualStateGroups(root)
                .FirstOrDefault(group => group.Name == "CommonStates") is not { } states)
        {
            return;
        }
        Hooked.Add(button, states);

        var fillIn = new BrushTransition { Duration = FillIn };
        var fillOut = new BrushTransition { Duration = FillOut };
        // Raised before the new state's setters apply, so the transition chosen here is the
        // one that carries this change.
        states.CurrentStateChanging += (_, args) =>
        {
            var from = Strength(args.OldState?.Name);
            var to = Strength(args.NewState?.Name);
            root.BackgroundTransition = MotionPreference.AnimationsEnabled ? (to > from ? fillIn : fillOut) : null;
            if ((from == PressedStrength) != (to == PressedStrength))
            {
                AnimateScale(button, to == PressedStrength);
            }
        };
    }

    private const int PressedStrength = 2;

    private static int Strength(string? state) => state switch
    {
        "Pressed" or "CheckedPressed" => PressedStrength,
        "PointerOver" or "CheckedPointerOver" => 1,
        _ => 0,
    };

    private static void AnimateScale(UIElement element, bool pressed)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        // The shrink is movement, so with animations off there is none at all rather than a
        // button that jumps to a smaller size while held.
        if (!MotionPreference.AnimationsEnabled)
        {
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Scale = Vector3.One;
            return;
        }

        visual.CenterPoint = new Vector3(element.ActualSize / 2, 0);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = pressed ? new Vector3(PressedScale, PressedScale, 1) : Vector3.One;
        // Critically damped going down so the press lands at once; a light overshoot coming
        // back so the release reads as a spring. No InitialValue: a new spring starts from
        // wherever the previous one has the button, so rapid presses retarget smoothly.
        spring.DampingRatio = pressed ? 1f : 0.6f;
        spring.Period = TimeSpan.FromMilliseconds(pressed ? 30 : 45);
        visual.StartAnimation(nameof(Visual.Scale), spring);
    }
}
