using System.Numerics;
using System.Runtime.InteropServices;
using Gauge.Localization;
using Gauge.Models;
using Gauge.Services;
using Gauge.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace Gauge.Views;

/// <summary>
/// Borderless, always-on-top popover modeled on the Windows 11 Quick Settings panel.
/// It is a separate <see cref="AppWindow"/> (not a WinUI Flyout): we drive show/hide,
/// positioning, light dismiss, the toggle-flicker guard, and the slide-in ourselves.
/// It hosts two views — the usage cards and the settings panel — with an animated
/// transition between them.
/// </summary>
public sealed partial class PopoverWindow : Window
{
    // --- Layout (device-independent pixels; scaled by DPI at placement time) ---
    private const double PopoverWidthDip = 360;
    private const double PopoverHeightDip = 480; // fallback height before content is measured
    // Hard cap on the popover's height. Content taller than this scrolls inside
    // BodyScroll instead of growing the window; the footer bar stays pinned. ~800
    // keeps the popover comfortable even on a 1080p display.
    private const double MaxPopoverHeightDip = 800;
    private const double EdgeMarginDip = 12;
    private const double CornerRadiusDip = 8;
    // DesiredSize can land on a fractional physical pixel at 125/150% DPI. Keep a
    // small client-area inset so the final footer row never touches the window edge.
    private const double ContentHeightSafetyDip = 4;

    // --- Slide-in animation (tunable) ---
    private const double SlideOffsetY = 24;       // start offset below final position
    private const int SlideDurationMs = 180;      // 150–200ms feels right

    // --- Notification disclosure animation ---
    private const int NotificationExpandDurationMs = 180;
    private const int NotificationCollapseDurationMs = 140;
    private const double NotificationSlideOffsetY = 6;

    private static readonly TimeSpan RefreshSpinDuration = TimeSpan.FromMilliseconds(550);

    // --- Toggle guard ---
    // A tray click that deactivates+hides the popover lands here first; any reopen
    // within this window is treated as a toggle-close and ignored.
    private const long ToggleGuardMs = 200;

    private readonly nint _hwnd;
    private readonly NativeMethods.SUBCLASSPROC _windowSubclassProc;
    private bool _isShown;
    private long _lastHiddenAtTick;
    private bool _notificationOptionsExpanded;
    private Storyboard? _notificationOptionsStoryboard;

    // Target monitor captured when the popover opens; reused for content-driven
    // resizes so the popover stays anchored even if the cursor later moves away.
    private RectInt32 _workArea;
    private double _scale = 1.0;

    // Guards against re-entrancy: MoveAndResize triggers a layout pass that fires
    // SizeChanged synchronously, which would call back into the resize logic.
    private bool _isResizing;
    private bool _settingsResizeQueued;
    private bool _isViewTransitioning;
    private bool _isSettingsView;
    private double _usageViewHeightDip;
    private double _settingsViewHeightDip;
    private Storyboard? _viewTransitionStoryboard;
    private int _titleIconLoadId;
    private string? _titleIconKey;
    private bool _xamlRootChangedHooked;
    private AutoHideScrollBar? _usageAutoHide;
    private AutoHideScrollBar? _settingsAutoHide;

    // Live drag-to-reorder for the two service lists. Created once per host (the usage list's
    // items panel once it loads; the settings repeater up front).
    private ReorderSurface? _usageReorder;
    private ReorderSurface? _authReorder;

    /// <summary>Raised whenever the popover is actually shown (after the toggle guard).</summary>
    public event EventHandler? Opened;

    public event EventHandler? SettingsOpened;

    public PopoverWindow()
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        _windowSubclassProc = NonClientSubclassProc;
        _ = NativeMethods.SetWindowSubclass(
            _hwnd, _windowSubclassProc, NativeMethods.NonClientSubclassId, 0);
        Closed += (_, _) =>
        {
            _ = NativeMethods.RemoveWindowSubclass(
                _hwnd, _windowSubclassProc, NativeMethods.NonClientSubclassId);
        };

        ConfigurePresenter();
        HideFromTaskbar();
        RemoveCaptionFrame();

