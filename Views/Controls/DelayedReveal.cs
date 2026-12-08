using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gauge.Views.Controls;

/// <summary>
/// Shows a transient status element (the card header's refresh ring) only once the state it
/// reports has lasted a moment, and fades it in and out. Most reads finish in well under the
/// delay, so they never flash a ring; a slow one still gets it. The bound state keeps its own
/// meaning — the 30-second ceiling and every start/stop rule stay in the view model — this
/// only decides how the change reaches the screen. A <see cref="ProgressRing"/> is kept
/// inactive while hidden so it does not animate off screen. The element should start
/// Collapsed with Opacity 0.
/// </summary>
public static class DelayedReveal
{
    private static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(120);

    private static readonly ConditionalWeakTable<UIElement, State> States = new();

    public static readonly DependencyProperty IsShownProperty = DependencyProperty.RegisterAttached(
        "IsShown", typeof(bool), typeof(DelayedReveal), new PropertyMetadata(false, OnIsShownChanged));

    public static bool GetIsShown(DependencyObject element) => (bool)element.GetValue(IsShownProperty);

    public static void SetIsShown(DependencyObject element, bool value) => element.SetValue(IsShownProperty, value);

    private static void OnIsShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UIElement element)
        {
            States.GetValue(element, key => new State(key)).Apply(e.NewValue is true);
        }
    }

    private sealed class State
    {
        private readonly UIElement _element;
        // One timer serves both waits — the show delay and the end of the fade-out — since
        // only one of them can be pending; a new request always replaces the old one.
        private readonly DispatcherTimer _timer = new();
        private bool _shown;

        public State(UIElement element)
        {
            _element = element;
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                if (_shown) Reveal();
                else Collapse();
            };
        }

        public void Apply(bool shown)
        {
            _shown = shown;
            _timer.Stop();
            if (shown)
            {
                // Still on screen (fading out, or already up): turn straight back, no second delay.
                if (_element.Visibility == Visibility.Visible) Reveal();
                else Start(ShowDelay);
            }
            else if (_element.Visibility == Visibility.Visible)
            {
                Fade(0, FadeOut);
                if (_element.OpacityTransition is null) Collapse();
                else Start(FadeOut);
            }
        }

        private void Reveal()
        {
            if (_element is ProgressRing ring) ring.IsActive = true;
            _element.Visibility = Visibility.Visible;
            Fade(1, FadeIn);
        }

        private void Collapse()
        {
            _element.Visibility = Visibility.Collapsed;
            if (_element is ProgressRing ring) ring.IsActive = false;
        }

        // An implicit transition retargets from whatever opacity is on screen, so a reversal
        // mid-fade continues from there instead of jumping.
        private void Fade(double to, TimeSpan duration)
        {
            _element.OpacityTransition = MotionPreference.AnimationsEnabled
                ? new ScalarTransition { Duration = duration }
                : null;
            _element.Opacity = to;
        }

        private void Start(TimeSpan interval)
        {
            _timer.Interval = interval;
            _timer.Start();
        }
    }
}
