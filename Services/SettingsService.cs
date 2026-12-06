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

    private readonly object _ioLock = new();

    public string DataDirectory { get; }
    public string SettingsFilePath { get; }
    public string SettingsBackupPath { get; }
    public string GeneratedConfigPath { get; }
    public string CacheDbPath { get; }

    public SettingsService()
        : this(Path.Combine(AppContext.BaseDirectory, "data"))
    {
    }

    public SettingsService(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        SettingsFilePath = Path.Combine(DataDirectory, "settings.json");
        SettingsBackupPath = Path.Combine(DataDirectory, "settings.json.bak");
        GeneratedConfigPath = Path.Combine(DataDirectory, "config.json");
        CacheDbPath = Path.Combine(DataDirectory, "cache.db");
    }

    public AppSettings Load()
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(DataDirectory);

            AppSettings? loaded = TryReadSettingsFile(SettingsFilePath)
                ?? TryReadSettingsFile(SettingsBackupPath);

            if (loaded != null)
            {
                TransformSecrets(loaded, protect: false);
                return loaded;
            }

            var settings = new AppSettings();
            Save(settings);
            return settings;
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(DataDirectory);

            string rawJson = JsonSerializer.Serialize(settings, JsonOptions);
            AppSettings clone = JsonSerializer.Deserialize<AppSettings>(rawJson, JsonOptions) ?? new AppSettings();
            TransformSecrets(clone, protect: true);

            string protectedJson = JsonSerializer.Serialize(clone, JsonOptions);
            string tempPath = SettingsFilePath + ".tmp";

            File.WriteAllText(tempPath, protectedJson);
            if (File.Exists(SettingsFilePath))
            {
                File.Copy(SettingsFilePath, SettingsBackupPath, overwrite: true);
            }
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
    }

    private static AppSettings? TryReadSettingsFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void TransformSecrets(AppSettings settings, bool protect)
    {
        Func<string?, string> transform = protect ? SecretProtector.Protect : SecretProtector.Unprotect;

        settings.SubscriptionUrl = transform(settings.SubscriptionUrl);
        settings.WarpPrivateKey = transform(settings.WarpPrivateKey);

        foreach (SubscriptionProvider provider in settings.Providers)
        {
            provider.Url = transform(provider.Url);
        }

        foreach (VlessNode node in settings.Nodes)
        {
            node.Uuid = transform(node.Uuid);
            node.Password = transform(node.Password);
            node.PrivateKey = transform(node.PrivateKey);
            node.ObfsPassword = transform(node.ObfsPassword);
        }
    }
}
