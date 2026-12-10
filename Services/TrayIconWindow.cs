using System.ComponentModel;
using System.Runtime.InteropServices;
using Gauge.Localization;
using Gauge.Models;
using Microsoft.UI.Dispatching;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Gauge.Services;

/// <summary>Owns the HWND, shell registration and native menu on the WinUI thread.</summary>
internal sealed unsafe class TrayIconWindow : IDisposable
{
    // The Shell identifies an icon by (HWND, uID), so demo instances have their own entry.
    private const ushort IconId = 1;
    private const uint CallbackMessage = PInvoke.WM_APP + 1;
    private const ushort NinKeySelect = 0x0401; // NIN_SELECT | NINF_KEY

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly string _className = $"Gauge.Tray.{Guid.NewGuid():N}";
    private readonly HINSTANCE _instance = (HINSTANCE)PInvoke.GetModuleHandle(default(PCWSTR));
    private readonly uint _taskbarCreated = PInvoke.RegisterWindowMessage("TaskbarCreated");
    private readonly WNDPROC _windowProc;
    private HWND _hwnd;
    private HICON _icon;
    private string _toolTip = "AgentGauge";
    private bool _registered;
    private bool _menuOpen;
    private bool _disposed;

    internal enum MenuCommand : uint { None, Thresholds, Resets, StartOnBoot, Exit }

    internal event Action? Selected;
    internal event Action<int, int>? ContextMenuRequested;
    internal event Action? TaskbarRecreated;

    internal TrayIconWindow(nint icon)
    {
        _windowProc = WindowProc;
        fixed (char* className = _className)
        {
            var windowClass = new WNDCLASSW
            {
                hInstance = _instance,
                lpszClassName = className,
                lpfnWndProc = _windowProc,
            };
            if (PInvoke.RegisterClass(in windowClass) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            // A hidden top-level window receives the TaskbarCreated broadcast.
            _hwnd = PInvoke.CreateWindowEx(0, className, null, 0, 0, 0, 0, 0,
                default, default, _instance, null);
            if (_hwnd == HWND.Null)
            {
                var error = Marshal.GetLastPInvokeError();
                PInvoke.UnregisterClass(className, _instance);
                throw new Win32Exception(error);
            }
        }

        _icon = new HICON(icon);
        AddIcon(_icon);
    }

    private NOTIFYICONDATAW IconData(NOTIFY_ICON_DATA_FLAGS flags = 0) => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _hwnd,
        uID = IconId,
        uFlags = flags,
    };

    private bool AddIcon(HICON icon)
    {
        var data = IconData(NOTIFY_ICON_DATA_FLAGS.NIF_ICON | NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE
            | NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP);
        data.hIcon = icon;
        data.uCallbackMessage = CallbackMessage;
        _toolTip.AsSpan().CopyTo(data.szTip.AsSpan());
        // TaskbarCreated can also be broadcast for a primary-display DPI change,
        // when the existing registration may still be present.
        _registered = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, &data)
            || (_registered && PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, &data));
        if (_registered)
        {
            data.Anonymous.uVersion = PInvoke.NOTIFYICON_VERSION_4;
            if (PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_SETVERSION, &data))
                return true;

            PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, &data);
            _registered = false;
        }

        DiagnosticsLog.Write("tray", "Could not register the version 4 notification icon.");
        return false;
    }

    internal bool SetIcon(nint handle)
    {
        if (_disposed) return false;

        var icon = new HICON(handle);
        var data = IconData(NOTIFY_ICON_DATA_FLAGS.NIF_ICON);
        data.hIcon = icon;
        var updated = _registered
            ? (bool)PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, &data)
            : AddIcon(icon);
        if (updated) _icon = icon;
        return updated;
    }

    internal void SetToolTip(string text)
    {
        _toolTip = text;
        if (!_registered) return;

        var data = IconData(NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP);
        text.AsSpan().CopyTo(data.szTip.AsSpan());
        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, &data);
    }

    private LRESULT WindowProc(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam)
    {
        if (_taskbarCreated != 0 && message == _taskbarCreated && !_disposed)
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed) return;
                AddIcon(_icon);
                TaskbarRecreated?.Invoke();
            });
            return default;
        }

        // In version 4, lParam packs the event and icon ID and wParam packs signed coordinates.
        if (message == CallbackMessage && !_disposed && ((uint)lParam.Value >> 16) == IconId)
        {
            switch ((uint)lParam.Value & 0xffff)
            {
                case PInvoke.WM_LBUTTONUP:
                case NinKeySelect:
                    _dispatcher.TryEnqueue(() => { if (!_disposed) Selected?.Invoke(); });
                    break;
                case PInvoke.WM_CONTEXTMENU:
                    int x = (short)wParam.Value;
                    int y = (short)(wParam.Value >> 16);
                    if (x == -1 && y == -1 && PInvoke.GetCursorPos(out var cursor))
                        (x, y) = (cursor.X, cursor.Y);
                    _dispatcher.TryEnqueue(() => { if (!_disposed) ContextMenuRequested?.Invoke(x, y); });
                    break;
            }
            return default;
        }

        return PInvoke.DefWindowProc(hwnd, message, wParam, lParam);
    }

    internal MenuCommand ShowMenu(int x, int y, NotificationPreferences notifications, bool startOnBoot)
    {
        if (_disposed || _menuOpen) return MenuCommand.None;

        var menu = PInvoke.CreatePopupMenu();
        if (menu == HMENU.Null) return MenuCommand.None;

        _menuOpen = true;
        try
        {
            if (!AppendItem(menu, MenuCommand.Thresholds, "Settings_NotifyThresholds", notifications.Thresholds)
                || !AppendItem(menu, MenuCommand.Resets, "Settings_NotifyResets", notifications.Resets)
                || !PInvoke.AppendMenu(menu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default(PCWSTR))
                || !AppendItem(menu, MenuCommand.StartOnBoot, "Tray_StartOnBoot", startOnBoot)
                || !PInvoke.AppendMenu(menu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default(PCWSTR))
                || !AppendItem(menu, MenuCommand.Exit, "Tray_Exit"))
                return MenuCommand.None;

            // Shell tray menus must have a foreground owner for outside-click dismissal.
            PInvoke.SetForegroundWindow(_hwnd);
            var command = PInvoke.TrackPopupMenuEx(menu,
                (uint)(TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON
                    | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY),
                x, y, _hwnd, null);
            PInvoke.PostMessage(_hwnd, PInvoke.WM_NULL, default, default);
            return _disposed ? MenuCommand.None : (MenuCommand)command.Value;
        }
        finally
        {
            PInvoke.DestroyMenu(menu);
            _menuOpen = false;
            if (_disposed) DestroyWindow();
        }
    }

    private static bool AppendItem(HMENU menu, MenuCommand command, string key, bool isChecked = false)
    {
        var flags = MENU_ITEM_FLAGS.MF_STRING | (isChecked ? MENU_ITEM_FLAGS.MF_CHECKED : 0);
        fixed (char* label = Loc.Get(key))
            return PInvoke.AppendMenu(menu, flags, (nuint)command, label);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_registered)
        {
            var data = IconData();
            PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, &data);
        }
        if (_menuOpen) PInvoke.EndMenu();
        else DestroyWindow();
    }

    private void DestroyWindow()
    {
        PInvoke.DestroyWindow(_hwnd);
        fixed (char* className = _className)
            PInvoke.UnregisterClass(className, _instance);
        GC.KeepAlive(_windowProc);
    }
}
