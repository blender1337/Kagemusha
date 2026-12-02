using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Kagemusha.Services;

public static partial class RuleSetService
{
    private static readonly HttpClient SharedClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static string NormalizeTag(string raw) =>
        InvalidTagChars().Replace(raw.Trim().ToLowerInvariant(), "-");

    public static async Task<Dictionary<string, string>> EnsureRuleSetsDownloadedAsync(
        string dataDir,
        IEnumerable<string> geositeNames,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        string rulesetDir = Path.Combine(dataDir, "rulesets");
        Directory.CreateDirectory(rulesetDir);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawName in geositeNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            string name = NormalizeTag(rawName);
            if (result.ContainsKey(name))
            {
                continue;
            }

            string localPath = Path.Combine(rulesetDir, $"geosite-{name}.srs");
            if (File.Exists(localPath) && new FileInfo(localPath).Length >= 64)
            {
                result[name] = localPath;
                continue;
            }

            string url = $"https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-{name}.srs";
            try
            {
                log?.Invoke($"[Kagemusha] Загрузка rule-set geosite-{name}.srs...");
                byte[] bytes = await SharedClient.GetByteArrayAsync(url, cancellationToken);
                if (bytes.Length >= 64)
                {
                    await File.WriteAllBytesAsync(localPath, bytes, cancellationToken);
                    result[name] = localPath;
                    log?.Invoke($"[Kagemusha] Кэширован rule-set geosite-{name}.srs ({bytes.Length} байт).");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke($"[WARN] Не удалось заранее скачать geosite-{name}.srs: {ex.Message}");
            }
        }

        return result;
    }

    [GeneratedRegex("[^a-z0-9_-]")]
    private static partial Regex InvalidTagChars();
}
