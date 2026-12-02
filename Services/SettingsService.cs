using System.IO;
using System.Text.Json;
using Kagemusha.Models;

namespace Kagemusha.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string DataDirectory { get; }
    public string SettingsFilePath { get; }
    public string GeneratedConfigPath { get; }
    public string CacheDbPath { get; }

    public SettingsService()
    {
        DataDirectory = Path.Combine(AppContext.BaseDirectory, "data");
        SettingsFilePath = Path.Combine(DataDirectory, "settings.json");
        GeneratedConfigPath = Path.Combine(DataDirectory, "config.json");
        CacheDbPath = Path.Combine(DataDirectory, "cache.db");
    }

    public AppSettings Load()
    {
        Directory.CreateDirectory(DataDirectory);

        if (File.Exists(SettingsFilePath))
        {
            try
            {
                string json = File.ReadAllText(SettingsFilePath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    return loaded;
                }
            }
            catch
            {
                // Fall back to fresh defaults if settings.json is corrupted.
            }
        }

        var settings = new AppSettings();
        Save(settings);
        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(DataDirectory);
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(SettingsFilePath, json);
    }
}
