using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Persists NotchConfig to %AppData%\MyNotch\config.json.
/// </summary>
public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "config.json");

    public static NotchConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return new NotchConfig();
            }

            string json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<NotchConfig>(json, JsonOptions) ?? new NotchConfig();
            config.Normalize();
            return config;
        }
        catch (Exception ex)
        {
            AppLog.Write("Load configuration", ex);
            return new NotchConfig();
        }
    }

    public static void Save(NotchConfig config)
    {
        string? dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var normalized = config.Clone();
        normalized.Normalize();
        string json = JsonSerializer.Serialize(normalized, JsonOptions);
        string tempPath = ConfigPath + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ConfigPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
