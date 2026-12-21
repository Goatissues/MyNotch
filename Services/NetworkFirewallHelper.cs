using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MyNotch.Services;

/// <summary>
/// Windows Defender Firewall / network profile diagnostic and user-consent helper.
/// Detects missing inbound Allow rules or explicit Block rules across active profiles
/// and resets/adds a clean Private+Public+Domain rule via a standard UAC prompt when requested.
/// </summary>
public static class NetworkFirewallHelper
{
    private const string RuleName = "MyNotch Wi-Fi";
    private const int NetFwActionBlock = 0;
    private const int NetFwActionAllow = 1;
    private const int NetFwRuleDirInbound = 1;
    private const int NetFwProfileDomain = 1;
    private const int NetFwProfilePrivate = 2;
    private const int NetFwProfilePublic = 4;

    private static object? GetComProp(Type type, object obj, string prop, params object[] args) =>
        type.InvokeMember(prop, BindingFlags.GetProperty, null, obj, args);

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        }
        catch
        {
            return path.Trim().Trim('"');
        }
    }

    public static bool IsInboundBlockedForCurrentApp()
    {
        if (!OperatingSystem.IsWindows()) return false;
        object? fw = null;
        try
        {
            Type? fwType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (fwType is null) return false;
            fw = Activator.CreateInstance(fwType);
            if (fw is null) return false;

            int activeProfiles = Convert.ToInt32(GetComProp(fwType, fw, "CurrentProfileTypes") ?? 0);
            if (activeProfiles == 0) return false;

            string? exePath = NormalizePath(Environment.ProcessPath);
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            int profilesNeedingAllow = 0;
            foreach (int prof in new[] { NetFwProfileDomain, NetFwProfilePrivate, NetFwProfilePublic })
            {
                if ((activeProfiles & prof) == 0) continue;
                bool firewallEnabled = true;
                try { firewallEnabled = Convert.ToBoolean(GetComProp(fwType, fw, "FirewallEnabled", prof) ?? true); } catch { }
                if (!firewallEnabled) continue;

                int defaultAction = NetFwActionBlock;
                try { defaultAction = Convert.ToInt32(GetComProp(fwType, fw, "DefaultInboundAction", prof) ?? 0); } catch { }
                if (defaultAction != NetFwActionAllow)
                {
                    profilesNeedingAllow |= prof;
                }
            }

            int allowedProfilesMask = 0;
            int explicitBlockMask = 0;

            if (GetComProp(fwType, fw, "Rules") is IEnumerable rules)
            {
                Type? ruleType = null;
                foreach (object? rule in rules)
                {
                    if (rule is null) continue;
                    ruleType ??= rule.GetType();
                    try
                    {
                        if (!Convert.ToBoolean(GetComProp(ruleType, rule, "Enabled") ?? false)) continue;
                        if (Convert.ToInt32(GetComProp(ruleType, rule, "Direction") ?? 0) != NetFwRuleDirInbound) continue;

                        string? appName = NormalizePath(GetComProp(ruleType, rule, "ApplicationName") as string);
                        if (!string.Equals(appName, exePath, StringComparison.OrdinalIgnoreCase)) continue;

                        int ruleProfiles = Convert.ToInt32(GetComProp(ruleType, rule, "Profiles") ?? 0);
                        int maskedProfiles = ruleProfiles == int.MaxValue ? activeProfiles : (ruleProfiles & activeProfiles);
                        if (maskedProfiles == 0) continue;

                        int action = Convert.ToInt32(GetComProp(ruleType, rule, "Action") ?? 0);
                        if (action == NetFwActionBlock)
                        {
                            explicitBlockMask |= maskedProfiles;
                        }
                        else if (action == NetFwActionAllow)
                        {
                            allowedProfilesMask |= maskedProfiles;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            // Explicit Block rule always overrides Allow rules on the same profile.
            if (explicitBlockMask != 0)
            {
                AppLog.Write("Firewall", $"Explicit inbound Block rule for {exePath} (profiles={explicitBlockMask})");
                return true;
            }

            bool missingAllow = (profilesNeedingAllow & ~allowedProfilesMask) != 0;
            if (missingAllow)
            {
                AppLog.Write("Firewall", $"Missing inbound Allow for {exePath} (active={activeProfiles}, needed={profilesNeedingAllow}, allowed={allowedProfilesMask})");
            }
            return missingAllow;
        }
        catch (Exception ex)
        {
            AppLog.Write("Firewall status check", ex);
            return false;
        }
        finally
        {
            if (fw is not null)
            {
                try { Marshal.FinalReleaseComObject(fw); } catch { }
            }
        }
    }

    public static void AllowCurrentAppViaUacOrOpenSettings(Action? onCompleted = null)
    {
        string? exePath = NormalizePath(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            _ = Task.Run(async () =>
            {
                bool handled = false;
                try
                {
                    string cmdArgs =
                        $"/c netsh advfirewall firewall delete rule name=all program=\"{exePath}\" dir=in >nul 2>&1 & " +
                        $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow profile=private,public,domain protocol=TCP program=\"{exePath}\" enable=yes";

                    using var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = cmdArgs,
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    if (p is not null)
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                        await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                        AppLog.Write("Firewall", $"netsh firewall update exited with code {p.ExitCode} for {exePath}");
                        handled = p.ExitCode == 0;
                    }
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    AppLog.Write("Firewall", "User declined UAC firewall prompt.");
                    handled = true;
                }
                catch (Exception ex)
                {
                    AppLog.Write("Firewall UAC setup", ex);
                    handled = false;
                }

                if (!handled)
                {
                    OpenFirewallOrNetworkSettings();
                }

                onCompleted?.Invoke();
            });
            return;
        }

        OpenFirewallOrNetworkSettings();
        onCompleted?.Invoke();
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