        // Frosted Quick-Settings look.
        SystemBackdrop = new DesktopAcrylicBackdrop();
        // Seed the scale from the window's current monitor so the pre-warm decode below
        // (and a theme change before the first Show) targets the right pixel size;
        // Show() recaptures from the target monitor. Reuses the same monitor-DPI helper
        // (and its GetDpiForWindow fallback) as CaptureTargetMonitor.
        _scale = GetScaleForDisplayArea(DisplayArea.GetFromWindowId(
            Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd), DisplayAreaFallback.Nearest));
        // Keep the level-to-brush converter resolving against the LIVE theme: XAML
        // ThemeResource references re-resolve on their own, but the converter's code
        // lookup would otherwise stay pinned to the launch theme (Application.
        // RequestedTheme never changes). Seed now, retarget on every switch, and nudge
        // the level bindings so already-rendered pace captions pick up the new brush.
        SyncLevelBrushTheme();
        RootHost.ActualThemeChanged += (_, _) =>
        {
            UpdateDwmTheme();
            _ = UpdateTitleIcon();
            SyncLevelBrushTheme();
            (RootHost.DataContext as UsageViewModel)?.RefreshLevelBrushes();
        };
        // A live DPI change while the popover is shown (monitor scaling changed in
        // Settings, dock/undock) arrives via XamlRoot.Changed: recapture the scale,
        // re-decode the title mark, and re-place so the DIP size is preserved. While
        // hidden, the next Show() recaptures from the target monitor anyway.
        RootHost.Loaded += (_, _) =>
        {
            if (_xamlRootChangedHooked || RootHost.XamlRoot is not { } xamlRoot) return;
            _xamlRootChangedHooked = true;
            xamlRoot.Changed += (root, args) =>
            {
                if (!_isShown) return;
                var scale = root.RasterizationScale;
                if (scale <= 0 || Math.Abs(scale - _scale) < 0.001) return;
                _scale = scale;
                _ = UpdateTitleIcon();
                // The work area holds fewer DIPs at a larger scale: recompute the caps and
                // re-measure, or a tall view keeps its old cap and clips the bottom bar.
                ApplyScrollCaps();
                ResizeToContent();
            };
        };
        _ = UpdateTitleIcon();

        // Start with DWM rounded corners. To switch to a larger radius later, make the
        // window background transparent and round RootBorder instead (its CornerRadius
        // is already set below); keep ApplyDwmRoundedCorners off in that mode.
        ApplyDwmRoundedCorners();
        UpdateDwmTheme();
        RootBorder.CornerRadius = new CornerRadius(CornerRadiusDip);

        // Resize the window to match content height as it loads/changes (no filler).
        RootBorder.SizeChanged += OnContentSizeChanged;
        SettingsBorder.SizeChanged += OnContentSizeChanged;
        // SettingsBorder stretches to the window and its scroll absorbs growth, so its own
        // SizeChanged never sees a disclosure opening or a service being added. The panel
        // inside the scroll is top-aligned and sized by its content, so it does.
        SettingsContent.SizeChanged += OnSettingsContentSizeChanged;

        // Scrollbars reveal while scrolling and hide ~1s after it stops, so they don't sit
        // permanently over the cards' right edge.
        _usageAutoHide = new AutoHideScrollBar(BodyScroll);
        _settingsAutoHide = new AutoHideScrollBar(SettingsScroll);

        // Press-and-drag reorder for the settings services list. The usage list's surface is
        // created in OnUsagePanelLoaded (its items panel is built by the ItemsControl template).
        _authReorder = new ReorderSurface(
            AuthRepeater,
            () => (SettingsBorder.DataContext as SettingsViewModel)?.Authentication.Count ?? 0,
            index => AuthRepeater.TryGetElement(index) as FrameworkElement,
            (from, to) =>
            {
                if (SettingsBorder.DataContext is not SettingsViewModel vm) return;
                // Check the captured slots against the current collection before resolving services.
                if (!ReorderPlan.CanCommit(from, to, vm.Authentication.Count)) return;
                vm.MoveTool(from, to);
            });

        Activated += OnActivated;

        // Created hidden — this is a tray-only background app.
        AppWindow.Hide();
    }

    /// <summary>Tray left-click entry point: toggles the popover through the guard.</summary>
    public void Toggle()
    {
        // If the same click just deactivated+hid us, treat it as a toggle-close.
        if (Environment.TickCount64 - _lastHiddenAtTick < ToggleGuardMs)
        {
            return;
        }

        if (_isShown)
        {
            Hide();
        }
        else
        {
            Show();
        }
    }

    public void Show()
    {
        CaptureTargetMonitor();

        // Re-decode the title mark for the monitor we're about to open on: the target
        // physical size depends on this monitor's DPI, which CaptureTargetMonitor just
        // refreshed. The key-dedupe inside makes this a no-op when the scale is unchanged.
        _ = UpdateTitleIcon();

        ApplyScrollCaps();

        _isShown = true;

        // Size to content up front so we open at the right height (no flash, no
        // bottom filler); SizeChanged keeps it matched as data loads/changes.
        ResizeToContent();

        AppWindow.Show(activateWindow: true);
        // Apply after showing as well: DWM can recreate non-client attributes when
        // an AppWindow transitions from hidden to visible. This includes the corner
        // preference — if it is not re-applied, the window reverts to a square (the
        // borderless tool-window default) and its 1px client edge shows as a square
        // light seam that ignores the XAML border's rounded corners.
        ApplyDwmRoundedCorners();
        UpdateDwmTheme();
        Activate();
        // As a tray/background app, Activate() alone often does not make the window the
        // real foreground window, so DesktopAcrylic renders its inactive fallback (a
        // solid, near-white fill) until the user clicks it. Force foreground so the
        // acrylic engages immediately. Succeeds because the foreground-lock timeout was
        // zeroed at startup (see ForegroundLockGuard.Disable).
        _ = NativeMethods.SetForegroundWindow(_hwnd);
        UpdateDwmTheme();
        // Re-apply once more after the show settles: some DWM attribute recreation
        // lands slightly after AppWindow.Show returns.
        RootHost.DispatcherQueue.TryEnqueue(() =>
        {
            RemoveCaptionFrame();
            ApplyDwmRoundedCorners();
            UpdateDwmTheme();
        });
        PlayShowAnimation();

        // Confirmed open (passed the toggle guard) — let listeners (e.g. the
        // coordinator's debounced forced refresh) react.
        Opened?.Invoke(this, EventArgs.Empty);

        // Flash the scrollbar once content has settled, hinting the list scrolls, then auto-hide.
        RootHost.DispatcherQueue.TryEnqueue(() => _usageAutoHide?.Reveal());
    }

    // Cap the scrollable body so the window fits the work area AND never exceeds
    // MaxPopoverHeightDip. The window itself is capped by PopoverPlacement, while
    // BodyScroll and SettingsScroll stretch to fill Row 1 completely flush to the footer.
    private void ApplyScrollCaps()
    {
        BodyScroll.ClearValue(FrameworkElement.MaxHeightProperty);
        SettingsScroll.ClearValue(FrameworkElement.MaxHeightProperty);
    }

    /// <summary>Binds the popover content to a view model for data display.</summary>
    public void BindViewModel(object viewModel) => RootHost.DataContext = viewModel;

    /// <summary>
    /// Re-measures the usage view after a completed coordinator update. The enqueue
    /// lets bindings and ItemsControl containers finish their layout first.
    /// </summary>
    public void RefreshUsageLayout()
    {
        RootHost.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isShown || _isViewTransitioning || RootBorder.Visibility != Visibility.Visible) return;
            MeasureAndStoreUsageHeight();
            PositionAndResize(_usageViewHeightDip);
        });
    }

    /// <summary>Binds the settings view hosted inside this popover.</summary>
    public void BindSettingsViewModel(object viewModel) => SettingsBorder.DataContext = viewModel;

    public void Hide()
    {
        _isShown = false;
        _lastHiddenAtTick = Environment.TickCount64;
        ResetToUsageView();
        AppWindow.Hide();
    }

    private void ConfigurePresenter()
    {
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);

        // Hide from Alt-Tab. This has thrown NotImplementedException in the field, and nothing
        // above OnLaunched catches it, so it would end a tray app with no visible trace.
        // WS_EX_TOOLWINDOW from HideFromTaskbar also keeps the window out of Alt-Tab.
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("app", $"IsShownInSwitchers failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void HideFromTaskbar()
    {
        // WS_EX_TOOLWINDOW keeps the popover off the taskbar (and reinforces Alt-Tab).
        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        var updated = (nint)((long)exStyle | NativeMethods.WS_EX_TOOLWINDOW);
        _ = NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, updated);
    }

    /// <summary>
    /// Strips the residual WS_CAPTION (= WS_BORDER | WS_DLGFRAME) from the window.
    /// OverlappedPresenter.SetBorderAndTitleBar(false, false) does not reliably remove
    /// it at the Win32 level for a non-resizable borderless window (microsoft-ui-xaml
    /// #7629). The leftover frame's INNER edge is rectangular, so it shows as a thin
    /// light line with square corners sitting inside the DWM-rounded outer edge — the
    /// "two different corner radii" seam. DWMWCP_ROUND keeps the outer corners rounded
    /// without the caption frame.
    /// </summary>
    private void RemoveCaptionFrame()
    {
        var style = (long)NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE);
        var updated = style & ~NativeMethods.WS_CAPTION;
        if (updated == style)
        {
            return;
        }

        _ = NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE, (nint)updated);
        // The frame size is cached until SWP_FRAMECHANGED forces a non-client recompute.
        _ = NativeMethods.SetWindowPos(
            _hwnd, nint.Zero, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER
                | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    /// <summary>
    /// WinUI's non-resizable OverlappedPresenter can restore WS_DLGFRAME after we
    /// clear WS_CAPTION. Claim the complete window rectangle as client area so that
    /// residual style has no non-client pixels to paint. DWM still owns the shadow
    /// and rounded outer clip.
    /// </summary>
    private nint NonClientSubclassProc(
        nint hWnd,
        uint message,
        nint wParam,
        nint lParam,
        nuint subclassId,
        nuint referenceData)
    {
        if (message == NativeMethods.WM_NCCALCSIZE && wParam != 0)
        {
            return 0;
        }

        return NativeMethods.DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private void ApplyDwmRoundedCorners()
    {
        var preference = NativeMethods.DWMWCP_ROUND;
        _ = NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
    }

    /// <summary>Points the shared level-to-brush converter at the window's current
    /// ActualTheme so its code-side resource lookups match what ThemeResource resolves.</summary>
    private void SyncLevelBrushTheme()
    {
        if (RootHost.Resources["LevelToBrush"] is Converters.UsageLevelToBrushConverter converter)
        {
            converter.Theme = RootHost.ActualTheme;
        }
    }

    private void UpdateDwmTheme()
    {
        // Borderless windows can retain a light non-client frame/shadow even while
        // their XAML content is dark. Tell DWM the actual XAML theme so edge pixels
        // and the shadow use the matching dark/light treatment.
        var useDarkMode = RootHost.ActualTheme == ElementTheme.Dark ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDarkMode, sizeof(int));

        // The full-window client area established by NonClientSubclassProc makes a
        // separate DWM outline unnecessary. Suppress it in both themes so Windows'
        // accent color cannot produce a blue ring around the rounded acrylic edge.
        var borderColor = NativeMethods.DWMWA_COLOR_NONE;
        _ = NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep the window height matched to the shown view's content as it loads/changes.
        // Both views raise this; the one currently shown decides the height, so a settings
        // change (a disclosure opening, a service added) grows the window like a card does.
        if (_isShown && !_isViewTransitioning)
        {
            ResizeToContent();
        }
    }

    private void OnSettingsContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isShown || !_isSettingsView || _isViewTransitioning || _settingsResizeQueued) return;
        // Coalesced to one resize per dispatcher pass: an animating disclosure raises this
        // on every layout step, and several of those can land before the next frame.
        _settingsResizeQueued = true;
        RootHost.DispatcherQueue.TryEnqueue(() =>
        {
            _settingsResizeQueued = false;
            if (_isShown && _isSettingsView && !_isViewTransitioning) ResizeToContent();
        });
    }

    /// <summary>The measured height of whichever view is currently shown.</summary>
    private double CurrentViewHeightDip => _isSettingsView ? _settingsViewHeightDip : _usageViewHeightDip;

    /// <summary>
    /// Resizes the window to the shown view's intrinsic content height.
    /// We measure <see cref="RootBorder"/> (or <see cref="SettingsBorder"/>) with the fixed
    /// popover width and an UNBOUNDED height, so the result is the content's natural size
    /// and does not depend on the window's current size. (Reading ActualHeight here instead
    /// would feed the window's arranged — and therefore bounded — height back into the
    /// window size, collapsing it toward the minimum with each pass.)
    /// </summary>
    private void ResizeToContent()
    {
        if (_isResizing)
        {
            return;
        }

        _isResizing = true;
        try
        {
            if (_isSettingsView)
            {
                MeasureAndStoreSettingsHeight();
            }
            else
            {
                MeasureAndStoreUsageHeight();
            }
            PositionAndResize(CurrentViewHeightDip);
        }
        finally
        {
            _isResizing = false;
        }
    }

    private void CaptureTargetMonitor()
    {
        // Anchor to the monitor under the cursor (where the tray click happened) so we
        // follow the user across monitors. WorkArea excludes the taskbar wherever it is.
        NativeMethods.GetCursorPos(out var cursor);
        var area = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest);
        _workArea = area.WorkArea;
        _scale = GetScaleForDisplayArea(area);
    }

    private double GetScaleForDisplayArea(DisplayArea area)
    {
        // The scale must come from the *target* monitor, not GetDpiForWindow: while
        // hidden, the window may still sit on a different-DPI monitor, so on mixed-DPI
        // setups the first open would size and place the popover with the stale scale
        // (and the post-move DPI-change relayout would reuse it too). Resolve the
        // target DisplayArea's own effective DPI; fall back to the window DPI only if
        // the monitor lookup fails (e.g. the display disappeared mid-call).
        var monitor = Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(area.DisplayId);
        if (monitor != 0
            && NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0)
        {
            return dpiX / 96.0;
        }
        return NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
    }

    private void PositionAndResize(double contentHeightDip)
    {
        // WorkArea is physical pixels; the pure helper converts DIP sizes with the
        // captured DPI (see PopoverPlacement for the unit-tested math).
        var rect = PopoverPlacement.BottomRight(
            new PopoverPlacement.Rect(_workArea.X, _workArea.Y, _workArea.Width, _workArea.Height),
            _scale,
            contentHeightDip,
            PopoverWidthDip,
            MaxPopoverHeightDip,
            EdgeMarginDip,
            PopoverHeightDip,
            ContentHeightSafetyDip);

        // Skip if unchanged to avoid relayout churn from SizeChanged.
        if (AppWindow.Size.Width == rect.Width && AppWindow.Size.Height == rect.Height
            && AppWindow.Position.X == rect.X && AppWindow.Position.Y == rect.Y)
        {
            return;
        }

        AppWindow.MoveAndResize(new RectInt32(rect.X, rect.Y, rect.Width, rect.Height));
    }

    private void PlayShowAnimation()
    {
        if (!MotionPreference.AnimationsEnabled)
        {
            SlideTransform.Y = 0;
            RootHost.Opacity = 1;
            return;
        }

        SlideTransform.Y = SlideOffsetY;
        RootHost.Opacity = 0;

        var duration = new Duration(TimeSpan.FromMilliseconds(SlideDurationMs));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation
        {
            From = SlideOffsetY,
            To = 0,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, SlideTransform);
        Storyboard.SetTargetProperty(slide, "Y");

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, RootHost);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var storyboard = new Storyboard();
        _viewTransitionStoryboard = storyboard;
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    /// <summary>
    /// Developer visual-QA only (<c>--popover-demo</c>): keeps the popover open when it loses
    /// activation so it can be inspected or screenshotted from another window.
    /// </summary>
    public bool SuppressLightDismiss { get; set; }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        // Manual light dismiss: hide when the window loses activation.
        if (args.WindowActivationState == WindowActivationState.Deactivated && _isShown && !SuppressLightDismiss)
        {
            Hide();
        }
    }

    private void OnEscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }

    private void OnSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (_isViewTransitioning || _isSettingsView) return;
        _isSettingsView = true;
        AnimateViewTransition(
            RootBorder, SettingsBorder, UsageViewTransform, SettingsViewTransform, direction: 1);
        SettingsOpened?.Invoke(this, EventArgs.Empty);
        RootHost.DispatcherQueue.TryEnqueue(() => _settingsAutoHide?.Reveal());
    }

    // Turns the refresh glyph once on every click, including one the coordinator's 10-second
    // debounce absorbs, so a click that starts no read is still visibly heard.
    private void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        var visual = ElementCompositionPreview.GetElementVisual(RefreshGlyph);
        if (!MotionPreference.AnimationsEnabled)
        {
            visual.StopAnimation(nameof(visual.RotationAngleInDegrees));
            visual.RotationAngleInDegrees = 0;
            return;
        }

        visual.CenterPoint = new Vector3(RefreshGlyph.ActualSize / 2, 0);
        var compositor = visual.Compositor;
        var spin = compositor.CreateScalarKeyFrameAnimation();
        // No keyframe at 0, so the turn starts from the angle on screen. Ending on the next
        // whole turn at least half a turn ahead lets a click mid-spin flow into one more turn
        // rather than queue a turn per click or crawl through the tail of the current one.
        spin.InsertExpressionKeyFrame(
            1f,
            "Ceil((this.StartingValue + 180) / 360) * 360",
            compositor.CreateCubicBezierEasingFunction(new Vector2(0.33f, 1f), new Vector2(0.68f, 1f)));
        spin.Duration = RefreshSpinDuration;
        visual.StartAnimation(nameof(visual.RotationAngleInDegrees), spin);
    }

    private void OnNotificationOptionsClicked(object sender, RoutedEventArgs e)
    {
        _notificationOptionsExpanded = !_notificationOptionsExpanded;
        AnimateNotificationOptions(_notificationOptionsExpanded);
    }

    private void AnimateNotificationOptions(bool expand)
    {
        // Capture the animated values before stopping so a rapid second click retargets
        // from the current frame instead of snapping back to either endpoint.
        var currentHeight = NotificationKindRows.ActualHeight;
        var currentOpacity = NotificationKindRows.Opacity;
        var currentOffset = NotificationKindRowsTransform.Y;
        var currentRotation = NotificationOptionsGlyphRotation.Angle;
        _notificationOptionsStoryboard?.Stop();
        _notificationOptionsStoryboard = null;

        NotificationKindRows.Visibility = Visibility.Visible;
        NotificationKindRows.Height = double.NaN;
        var availableWidth = (NotificationKindRows.Parent as FrameworkElement)?.ActualWidth
            ?? NotificationKindRows.ActualWidth;
        NotificationKindRows.Measure(new Size(availableWidth, double.PositiveInfinity));
        var expandedHeight = NotificationKindRows.DesiredSize.Height;

        NotificationKindRows.Height = currentHeight;
        NotificationKindRows.Opacity = currentOpacity;
        NotificationKindRowsTransform.Y = currentOffset;
        NotificationOptionsGlyphRotation.Angle = currentRotation;

        if (!MotionPreference.AnimationsEnabled || expandedHeight <= 0)
        {
            ApplyNotificationOptionsEndState(expand);
            return;
        }

        var targetHeight = expand ? expandedHeight : 0;
        var targetOpacity = expand ? 1 : 0;
        var targetOffset = expand ? 0 : -NotificationSlideOffsetY;
        var targetRotation = expand ? 180 : 0;
        var fullDurationMs = expand
            ? NotificationExpandDurationMs
            : NotificationCollapseDurationMs;
        var remaining = Math.Clamp(
            Math.Abs(targetHeight - currentHeight) / expandedHeight,
            0.0,
            1.0);
        var duration = new Duration(TimeSpan.FromMilliseconds(
            Math.Max(1, fullDurationMs * remaining)));
        var storyboard = new Storyboard();
        // Height is the deliberate exception to composition-only animation: sibling rows
        // must move with the disclosure rather than jump. The dependent layout work is
        // bounded to this fixed two-row settings group and stays under 180ms.
        storyboard.Children.Add(CreateSplineTransitionAnimation(
            NotificationKindRows, "Height", currentHeight, targetHeight, duration, dependent: true));
        storyboard.Children.Add(CreateSplineTransitionAnimation(
            NotificationKindRows, "Opacity", currentOpacity, targetOpacity, duration));
        storyboard.Children.Add(CreateSplineTransitionAnimation(
            NotificationKindRowsTransform, "Y", currentOffset, targetOffset, duration, dependent: true));
        storyboard.Children.Add(CreateSplineTransitionAnimation(
            NotificationOptionsGlyphRotation, "Angle", currentRotation, targetRotation, duration, dependent: true));
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_notificationOptionsStoryboard, storyboard)) return;
            _notificationOptionsStoryboard = null;
            ApplyNotificationOptionsEndState(expand);
        };
        _notificationOptionsStoryboard = storyboard;
        storyboard.Begin();
    }

    private void ApplyNotificationOptionsEndState(bool expanded)
    {
        NotificationKindRows.Height = expanded ? double.NaN : 0;
        NotificationKindRows.Opacity = expanded ? 1 : 0;
        NotificationKindRowsTransform.Y = expanded ? 0 : -NotificationSlideOffsetY;
        NotificationKindRows.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        NotificationOptionsGlyphRotation.Angle = expanded ? 180 : 0;
    }

    private void OnAddServiceClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor
            || SettingsBorder.DataContext is not SettingsViewModel settings)
        {
            return;
        }

        // Build the picker from the registry's available tools each time it opens, so it
        // reflects what is still unregistered.
        var flyout = new MenuFlyout();
        var addable = settings.AddableTools;
        if (addable.Count == 0)
        {
            flyout.Items.Add(new MenuFlyoutItem { Text = Loc.Get("NoServicesToAdd"), IsEnabled = false });
        }
        else
        {
            foreach (var tool in addable)
            {
                var kind = tool.Kind;
                var item = new MenuFlyoutItem { Text = tool.DisplayName };
                item.Click += (_, _) => settings.AddTool(kind);
                flyout.Items.Add(item);
            }
        }

        flyout.ShowAt(anchor);
    }

    // A service row's secondary actions, built when the menu opens so each item reflects the
    // row's current state: switch account only once signed in (signing in is the row's own
    // button), add account where the tool supports more than one, and remove.
    private void OnServiceMoreClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AuthenticationCardViewModel card } anchor) return;

        var flyout = new MenuFlyout();
        if (card.SupportsCliLogin && !card.NeedsSignIn)
            flyout.Items.Add(new MenuFlyoutItem { Text = card.LoginButtonText, Command = card.LoginCommand });
        if (card.CanAddAccount)
        {
            var add = new MenuFlyoutItem { Text = Loc.Get("Account_Add") };
            add.Click += (_, _) => OnAddAccountClicked(anchor, e);
            flyout.Items.Add(add);
        }
        if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(new MenuFlyoutItem { Text = Loc.Get("Tooltip_Disconnect"), Command = card.RemoveCommand });
        flyout.ShowAt(anchor);
    }

    private void OnAddAccountClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AuthenticationCardViewModel card } anchor
            || SettingsBorder.DataContext is not SettingsViewModel settings) return;

        var input = new TextBox
        {
            Header = Loc.Get(card.Tool == ToolKind.GitHubCopilot ? "Account_GitHubUsername" : "Account_Name"),
            MaxLength = ToolAccount.LabelMaxLength,
            MinWidth = 220,
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, MaxWidth = 220 };
        var add = new Button { Content = Loc.Get("Account_Add"), IsEnabled = false };
        var content = new StackPanel { Spacing = 8 };
        if (card.Tool == ToolKind.GitHubCopilot)
            content.Children.Add(new TextBlock
            {
                Text = Loc.Get("Account_CopilotNamedOnly"), TextWrapping = TextWrapping.Wrap, MaxWidth = 220,
            });
        content.Children.Add(input);
        content.Children.Add(error);
        content.Children.Add(add);
        var flyout = new Flyout { Content = content };
        input.TextChanged += (_, _) =>
        {
            add.IsEnabled = settings.CanAddAccount(card.Tool, input.Text);
            error.Text = Loc.Get("Account_InvalidName");
            error.Visibility = !add.IsEnabled && input.Text.Trim().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        void Save()
        {
            if (!add.IsEnabled) return;
            if (settings.AddAccount(card.Tool, input.Text)) flyout.Hide();
            else
            {
                error.Text = Loc.Get("Settings_SaveFailed");
                error.Visibility = Visibility.Visible;
            }
        }
        add.Click += (_, _) => Save();
        input.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            Save();
        };
        flyout.Opened += (_, _) => input.Focus(FocusState.Programmatic);
        flyout.ShowAt(anchor);
    }

    // Build the usage list's reorder surface once its items panel exists. The ItemsControl
    // creates the StackPanel from its ItemsPanelTemplate, so we can't reference it until Loaded.
    private void OnUsagePanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not StackPanel panel || _usageReorder is not null)
        {
            return;
        }
        _usageReorder = new ReorderSurface(
            panel,
            () => panel.Children.Count,
            index => index >= 0 && index < panel.Children.Count ? panel.Children[index] as FrameworkElement : null,
            (from, to) =>
            {
                if (RootHost.DataContext is not UsageViewModel vm) return;
                // This surface counts the panel's realized children, which can briefly disagree
                // with the collection driving them, so re-check against the one being moved.
                if (!ReorderPlan.CanCommit(from, to, vm.Cards.Count)) return;
                vm.MoveTool(from, to);
            });
    }

    private void OnSettingsBackClicked(object sender, RoutedEventArgs e)
    {
        if (_isViewTransitioning || !_isSettingsView) return;
        _isSettingsView = false;
        AnimateViewTransition(
            SettingsBorder, RootBorder, SettingsViewTransform, UsageViewTransform, direction: -1);
    }

    private void AnimateViewTransition(
        FrameworkElement outgoing,
        FrameworkElement incoming,
        TranslateTransform outgoingTransform,
        TranslateTransform incomingTransform,
        int direction)
    {
        const double travel = 28;
        const int durationMs = 180;

        _isViewTransitioning = true;
        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0;
        incomingTransform.X = travel * direction;
        outgoing.Opacity = 1;
        outgoingTransform.X = 0;

        // Each view has its own height: the settings panel grows with its options, the usage
        // view with its cards. Resize to the incoming view's content as the slide starts so
        // the window lands at its size when the fade completes. The incoming view is
        // visible (above) by now, so its unbounded measure is its real content height.
        if (ReferenceEquals(incoming, RootBorder))
        {
            MeasureAndStoreUsageHeight();
        }
        else
        {
            MeasureAndStoreSettingsHeight();
        }
        PositionAndResize(CurrentViewHeightDip);

        if (!MotionPreference.AnimationsEnabled)
        {
            CompleteViewTransition();
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();
        storyboard.Children.Add(CreateTransitionAnimation(
            outgoingTransform, "X", 0, -travel * direction, duration, ease, dependent: true));
        storyboard.Children.Add(CreateTransitionAnimation(
            outgoing, "Opacity", 1, 0, duration, ease));
        storyboard.Children.Add(CreateTransitionAnimation(
            incomingTransform, "X", travel * direction, 0, duration, ease, dependent: true));
        storyboard.Children.Add(CreateTransitionAnimation(
            incoming, "Opacity", 0, 1, duration, ease));
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_viewTransitionStoryboard, storyboard)) return;
            _viewTransitionStoryboard = null;
            CompleteViewTransition();
        };
        // The completion handler deliberately ignores stale storyboards. Register this
        // one as the active transition before starting it; otherwise the identity check
        // always fails and _isViewTransitioning remains true forever, disabling Back.
        _viewTransitionStoryboard = storyboard;
        storyboard.Begin();

        void CompleteViewTransition()
        {
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1;
            outgoingTransform.X = 0;
            incoming.Opacity = 1;
            incomingTransform.X = 0;
            _isViewTransitioning = false;
            // Content can change under the slide — SettingsOpened clears or re-raises the
            // settings.json notice right after the measure above — and OnContentSizeChanged
            // drops those events while transitioning, so settle on the real height once
            // the incoming view has had a layout pass of its own.
            if (_isShown) RootHost.DispatcherQueue.TryEnqueue(ResizeToContent);
        }
    }

    private void ResetToUsageView()
    {
        _viewTransitionStoryboard?.Stop();
        _viewTransitionStoryboard = null;
        _isViewTransitioning = false;
        _isSettingsView = false;

        RootBorder.Visibility = Visibility.Visible;
        RootBorder.Opacity = 1;
        UsageViewTransform.X = 0;
        SettingsBorder.Visibility = Visibility.Collapsed;
        SettingsBorder.Opacity = 1;
        SettingsViewTransform.X = 0;
    }

    private void MeasureAndStoreUsageHeight()
    {
        RootBorder.Measure(new Size(PopoverWidthDip, double.PositiveInfinity));
        _usageViewHeightDip = RootBorder.DesiredSize.Height;
    }

    // The settings view's natural height. Its scroll's inner panel already carries the
    // 16dip bottom margin above the update bar; the window itself is capped by PopoverPlacement,
    // at which point the body scrolls within SettingsScroll.
    private void MeasureAndStoreSettingsHeight()
    {
        SettingsBorder.Measure(new Size(PopoverWidthDip, double.PositiveInfinity));
        _settingsViewHeightDip = SettingsBorder.DesiredSize.Height;
    }

    /// <summary>
    /// Sets the title mark for the current theme, pre-scaled to its exact on-screen pixel
    /// size via <see cref="IconDecoder"/>. _titleIconLoadId discards a load a newer
    /// theme/DPI change has superseded mid-await; _titleIconKey skips redundant reloads.
    /// </summary>
    private async Task UpdateTitleIcon()
    {
        var stem = RootHost.ActualTheme == ElementTheme.Dark ? "gauge_icon_dark" : "gauge_icon";
        // Use the captured target-monitor scale, not XamlRoot.RasterizationScale: at
        // Show() time the hidden window's XamlRoot still reports the *previous*
        // monitor's scale, so on mixed-DPI setups the icon would decode at the wrong
        // pixel size for the whole session (nothing re-runs this after the move).
        var scale = _scale;
        if (scale <= 0) scale = 1.0;
        var targetPx = (uint)Math.Max(1, Math.Round(TitleIcon.Width * scale));

        var key = $"{stem}@{targetPx}";
        if (key == _titleIconKey) return;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", $"{stem}.ico");
        var loadId = ++_titleIconLoadId;
        var source = await IconDecoder.LoadScaledAsync(path, targetPx);
        if (source is null || loadId != _titleIconLoadId) return;
        TitleIcon.Source = source;
        _titleIconKey = key;
    }

    private static DoubleAnimation CreateTransitionAnimation(
        DependencyObject target,
        string property,
        double from,
        double to,
        Duration duration,
        EasingFunctionBase easing,
        bool dependent = false)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = dependent,
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    private static DoubleAnimationUsingKeyFrames CreateSplineTransitionAnimation(
        DependencyObject target,
        string property,
        double from,
        double to,
        Duration duration,
        bool dependent = false)
    {
        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = duration,
            EnableDependentAnimation = dependent,
        };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(duration.TimeSpan),
            KeySpline = new KeySpline
            {
                ControlPoint1 = new Point(0.23, 1),
                ControlPoint2 = new Point(0.32, 1),
            },
            Value = to,
        });
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    /// <summary>
    /// Reveals a <see cref="ScrollViewer"/>'s vertical scrollbar instantly while the view is
    /// changing and fades it out ~1s after scrolling stops. Driven by us rather than the system
    /// so the bar never sits permanently over the cards, independent of the OS "always show
    /// scrollbars" setting. The fade animates the scrollbar element's opacity; if it can't be
    /// located in the template, this degrades to a plain show/hide.
    /// </summary>
    private sealed class AutoHideScrollBar
    {
        private static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(1);
        private const int FadeOutMs = 250;

        private readonly ScrollViewer _scroller;
        private readonly DispatcherTimer _timer;
        private ScrollBar? _bar;
        private Storyboard? _fadeOut;

        public AutoHideScrollBar(ScrollViewer scroller)
        {
            _scroller = scroller;
            _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            _timer = new DispatcherTimer { Interval = HideDelay };
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                BeginFadeOut();
            };
            _scroller.ViewChanged += (_, _) => Reveal();
            _scroller.Loaded += (_, _) => _bar ??= FindVerticalScrollBar(_scroller);
        }

        public void Reveal()
        {
            _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _bar ??= FindVerticalScrollBar(_scroller);
            _fadeOut?.Stop();
            _fadeOut = null;
            if (_bar is not null)
            {
                _bar.Opacity = 1; // instant on scroll — no fade-in lag
            }

            _timer.Stop();
            _timer.Start();
        }

        private void BeginFadeOut()
        {
            if (_bar is null || !MotionPreference.AnimationsEnabled)
            {
                _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
                return;
            }

            var animation = new DoubleAnimation
            {
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(FadeOutMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, _bar);
            Storyboard.SetTargetProperty(animation, "Opacity");

            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(_fadeOut, storyboard))
                {
                    return; // superseded by a Reveal
                }

                _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
                _bar!.Opacity = 1; // reset so the next reveal is fully opaque
                _fadeOut = null;
            };
            _fadeOut = storyboard;
            storyboard.Begin();
        }

        private static ScrollBar? FindVerticalScrollBar(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollBar { Orientation: Orientation.Vertical } bar)
                {
                    return bar;
                }

                if (FindVerticalScrollBar(child) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Press-and-drag live reordering for one list of cards. The pressed card itself (not a
    /// ghost image) follows the pointer; the other cards animate aside in real time to open a
    /// gap at the insertion point — like reordering icons on a phone home screen. On release
    /// the card settles into the gap and the new order is committed (and persisted).
    ///
    /// Layout-agnostic: it snapshots each slot's laid-out position from the realized
    /// containers, so the same logic drives the usage list (a vertical StackPanel) and the
    /// settings services list (a vertical ItemsRepeater). The host element receives the pointer events
    /// and is the pointer-capture target; the supplied accessors map slot index → container
    /// and commit a logical move.
    /// </summary>
    private sealed class ReorderSurface
    {
        private const double DragThreshold = 6;   // pointer travel (px) before a press becomes a drag
        private const int ShiftMs = 170;          // how long a card takes to slide aside / settle
        private const double Hysteresis = 14;     // px a slot must win by to steal the target (anti-flicker)

        private readonly UIElement _host;
        private readonly Func<int> _count;
        private readonly Func<int, FrameworkElement?> _container;
        private readonly Action<int, int> _commit;
        private readonly Dictionary<FrameworkElement, Storyboard> _running = new();

        private bool _pressed;
        private bool _dragging;
        private uint _pointerId;
        private int _from;
        private int _target;
        private Point _pressPoint;
        private Point[] _home = Array.Empty<Point>();   // each slot's top-left, in host coordinates
        private Point[] _centers = Array.Empty<Point>(); // each slot's center, for nearest-slot targeting
        private FrameworkElement? _dragged;
        // Bumped whenever a gesture starts, is abandoned, or commits, so the settle
        // animation's completion can tell whether the drag it belongs to is still the
        // current one — and so one drop can only ever commit once.
        private int _gesture;

        public ReorderSurface(
            UIElement host, Func<int> count, Func<int, FrameworkElement?> container, Action<int, int> commit)
        {
            _host = host;
            _count = count;
            _container = container;
            _commit = commit;
            host.PointerPressed += OnPointerPressed;
            host.PointerMoved += OnPointerMoved;
            host.PointerReleased += OnPointerReleased;
            host.PointerCaptureLost += OnPointerEnded;
            host.PointerCanceled += OnPointerEnded;
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // _dragged outlives _dragging until the drop settles and commits. Starting a
            // second gesture during that window would retire the pending one before it
            // commits — losing the reorder the user just made — and would hit-test against
            // ActualOffset, which mid-settle no longer says where the cards appear. The press
            // is ignored, not swallowed: nothing marks it handled, so a card's own buttons
            // still receive it.
            if (_pressed || _dragging || _dragged is not null)
            {
                return;
            }
            var pt = e.GetCurrentPoint(_host).Position;
            var idx = HitTest(pt);
            if (idx < 0)
            {
                return;
            }
            _pressed = true;
            _from = idx;
            _pressPoint = pt;
            _pointerId = e.Pointer.PointerId;
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_pressed || e.Pointer.PointerId != _pointerId)
            {
                return;
            }
            var pt = e.GetCurrentPoint(_host).Position;

            if (!_dragging)
            {
                if (Math.Abs(pt.X - _pressPoint.X) < DragThreshold && Math.Abs(pt.Y - _pressPoint.Y) < DragThreshold)
                {
                    return; // still within the tap tolerance — let a click through
                }
                if (!BeginDrag(e.Pointer))
                {
                    _pressed = false;
                    return;
                }
            }

            // Opening the popover forces a refresh, so a provider result can land mid-drag and
            // add or remove a card. The snapshot taken at BeginDrag then describes a layout that
            // no longer exists: abandon the gesture rather than shift and commit by indices that
            // now point at different cards.
            if (!ReorderPlan.SnapshotMatches(_count(), _home.Length))
            {
                Abandon();
                return;
            }

            var dx = pt.X - _pressPoint.X;
            var dy = pt.Y - _pressPoint.Y;

            // Keep the card within the list's content width so it never crosses into the
            // scroll viewer's edge padding (where it would be clipped). For the full-width
            // lists this pins X to 0 (vertical-only drag); a multi-column layout would let the
            // card move between columns but not past the left/right edge.
            if (_dragged is not null)
            {
                var hostWidth = (_host as FrameworkElement)?.ActualWidth ?? double.MaxValue;
                var minDx = -_home[_from].X;
                var maxDx = hostWidth - _dragged.ActualWidth - _home[_from].X;
                dx = Math.Clamp(dx, Math.Min(minDx, maxDx), Math.Max(minDx, maxDx));

                // The pressed card tracks the pointer instantly (no animation).
                StopAnimation(_dragged);
                var t = Translate(_dragged);
                t.X = dx;
                t.Y = dy;
            }

            // Insertion point = the slot the dragged card is now nearest to. The card center
            // already reflects the clamped X (so it can reach the next column) plus the free Y.
            var center = new Point(_centers[_from].X + dx, _centers[_from].Y + dy);
            var target = ComputeTarget(center);
            if (target != _target)
            {
                _target = target;
                ShiftOthers();
            }
            e.Handled = true;
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            // Ignore a release from some other pointer (a second finger, a second button)
            // so it cannot drop this drag at whatever target it happens to be holding. The
            // capture-lost path deliberately keeps no such guard: it is the net that must
            // still settle a drag whose own pointer went away.
            if (!_pressed || e.Pointer.PointerId != _pointerId)
            {
                return;
            }
            var wasDragging = _dragging;
            var from = _from;
            var target = _target;
            _pressed = false;
            // Clear _dragging before releasing the capture: the release synchronously raises
            // PointerCaptureLost, whose handler would otherwise still see a live drag and
            // settle it, leaving this method to settle the same gesture a second time.
            _dragging = false;
            _host.ReleasePointerCaptures();
            if (!wasDragging)
            {
                return; // a plain tap — nothing to reorder
            }
            e.Handled = true;
            Settle(from, target);
        }

        private void OnPointerEnded(object sender, PointerRoutedEventArgs e)
        {
            // Capture lost / canceled mid-drag: settle at the current target so the cards
            // aren't stranded mid-shift.
            if (!_dragging)
            {
                _pressed = false;
                return;
            }
            var from = _from;
            var target = _target;
            _pressed = false;
            Settle(from, target);
        }

        private bool BeginDrag(Pointer pointer)
        {
            var n = _count();
            if (n <= 1 || _from < 0 || _from >= n)
            {
                return false;
            }
            _home = new Point[n];
            _centers = new Point[n];
            for (var i = 0; i < n; i++)
            {
                var el = _container(i);
                _home[i] = el is null ? default : new Point(el.ActualOffset.X, el.ActualOffset.Y);
                _centers[i] = el is null
                    ? default
                    : new Point(el.ActualOffset.X + (el.ActualWidth / 2), el.ActualOffset.Y + (el.ActualHeight / 2));
            }
            _dragged = _container(_from);
            if (_dragged is null)
            {
                return false;
            }
            Canvas.SetZIndex(_dragged, 1); // lift above the cards it slides over
            _dragging = true;
            _gesture++;
            _target = _from;
            _host.CapturePointer(pointer);
            return true;
        }

        /// <summary>
        /// Drops the gesture without reordering: the cards return to their real positions and
        /// no move is committed. Bumping the gesture id also disarms a settle animation already
        /// in flight, so its completion cannot commit indices from the abandoned drag.
        /// </summary>
        private void Abandon()
        {
            _gesture++;
            _pressed = false;
            _dragging = false;
            _host.ReleasePointerCaptures();
            ClearTransforms();
            _dragged = null;
            // Drop the snapshot too, so anything still holding an index from this gesture
            // fails SnapshotMatches by construction rather than by a count coincidence.
            _home = Array.Empty<Point>();
            _centers = Array.Empty<Point>();
        }

        private void Settle(int from, int target)
        {
            _dragging = false;
            var slot = Math.Clamp(target, 0, Math.Max(0, _home.Length - 1));
            var gesture = _gesture;
            if (_dragged is null)
            {
                Commit(gesture, from, slot);
                return;
            }
            // Slide the card into its gap, then swap the visual transforms for the real order in
            // one synchronous step so there is no jump.
            AnimateTo(_dragged, _home[slot].X - _home[from].X, _home[slot].Y - _home[from].Y,
                () => Commit(gesture, from, slot));
        }

        private void Commit(int gesture, int from, int slot)
        {
            // The settle animation runs for ShiftMs, so the list can still change between the
            // drop and here. Commit only for the gesture that is still current and only while
            // the list matches the snapshot the indices came from. Stale slots can address
            // a different service after a card appears or disappears.
            if (gesture != _gesture)
            {
                // Superseded — by an abandon, or by a new drag begun during the settle. Leave
                // the transforms alone: they now belong to whatever replaced this gesture.
                return;
            }
            // The original slots refer to a different pair of services after the first commit.
            _gesture++;
            var live = _count();
            ClearTransforms();
            _dragged = null;
            if (ReorderPlan.SnapshotMatches(live, _home.Length))
            {
                // from and slot are both bounded by the snapshot (BeginDrag validated from;
                // Settle clamped slot), so a matching live count makes them valid slots here.
                _commit(from, slot);
            }
        }

        // Insertion slot for the dragged card: whichever home slot its center is now closest to
        // (so a card flows into a slot once it is over that slot's half, like a phone home
        // screen). A hysteresis band means a rival slot has to win by a clear margin before it
        // steals the target — that gives a little resistance so the order doesn't flicker when
        // the card hovers on a boundary.
        private int ComputeTarget(Point center)
        {
            // Bounded by the snapshot, never the live count: the centers being compared are the
            // ones captured at BeginDrag, so a list that grew mid-drag has no center to offer.
            var n = _centers.Length;
            if (n == 0)
            {
                return _target;
            }
            var current = Math.Clamp(_target, 0, n - 1);

            var nearest = current;
            var nearestDist = double.MaxValue;
            for (var i = 0; i < n; i++)
            {
                var dist = Distance(center, _centers[i]);
                if (dist < nearestDist)
                {
                    nearestDist = dist;
                    nearest = i;
                }
            }

            if (nearest == current)
            {
                return current;
            }
            // Only switch if the new slot is closer than the current one by the hysteresis margin.
            return nearestDist + Hysteresis < Distance(center, _centers[current]) ? nearest : current;
        }

        private static double Distance(Point a, Point b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        // Animate every non-dragged card to the slot it occupies once the dragged card is
        // inserted at _target, opening (and closing) the gap live.
        private void ShiftOthers()
        {
            // Planned over the snapshot, so every slot and index below addresses _home safely.
            var order = ReorderPlan.SlotOrder(_home.Length, _from, _target);

            for (var slot = 0; slot < order.Length; slot++)
            {
                var logical = order[slot];
                if (logical == _from)
                {
                    continue;
                }
                var el = _container(logical);
                if (el is null)
                {
                    continue;
                }
                AnimateTo(el, _home[slot].X - _home[logical].X, _home[slot].Y - _home[logical].Y);
            }
        }

        private int HitTest(Point pt)
        {
            for (var i = 0; i < _count(); i++)
            {
                var el = _container(i);
                if (el is null)
                {
                    continue;
                }
                double x = el.ActualOffset.X;
                double y = el.ActualOffset.Y;
                if (pt.X >= x && pt.X <= x + el.ActualWidth && pt.Y >= y && pt.Y <= y + el.ActualHeight)
                {
                    return i;
                }
            }
            return -1;
        }

        private static TranslateTransform Translate(FrameworkElement el)
        {
            if (el.RenderTransform is TranslateTransform existing)
            {
                return existing;
            }
            var transform = new TranslateTransform();
            el.RenderTransform = transform;
            return transform;
        }

        private void AnimateTo(FrameworkElement el, double x, double y, Action? completed = null)
        {
            var t = Translate(el);
            // Capture the currently-held values before stopping, so the new run starts from
            // where the card actually is (no snap-to-base flicker when retargeting mid-shift).
            var fromX = t.X;
            var fromY = t.Y;
            StopAnimation(el);
            if (!MotionPreference.AnimationsEnabled)
            {
                // Same order as the animated path, just without the travel: the completion
                // still runs only after the card sits at its slot.
                t.X = x;
                t.Y = y;
                completed?.Invoke();
                return;
            }

            var sb = new Storyboard();
            sb.Children.Add(Anim(t, "X", fromX, x));
            sb.Children.Add(Anim(t, "Y", fromY, y));
            sb.Completed += (_, _) =>
            {
                if (_running.TryGetValue(el, out var current) && ReferenceEquals(current, sb))
                {
                    _running.Remove(el);
                }
                completed?.Invoke();
            };
            _running[el] = sb;
            sb.Begin();
        }

        private static DoubleAnimation Anim(TranslateTransform target, string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ShiftMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        private void StopAnimation(FrameworkElement el)
        {
            if (_running.TryGetValue(el, out var sb))
            {
                sb.Stop();
                _running.Remove(el);
            }
        }

        private void ClearTransforms()
        {
            // Every element this gesture touched, not just the ones still in the list: a card
            // removed mid-drag is no longer reachable by index, and the repeater recycles its
            // container — a translate or z-index left on it would resurface under another card.
            var touched = new HashSet<FrameworkElement>(_running.Keys);
            if (_dragged is not null)
            {
                touched.Add(_dragged);
            }
            for (var i = 0; i < _count(); i++)
            {
                if (_container(i) is { } el)
                {
                    touched.Add(el);
                }
            }

            foreach (var el in touched)
            {
                StopAnimation(el);
                if (el.RenderTransform is TranslateTransform t)
                {
                    t.X = 0;
                    t.Y = 0;
                }
                Canvas.SetZIndex(el, 0);
            }
            _running.Clear();
        }
    }

    private static class NativeMethods
    {
        public const int GWL_EXSTYLE = -20;
        public const int GWL_STYLE = -16;
        public const long WS_EX_TOOLWINDOW = 0x00000080;
        // WS_CAPTION = WS_BORDER | WS_DLGFRAME — the non-client frame whose square
        // inner edge shows as the thin light seam on a borderless acrylic window.
        public const long WS_CAPTION = 0x00C00000;
        public const uint WM_NCCALCSIZE = 0x0083;
        public const nuint NonClientSubclassId = 1;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWCP_ROUND = 2;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        public static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate nint SUBCLASSPROC(
            nint hWnd,
            uint message,
            nint wParam,
            nint lParam,
            nuint subclassId,
            nuint referenceData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowSubclass(
            nint hWnd, SUBCLASSPROC subclassProc, nuint subclassId, nuint referenceData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RemoveWindowSubclass(
            nint hWnd, SUBCLASSPROC subclassProc, nuint subclassId);

        [DllImport("comctl32.dll")]
        public static extern nint DefSubclassProc(
            nint hWnd, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        public static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint hWnd);

        public const int MDT_EFFECTIVE_DPI = 0;

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }
    }
}
