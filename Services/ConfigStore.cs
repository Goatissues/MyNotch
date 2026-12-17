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
            bool hasConfigVersion = json.Contains("\"ConfigVersion\"", StringComparison.Ordinal);
            bool hasOnboardingFlag = json.Contains("\"HasCompletedOnboarding\"", StringComparison.Ordinal);
            json = MigrateLegacyEnumNames(json);
            var config = JsonSerializer.Deserialize<NotchConfig>(json, JsonOptions) ?? new NotchConfig();
            if (!hasConfigVersion)
            {
                config.ConfigVersion = 1;
            }
            if (!hasOnboardingFlag)
            {
                // Preserve seamless launch for already-configured installs while new installs trigger onboarding
                config.HasCompletedOnboarding = true;
                Save(config);
            }
            bool migrated = config.MigrateIfNeeded();
            config.Normalize();
            if (migrated)
            {
                Save(config);
            }
            return config;
        }
        catch (Exception ex)
        {
            AppLog.Write("Load configuration", ex);
            return new NotchConfig();
        }
    }

    private static string MigrateLegacyEnumNames(string json) =>
        json.Replace("\"LiquidGlass\"", "\"Glass\"", StringComparison.Ordinal)
            .Replace("\"PureBlack\"", "\"Black\"", StringComparison.Ordinal)
            .Replace("\"Obsidian\"", "\"Graphite\"", StringComparison.Ordinal)
            .Replace("\"RoundedBars\"", "\"Bars\"", StringComparison.Ordinal)
            .Replace("\"PixelDots\"", "\"Pixels\"", StringComparison.Ordinal)
            .Replace("\"Wavy\"", "\"Wave\"", StringComparison.Ordinal)
            .Replace("\"Standard\"", "\"Simple\"", StringComparison.Ordinal)
            .Replace("\"Glow\"", "\"Comet\"", StringComparison.Ordinal);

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
