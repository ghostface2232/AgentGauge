using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Gauge.Services;

internal static class ToastAppIdentity
{
    internal static string Register()
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The executable path is unavailable.");
        var aumid = FromExecutablePath(executablePath);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AgentGauge-iOS-Default-1024@1x.png");

        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{aumid}");
        key.DeleteValue("CustomActivator", throwOnMissingValue: false);
        key.SetValue("DisplayName", "AgentGauge");
        key.SetValue("IconUri", iconPath);
        return aumid;
    }

    // Preserve the notification identity of existing installs. Keep the uninstaller in sync.
    internal static string FromExecutablePath(string executablePath) =>
        executablePath.Length > 129
            ? Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(executablePath)))
            : executablePath.Replace('\\', '/');
}
