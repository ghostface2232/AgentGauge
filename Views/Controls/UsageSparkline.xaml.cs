using Gauge.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Gauge.Views.Controls;

public sealed partial class UsageSparkline : UserControl
{
    private const double Inset = 1;
    private readonly ScalarTransition _hoverFade = new() { Duration = TimeSpan.FromMilliseconds(80) };
    private double? _hoverX;
    public UsageSparkline() => InitializeComponent();
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<BurndownPoint>), typeof(UsageSparkline),
        new PropertyMetadata(null, (d, _) => ((UsageSparkline)d).Redraw()));
    public IReadOnlyList<BurndownPoint>? Points
    {
        get => (IReadOnlyList<BurndownPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();
    private void Redraw()
    {
        if (Actual is null) return;
        var actual = new PointCollection();
        var ideal = new PointCollection();
        if (Points is { Count: >= UsageBurndown.MinimumSamples } points)
            foreach (var p in points)
            {
                actual.Add(ToCanvas(p.X, p.Remaining));
                if (p.IdealRemaining is { } remaining)
                    ideal.Add(ToCanvas(p.X, remaining));
            }
        Actual.Points = actual;
        Ideal.Points = ideal;
        // The row forgets its hover position once the plot drops below the minimum
        // (UsageWindowRowViewModel.OnBurndownChanged); forget it here too, or a plot that
        // refills while the pointer never left would mark a point the caption no longer names.
        if (Points is not { Count: >= UsageBurndown.MinimumSamples }) _hoverX = null;
        UpdateHoverMarker();
    }
    private Point ToCanvas(double x, double remaining) => new(
        Inset + x * Math.Max(0, ActualWidth - 2 * Inset),
        Inset + (1 - remaining) * Math.Max(0, ActualHeight - 2 * Inset));
    // Resolves the same sample as the row's hover caption (UsageBurndown.Nearest over the
    // same list and position), so the marker and the caption always describe one reading.
    private void UpdateHoverMarker()
    {
        if (_hoverX is not { } x || Points is not { Count: >= UsageBurndown.MinimumSamples } points
            || UsageBurndown.Nearest(points, x) is not { } sample)
        {
            ShowHoverLayer(false);
            return;
        }
        var at = ToCanvas(sample.X, sample.Remaining);
        HoverGuide.X1 = HoverGuide.X2 = at.X;
        HoverGuide.Y1 = 0;
        HoverGuide.Y2 = ActualHeight;
        Canvas.SetLeft(HoverDot, at.X - HoverDot.Width / 2);
        Canvas.SetTop(HoverDot, at.Y - HoverDot.Height / 2);
        ShowHoverLayer(true);
    }
    // Only the marker's arrival and exit fade; moving between samples stays instant so the
    // marker keeps up with the pointer.
    private void ShowHoverLayer(bool shown)
    {
        HoverLayer.OpacityTransition = MotionPreference.AnimationsEnabled ? _hoverFade : null;
        HoverLayer.Opacity = shown ? 1 : 0;
    }
    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (ActualWidth <= 2 * Inset) return;
        _hoverX = (e.GetCurrentPoint(this).Position.X - Inset) / (ActualWidth - 2 * Inset);
        UpdateHoverMarker();
        if (DataContext is UsageWindowRowViewModel row) row.HoverBurndown(_hoverX);
    }
    private void OnPointerExited(object sender, PointerRoutedEventArgs e) => ClearHover();
    private void OnUnloaded(object sender, RoutedEventArgs e) => ClearHover();
    private void ClearHover()
    {
        _hoverX = null;
        UpdateHoverMarker();
        if (DataContext is UsageWindowRowViewModel row) row.HoverBurndown(null);
    }
}
