using System.IO;

namespace MyNotch.Services;

public static class AppLog
{
    private static readonly object Sync = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyNotch",
        "logs",
        "app.log");

    public static void Write(string context, Exception exception) => Write(context, exception.ToString());

    public static void Write(string context, int errorCode) => Write(context, $"Win32 error {errorCode}.");

    private static void Write(string context, string details)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} [{context}] {details}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never interrupt UI or native callbacks.
        }
    }
}
