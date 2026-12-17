using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyNotch.Services;

/// <summary>
/// Read-only Windows Defender Firewall / network profile diagnostic helper.
/// Detects when the active network profile is Public and inbound traffic to the
/// current executable is blocked without attempting to alter OS security policy.
/// </summary>
public static class NetworkFirewallHelper
{
    private const int NetFwActionBlock = 0;
    private const int NetFwRuleDirInbound = 1;
    private const int NetFwProfilePublic = 4;

    public static bool IsInboundBlockedForCurrentApp()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            Type? fwType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (fwType is null) return false;
            dynamic? fw = Activator.CreateInstance(fwType);
            if (fw is null) return false;

            int activeProfiles = (int)fw.CurrentProfileTypes;
            if ((activeProfiles & NetFwProfilePublic) == 0 && activeProfiles != 0)
            {
                return false;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            bool blocked = false;
            foreach (dynamic rule in fw.Rules)
            {
                try
                {
                    if (!(bool)rule.Enabled) continue;
                    if ((int)rule.Direction != NetFwRuleDirInbound) continue;
                    string? appName = rule.ApplicationName as string;
                    if (string.IsNullOrWhiteSpace(appName) ||
                        !string.Equals(appName, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int ruleProfiles = (int)rule.Profiles;
                    if ((ruleProfiles & activeProfiles) == 0 && ruleProfiles != int.MaxValue)
                    {
                        continue;
                    }

                    if ((int)rule.Action == NetFwActionBlock)
                    {
                        blocked = true;
                        break;
                    }
                }
                catch
                {
                }
            }

            try { Marshal.FinalReleaseComObject(fw); } catch { }
            return blocked;
        }
        catch
        {
            return false;
        }
    }

    public static void OpenFirewallOrNetworkSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "control.exe",
                Arguments = "/name Microsoft.WindowsDefenderFirewall /page pageApps",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "ms-settings:network",
                    UseShellExecute = true
                });
            }
            catch
            {
            }
        }
    }
}
