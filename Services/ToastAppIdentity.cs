using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Gauge.Services;

/// <summary>
/// Registers the AUMID an unpackaged app needs before Windows will show its toasts.
/// </summary>
internal static class ToastAppIdentity
{
    private const string AumidRoot = @"Software\Classes\AppUserModelId";
    private const string ClsidRoot = @"Software\Classes\CLSID";
    internal const string IconFileName = "AgentGauge-iOS-Default-1024@1x.png";

    internal readonly record struct Registration(string Aumid, string? IconUri, string? ActivatorCommand);

    internal static string Register()
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The executable path is unavailable.");
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", IconFileName);

        using var root = Registry.CurrentUser.CreateSubKey(AumidRoot);
        var aumid = FindOwn(ReadRegistrations(root), executablePath, iconPath)
            ?? FromExecutablePath(executablePath);

        using var key = root.CreateSubKey(aumid);
        // The toasts carry no actions, so Gauge needs no activator. Left in place, the Toolkit's
        // registration would make a click launch a second Gauge.exe through COM.
        if (key.GetValue("CustomActivator") is string clsid)
        {
            using (var server = Registry.CurrentUser.OpenSubKey($@"{ClsidRoot}\{clsid}\LocalServer32"))
            {
                if (IsCommandFor(server?.GetValue(null) as string, executablePath))
                    Registry.CurrentUser.DeleteSubKeyTree($@"{ClsidRoot}\{clsid}", throwOnMissingSubKey: false);
            }
            key.DeleteValue("CustomActivator", throwOnMissingValue: false);
        }
        key.SetValue("DisplayName", "AgentGauge");
        key.SetValue("IconUri", iconPath);
        return aumid;
    }

    /// <summary>
    /// The AUMID this install already registered, so existing users keep their per-app
    /// notification settings and history: a key written by an earlier Gauge (its IconUri is this
    /// install's icon), or one the CommunityToolkit compat layer wrote before 0.9.2 (its COM
    /// activator launches this exe). The Toolkit took the AUMID from the shell's
    /// IApplicationResolver, which can differ from the exe path, so it is found rather than
    /// re-derived. Paths compare case-insensitively: the same install can be launched under
    /// another spelling.
    /// </summary>
    internal static string? FindOwn(IEnumerable<Registration> registrations, string executablePath, string iconPath)
    {
        string? legacy = null;
        foreach (var registration in registrations)
        {
            if (string.Equals(registration.IconUri, iconPath, StringComparison.OrdinalIgnoreCase))
                return registration.Aumid;
            if (legacy is null && IsCommandFor(registration.ActivatorCommand, executablePath))
                legacy = registration.Aumid;
        }
        return legacy;
    }

    // The Toolkit's rule for an AUMID it derives from a path, used when nothing is registered yet.
    internal static string FromExecutablePath(string executablePath) =>
        executablePath.Length > 129
            ? Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(executablePath)))
            : executablePath.Replace('\\', '/');

    // LocalServer32 holds a command line: "C:\...\Gauge.exe" -ToastActivated.
    internal static bool IsCommandFor(string? command, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var text = command.Trim();
        string program;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return false;
            program = text[1..end];
        }
        else
        {
            var space = text.IndexOf(' ');
            program = space < 0 ? text : text[..space];
        }
        return string.Equals(program, executablePath, StringComparison.OrdinalIgnoreCase);
    }

    private static List<Registration> ReadRegistrations(RegistryKey root)
    {
        var registrations = new List<Registration>();
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(name);
            if (key is null) continue;
            string? command = null;
            if (key.GetValue("CustomActivator") is string clsid)
            {
                using var server = Registry.CurrentUser.OpenSubKey($@"{ClsidRoot}\{clsid}\LocalServer32");
                command = server?.GetValue(null) as string;
            }
            registrations.Add(new Registration(name, key.GetValue("IconUri") as string, command));
        }
        return registrations;
    }
}
