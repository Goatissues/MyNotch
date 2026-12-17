using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyNotch.Services;

/// <summary>
/// Release-mode runtime anti-analysis guard against casual debugging, CLR profiling, and startup hook injection.
/// </summary>
internal static class RuntimeShield
{
    public static void EnforceReleaseGuards()
    {
#if !DEBUG
        try
        {
            if (Debugger.IsAttached || IsDebuggerPresent())
            {
                Environment.FailFast(string.Empty);
            }

            if (CheckRemoteDebuggerPresent(Process.GetCurrentProcess().Handle, out bool remote) && remote)
            {
                Environment.FailFast(string.Empty);
            }

            if (HasAnalysisEnvironmentVariables() || HasAnalysisAssembliesLoaded())
            {
                Environment.FailFast(string.Empty);
            }
        }
        catch
        {
        }
#endif
    }

    private static bool HasAnalysisAssembliesLoaded()
    {
        try
        {
            foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string? name = asm.GetName().Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (name.Contains("Harmony", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("MonoMod", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("dnSpy", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("BepInEx", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool HasAnalysisEnvironmentVariables()
    {
        string?[] suspicious =
        [
            Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING"),
            Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING"),
            Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS"),
            Environment.GetEnvironmentVariable("COMPLUS_ProfAPI_ProfilerCompatibilitySetting")
        ];
        return suspicious.Any(v => !string.IsNullOrWhiteSpace(v) && v != "0");
    }

    [DllImport("kernel32.dll")]
    private static extern bool IsDebuggerPresent();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CheckRemoteDebuggerPresent(nint hProcess, out bool isDebuggerPresent);
}
