using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace Gauge.Views.Controls;

/// <summary>
/// Eases a meter's drawn value from its previous reading to a new one. The meters rebuild
/// their own geometry from a plain number, so this runs on <see cref="CompositionTarget.Rendering"/>
/// rather than a Storyboard, which would need an animatable property known to XAML metadata.
/// </summary>
internal sealed class ValueTween(Action render)
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(250);
    private readonly Stopwatch _clock = new();
    private double _from;
    private double _to;
    private bool _running;
    private bool _hasValue;
    private object? _owner;

    /// <summary>The value to draw this frame.</summary>
    public double Current { get; private set; }

    /// <summary>Whether a tween is in flight.</summary>
    public bool IsRunning => _running;

    /// <summary>The eased share (0-1) of the running tween covered so far.</summary>
    public double Progress { get; private set; }

    /// <summary>
    /// Moves toward <paramref name="target"/>. Only a change to the same row's value eases:
    /// the first value a control receives, and the first after it is rebound to another row
    /// (an ItemsRepeater recycles gauges), appear at once.
    /// </summary>
    public void Retarget(double target, object? owner)
    {
        var sameRow = _hasValue && ReferenceEquals(owner, _owner);
        _hasValue = true;
        _owner = owner;
        if (!sameRow || !MotionPreference.AnimationsEnabled
            || !double.IsFinite(target) || !double.IsFinite(Current))
        {
            Stop();
            _to = target;
            Current = target;
            return;
        }

        _from = Current;
        _to = target;
        Progress = 0;
        _clock.Restart();
        if (!_running)
        {
            CompositionTarget.Rendering += OnRendering;
            _running = true;
        }
    }

    /// <summary>
    /// Forgets the row after the control's DataContext changes, so its next value appears
    /// at once. A recycled element whose new row has the same value raises no value callback,
    /// and binding may update the value before or after DataContextChanged, so the owner
    /// cannot be captured here; true if a tween was cut short.
    /// </summary>
    public bool Detach()
    {
        _hasValue = false;
        return Finish();
    }

    /// <summary>Jumps to the target and releases the frame callback; true if a tween was cut short.</summary>
    public bool Finish()
    {
        if (!_running) return false;
        Stop();
        Current = _to;
        return true;
    }

    private void Stop()
    {
        if (!_running) return;
        CompositionTarget.Rendering -= OnRendering;
        _running = false;
    }

    private void OnRendering(object? sender, object e)
    {
        var t = Math.Min(1, _clock.Elapsed / Duration);
        if (t >= 1)
        {
            Stop();
            Current = _to;
        }
        else
        {
            Progress = EaseOut(t);
            Current = _from + (_to - _from) * Progress;
        }
        render();
    }

    // Quintic ease-out: a strong ease that lands most of the travel early, close to the
    // (0.23, 1, 0.32, 1) spline the settings disclosure uses.
    private static double EaseOut(double t) => 1 - Math.Pow(1 - t, 5);
}
