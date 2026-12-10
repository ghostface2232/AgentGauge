using System.Globalization;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Gauge.Localization;
using Gauge.Models;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Windows.UI.ViewManagement;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Gauge.Services;

/// <summary>Owns the system-tray icon, menu state, and icon rendering.</summary>
public sealed class TrayIconService : IDisposable
{
    // Tray icon assets. Two dimensions:
    //   • taskbar theme — the light stem has dark lines (for a light taskbar), the
    //     dark stem has white lines (for a dark taskbar);
    //   • usage level — a "_70" / "_90" suffix marks the caution/danger variants.
    // Final file name = "{stem}{levelSuffix}.ico", e.g. gauge_icon_dark_90.ico.
    private const string LightIconStem = "gauge_icon";
    private const string DarkIconStem = "gauge_icon_dark";

    // Usage thresholds that select the icon variant. These match the asset file
    // names (_70 / _90), matching the popover's usage-level thresholds.
    private const double CautionRatio = 0.70;
    private const double DangerRatio = 0.90;

    private readonly TrayIconWindow _trayIcon;
    private readonly DispatcherQueue? _dispatcher = DispatcherQueue.GetForCurrentThread();
    // Held to keep the ColorValuesChanged subscription alive for live theme switches.
    private readonly UISettings _uiSettings = new();

    // Current usage-level suffix ("" / "_70" / "_90"). Combined with the taskbar
    // theme to pick the icon asset; survives theme switches.
    private string _levelSuffix = string.Empty;

    // The chosen tool's ring, or null for the classic overall gauge. While set, the level
    // suffix is still tracked so clearing the target falls back to the right gauge variant.
    private StatusRingState? _ring;
    private UsageDisplayBasis _ringBasis;
    private readonly TrayRingIconRenderer _ringRenderer = new();
    // Inputs of the ring icon on screen, so an unchanged refresh causes no GDI churn.
    private (StatusRingState Ring, UsageDisplayBasis Basis, int Px, bool Dark)? _ringDrawn;

    // Held so we can dispose the previous GDI icon handle when swapping icons.
    private Icon? _currentIcon;
    // ICO sources carry their size frames; DPI does not change this source-cache key.
    private readonly Dictionary<string, Icon> _iconCache = new();
    // Mirrors of the preferences, used when constructing the native menu.
    private bool _startOnBoot;
    private NotificationPreferences _notifications = NotificationPreferences.Default;
    // Owns zeroing the foreground-lock timeout and restoring the user's value on exit
    // (once, even when Dispose and the ProcessExit handler race).
    private readonly ForegroundLockGuard _foregroundLock = new();
    // False for a demo instance running beside the real one: the guard is per-user global
    // state, so a second owner would restore the user's timeout under the main instance.
    private readonly bool _manageForegroundLock;
    // Held so we can unsubscribe the ProcessExit safety net on dispose.
    private readonly EventHandler _processExitHandler;
    private bool _disposed;

    /// <summary>Raised on left-click; wired to the popover toggle.</summary>
    public event EventHandler? LeftClicked;

    /// <summary>Context menu: "시작프로그램 등록" toggled. Argument is the new desired state.</summary>
    public event EventHandler<bool>? StartOnBootToggled;

    /// <summary>
    /// Context menu: one of the notification-kind items toggled. Like the other menu
    /// toggles this only reports intent — the owner applies and persists the change, then
    /// reflects the real result back through <see cref="SetNotificationPreferences"/>.
    /// </summary>
    public event EventHandler<(UsageNotificationKind Kind, bool Enabled)>? NotificationKindToggled;

    /// <summary>Context menu: "종료".</summary>
    public event EventHandler? ExitRequested;

    public TrayIconService(bool manageForegroundLock = true)
    {
        _currentIcon = LoadThemedIcon();
        try
        {
            _trayIcon = new TrayIconWindow(_currentIcon?.Handle ?? 0);
        }
        catch
        {
            foreach (var icon in _iconCache.Values) icon.Dispose();
            _ringRenderer.Dispose();
            throw;
        }

        _trayIcon.Selected += () => LeftClicked?.Invoke(this, EventArgs.Empty);
        _trayIcon.ContextMenuRequested += ShowContextMenu;
        _trayIcon.TaskbarRecreated += RefreshIconAppearance;

        _manageForegroundLock = manageForegroundLock;
        if (_manageForegroundLock) _foregroundLock.Disable();

        // Restore the persisted foreground-lock baseline on normal exit and CLR shutdown.
        _processExitHandler = (_, _) => { if (_manageForegroundLock) _foregroundLock.Restore(); };
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;

        RefreshMenuTheme();
        _uiSettings.ColorValuesChanged += OnColorValuesChanged;
    }

