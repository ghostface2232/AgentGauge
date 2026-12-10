using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.LibraryLoader;

namespace Gauge.Services;

internal static unsafe class TrayMenuTheme
{
    private enum PreferredAppMode { ForceDark = 2, ForceLight = 3 }

    // Keep the module loaded for the process lifetime because menu theme state lives there.
    private static readonly HMODULE ThemeModule = LoadThemeModule();

    private static bool? _dark;

    internal static void Apply(bool dark)
    {
        if (ThemeModule == HMODULE.Null || _dark == dark) return;

        // Ordinal 135 had a different signature before Windows 10 version 1903.
        // Resolve both exports before changing the process preference.
        var setMode = PInvoke.GetProcAddress(ThemeModule, (PCSTR)(byte*)135);
        var flushThemes = PInvoke.GetProcAddress(ThemeModule, (PCSTR)(byte*)136);
        if (setMode.Value == 0 || flushThemes.Value == 0) return;

        ((delegate* unmanaged[Stdcall]<PreferredAppMode, PreferredAppMode>)setMode.Value)(
            dark ? PreferredAppMode.ForceDark : PreferredAppMode.ForceLight);
        ((delegate* unmanaged[Stdcall]<void>)flushThemes.Value)();
        _dark = dark;
    }

    private static HMODULE LoadThemeModule()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)) return HMODULE.Null;

        fixed (char* fileName = "uxtheme.dll")
            return PInvoke.LoadLibraryEx(fileName, default, LOAD_LIBRARY_FLAGS.LOAD_LIBRARY_SEARCH_SYSTEM32);
    }
}
