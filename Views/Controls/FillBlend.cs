using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Gauge.Views.Controls;

/// <summary>
/// Carries a meter's level colour across the value tween that moves it, so a reading that
/// crosses into caution or danger changes colour as the fill travels instead of snapping
/// to the new colour at the start. It rides the meter's own <see cref="ValueTween"/>: the row
/// raises its new percent before its new level, so the tween is already running when the
/// brush changes. A brush change with no tween in flight (a theme switch, a recycled row,
/// animations off, or the other order) is drawn at once, as before.
/// </summary>
internal sealed class FillBlend
{
    private readonly SolidColorBrush _blend = new();
    private Color _from;
    private double _start = double.NaN;

    /// <summary>Starts blending from what is on screen now toward <paramref name="next"/>.</summary>
    public void Begin(Brush? previous, Brush? next, ValueTween tween)
    {
        var shown = IsBlending(tween) ? _blend.Color : (previous as SolidColorBrush)?.Color;
        if (!tween.IsRunning || shown is not { } from || next is not SolidColorBrush)
        {
            _start = double.NaN;
            return;
        }
        _from = from;
        _start = tween.Progress;
    }

    /// <summary>The brush to draw this frame: <paramref name="target"/> unless a blend is in flight.</summary>
    public Brush? Resolve(Brush? target, ValueTween tween)
    {
        if (!IsBlending(tween) || target is not SolidColorBrush solid || _start >= 1)
        {
            _start = double.NaN;
            return target;
        }
        // The same row's value changed again mid-blend (the display basis flipped), which
        // restarts the tween at progress 0: carry on from the colour on screen instead of
        // jumping back to where the blend began.
        if (tween.Progress < _start)
        {
            _from = _blend.Color;
            _start = 0;
        }
        var t = Math.Clamp((tween.Progress - _start) / (1 - _start), 0, 1);
        _blend.Color = Lerp(_from, solid.Color, t);
        return _blend;
    }

    private bool IsBlending(ValueTween tween) => !double.IsNaN(_start) && tween.IsRunning;

    private static Color Lerp(Color a, Color b, double t) => Color.FromArgb(
        Channel(a.A, b.A, t), Channel(a.R, b.R, t), Channel(a.G, b.G, t), Channel(a.B, b.B, t));

    private static byte Channel(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);
}
