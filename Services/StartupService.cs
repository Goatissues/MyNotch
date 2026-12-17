using Microsoft.Win32;

namespace MyNotch.Services;

/// <summary>
/// Manages Windows startup registration under HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MyNotch";

    public static void Apply(bool launchOnStartup)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (!launchOnStartup)
            {
                if (key.GetValue(ValueName) is not null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
                return;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return;
            }

            key.SetValue(ValueName, $"\"{exePath}\"");
        }
        catch (Exception ex)
        {
            AppLog.Write("Apply Windows startup setting", ex);
        }
    }
}