    /// <summary>Reflects the current start-on-boot state in the menu.</summary>
    public void SetStartOnBootChecked(bool isChecked) => _startOnBoot = isChecked;

    /// <summary>Reflects the persisted notification preferences in the menu.</summary>
    public void SetNotificationPreferences(NotificationPreferences preferences) => _notifications = preferences;

    private void ShowContextMenu(int x, int y)
    {
        RefreshMenuTheme();
        switch (_trayIcon.ShowMenu(x, y, _notifications, _startOnBoot))
        {
            case TrayIconWindow.MenuCommand.Thresholds:
                ToggleNotificationKind(UsageNotificationKind.Threshold);
                break;
            case TrayIconWindow.MenuCommand.Resets:
                ToggleNotificationKind(UsageNotificationKind.Reset);
                break;
            case TrayIconWindow.MenuCommand.StartOnBoot:
                _startOnBoot = !_startOnBoot;
                StartOnBootToggled?.Invoke(this, _startOnBoot);
                break;
            case TrayIconWindow.MenuCommand.Exit:
                ExitRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void ToggleNotificationKind(UsageNotificationKind kind)
    {
        var enabled = !_notifications.Allows(kind);
        _notifications = _notifications.With(kind, enabled);
        NotificationKindToggled?.Invoke(this, (kind, enabled));
    }

    /// <summary>
    /// Updates the tooltip with a last-updated time and a short usage summary.
    /// Shell tooltips are length-limited (~127 chars), so keep <paramref name="summary"/> brief.
    /// </summary>
    public void UpdateToolTip(string summary, DateTimeOffset? lastUpdated, string statusSummary = "")
    {
        var text = lastUpdated is { } updated
            ? Loc.Format("Tray_Tooltip", summary, updated.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture))
            : summary;
        // Put incidents first so the shell's 127-character limit cannot hide them behind usage.
        if (statusSummary.Length > 0) text = statusSummary + "\n" + text;
        _trayIcon.SetToolTip(text.Length > 127 ? text[..127] : text);
    }

    /// <summary>
    /// Updates the tray icon to reflect the highest usage ratio across all tools:
    /// normal below 70%, the caution variant at ≥70%, the danger variant at ≥90%.
    /// No-op (no GDI churn) when the resulting variant is unchanged.
    /// </summary>
    public void UpdateUsageLevel(double highestRatio)
    {
        var suffix = SuffixForRatio(highestRatio);
        if (suffix == _levelSuffix)
        {
            return;
        }

        _levelSuffix = suffix;
        if (_ring is null && LoadThemedIcon() is { } icon)
        {
            UpdateIcon(icon);
        }
    }

    /// <summary>
    /// Shows the chosen tool's logo ring, or — for null — returns to the classic gauge that
    /// <see cref="UpdateUsageLevel"/> drives. Redraws only when what the icon shows changed.
    /// </summary>
    public void UpdateStatusRing(StatusRingState? ring, UsageDisplayBasis basis)
    {
        var wasRing = _ring is not null;
        _ring = ring;
        _ringBasis = basis;
        if (ring is null)
        {
            _ringDrawn = null;
            if (wasRing && LoadThemedIcon() is { } icon) UpdateIcon(icon);
            return;
        }

        RefreshRingIcon();
    }

    private void RefreshRingIcon()
    {
        if (_ring is null) return;
        var px = TrayIconPixelSize();
        var dark = IsTaskbarDarkTheme();
        var inputs = (_ring, _ringBasis, px, dark);
        if (_ringDrawn == inputs) return;
        try
        {
            if (TryUpdateIcon(_ringRenderer.Render(_ring, px, dark, _ringBasis))) _ringDrawn = inputs;
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or InvalidOperationException)
        {
            DiagnosticsLog.Write("tray", $"Tray ring icon could not be drawn: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The tray's small-icon size at the taskbar's DPI. Read per draw, because the ring is
    /// rendered at exact pixels and a DPI change would otherwise leave it scaled.
    /// </summary>
    private static int TrayIconPixelSize()
    {
        var taskbar = PInvoke.FindWindow("Shell_TrayWnd", null);
        var dpi = taskbar != HWND.Null ? PInvoke.GetDpiForWindow(taskbar) : 0;
        if (dpi == 0) dpi = PInvoke.GetDpiForSystem();
        var size = PInvoke.GetSystemMetricsForDpi(SYSTEM_METRICS_INDEX.SM_CXSMICON, dpi);
        return size > 0 ? size : 16;
    }

    private static string SuffixForRatio(double ratio)
    {
        if (double.IsNaN(ratio))
        {
            ratio = 0;
        }

        if (ratio >= DangerRatio)
        {
            return "_90";
        }

        return ratio >= CautionRatio ? "_70" : string.Empty;
    }

    /// <summary>
    /// Swaps the tray icon bitmap at runtime (used by both the usage-level and the
    /// taskbar-theme paths). Disposes the previous GDI handle after the swap.
    /// </summary>
    public void UpdateIcon(Icon icon)
    {
        ArgumentNullException.ThrowIfNull(icon);
        TryUpdateIcon(icon);
    }

    private bool TryUpdateIcon(Icon icon)
    {
        var previous = _currentIcon;
        if (ReferenceEquals(previous, icon)) return true;

        if (!_trayIcon.SetIcon(icon.Handle))
        {
            if (!_iconCache.ContainsValue(icon)) icon.Dispose();
            return false;
        }

        _currentIcon = icon;
        if (previous is not null && !_iconCache.ContainsValue(previous)) previous.Dispose();
        return true;
    }

    private void OnColorValuesChanged(UISettings sender, object args)
    {
        // UISettings raises this event off the UI thread.
        _dispatcher?.TryEnqueue(() =>
        {
            if (_disposed) return;
            RefreshMenuTheme();
            RefreshIconAppearance();
        });
    }

    private void RefreshIconAppearance()
    {
        if (_ring is not null) RefreshRingIcon();
        else if (LoadThemedIcon() is { } icon) UpdateIcon(icon);
    }

    private void RefreshMenuTheme() => TrayMenuTheme.Apply(IsDarkTheme("AppsUseLightTheme"));

    private Icon? LoadThemedIcon()
    {
        var stem = IsTaskbarDarkTheme() ? DarkIconStem : LightIconStem;

        // Preferred asset for the current theme + usage level, then progressively
        // looser fallbacks: same theme without the level suffix, then the light
        // default. Keeps the icon sensible even if a variant is missing.
        foreach (var fileName in new[] { $"{stem}{_levelSuffix}.ico", $"{stem}.ico", $"{LightIconStem}.ico" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
            if (_iconCache.TryGetValue(path, out var cached)) return cached;
            if (File.Exists(path))
            {
                var icon = new Icon(path);
                _iconCache.Add(path, icon);
                return icon;
            }
        }

        DiagnosticsLog.Write("tray", $"Tray icon asset not found for stem '{stem}{_levelSuffix}'.");
        return null;
    }

    // The app and taskbar modes can differ under Windows' Custom theme.
    private static bool IsTaskbarDarkTheme() => IsDarkTheme("SystemUsesLightTheme");

    private static bool IsDarkTheme(string lightThemeValue)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // Value missing → Windows treats it as light.
            return key?.GetValue(lightThemeValue) is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _uiSettings.ColorValuesChanged -= OnColorValuesChanged;
        // Restore before unhooking, not after: a restore that the system refuses keeps its
        // baseline, and leaving the handler subscribed until it has succeeded is what gives
        // that one more attempt as the process ends. A restore that did succeed leaves no
        // baseline, so the handler's later call is a no-op.
        if (_manageForegroundLock) _foregroundLock.Restore();
        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        _trayIcon.Dispose();
        if (_currentIcon is not null && !_iconCache.ContainsValue(_currentIcon)) _currentIcon.Dispose();
        foreach (var icon in _iconCache.Values) icon.Dispose();
        _iconCache.Clear();
        _ringRenderer.Dispose();
        _currentIcon = null;
    }

    /// <summary>
    /// Re-persists the foreground-lock baseline after settings.json had to be replaced. Once
    /// captured the guard keeps it only in memory, so a replacement silently drops the one
    /// value a later hard kill would need — see
    /// <see cref="ForegroundLockGuard.RepersistBaseline"/>.
    /// </summary>
    public void RepersistForegroundLockBaseline()
    {
        if (_manageForegroundLock) _foregroundLock.RepersistBaseline();
    }
}
