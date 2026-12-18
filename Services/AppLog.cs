using System.Diagnostics;
using System.IO;

namespace MyNotch.Services;

public static class AppLog
{
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly object Sync = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyNotch",
        "logs",
        "app.log");

    public static void Write(string context, Exception exception) => Write(context, Describe(exception));

    public static void Write(string context, int errorCode) => Write(context, $"Win32 error {errorCode}.");

    // Exception messages can contain file paths, URLs or other user data, so only the type and method names are kept.
    private static string Describe(Exception exception)
    {
        var names = new List<string>();
        foreach (StackFrame frame in new StackTrace(exception, false).GetFrames() ?? Array.Empty<StackFrame>())
        {
            if (names.Count >= 6) break;
            names.Add(frame.GetMethod()?.Name ?? "?");
        }
        return $"{exception.GetType().FullName} hresult=0x{exception.HResult:X8} at {string.Join(" < ", names)}";
    }

    private static void Write(string context, string details)
    {
        try
        {
            lock (Sync)
            {
                string? dir = Path.GetDirectoryName(LogPath);
                if (dir is null) return;
                Directory.CreateDirectory(dir);
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    info.Delete();
                }
                File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} [{context}] {details}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never interrupt UI or native callbacks.
        }
    }
}
