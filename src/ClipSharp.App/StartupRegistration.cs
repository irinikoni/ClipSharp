using ClipSharp.Core.Diagnostics;
using Microsoft.Win32;

namespace ClipSharp.App;

/// <summary>
/// Manages the per-user HKCU Run entry so ClipSharp can launch on login in headless
/// --background mode (no WebView2 until opened). No admin rights required.
/// </summary>
internal static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClipSharp";

    internal static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key == null) return;

            if (!enabled)
            {
                if (key.GetValue(ValueName) != null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                    AppLog.Info("Removed ClipSharp Run-on-boot entry.");
                }
                return;
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return;
            var desired = $"\"{exePath}\" --background";
            var existing = key.GetValue(ValueName) as string;
            if (!string.Equals(existing, desired, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, desired, RegistryValueKind.String);
                AppLog.Info($"Updated ClipSharp Run-on-boot entry: {desired}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Startup registration update failed: {ex.Message}");
        }
    }
}
