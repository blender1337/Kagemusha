using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kagemusha.Services;

public static class CoreUpdateService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/SagerNet/sing-box/releases/latest";

    public static async Task<string?> GetLocalVersionAsync(string singBoxPath)
    {
        if (!File.Exists(singBoxPath))
        {
            return null;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = singBoxPath,
                Arguments = "version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            string output = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();

            foreach (string line in output.Split('\n'))
            {
                if (line.Contains("sing-box version", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3)
                    {
                        return parts[2].Trim();
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    public static async Task<(bool Updated, string Message)> UpdateSingBoxAsync(
        string singBoxPath,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Kagemusha-VPN/1.0");

        onStatus?.Invoke("Проверка последнего релиза sing-box на GitHub...");
        string json = await client.GetStringAsync(LatestReleaseApi, ct);
        using JsonDocument doc = JsonDocument.Parse(json);

        string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;
        string remoteVersion = tag.TrimStart('v', 'V');
        string? localVersion = await GetLocalVersionAsync(singBoxPath);

        if (!string.IsNullOrWhiteSpace(localVersion) &&
            string.Equals(localVersion, remoteVersion, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"У вас уже установлена актуальная версия sing-box {localVersion}.");
        }

        string? zipUrl = null;
        string? zipName = null;
        string? zipDigest = null;
        string? shaUrl = null;

        if (doc.RootElement.TryGetProperty("assets", out JsonElement assets))
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? string.Empty;
                string url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
                if (name.EndsWith("windows-amd64.zip", StringComparison.OrdinalIgnoreCase))
                {
                    zipUrl = url;
                    zipName = name;
                    if (asset.TryGetProperty("digest", out JsonElement digestEl) && digestEl.ValueKind == JsonValueKind.String)
                    {
                        zipDigest = digestEl.GetString();
                    }
                }
                else if (name.EndsWith("windows-amd64.zip.sha256", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("sha256sum.txt", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = url;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(zipUrl) || string.IsNullOrWhiteSpace(zipName))
        {
            return (false, "Не найден windows-amd64.zip в последнем релизе sing-box.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"kagemusha_core_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string zipPath = Path.Combine(tempDir, zipName);
            onStatus?.Invoke($"Скачивание sing-box {remoteVersion}...");
            byte[] zipBytes = await client.GetByteArrayAsync(zipUrl, ct);
            await File.WriteAllBytesAsync(zipPath, zipBytes, ct);

            string? shaText = null;
            if (!string.IsNullOrWhiteSpace(shaUrl))
            {
                try
                {
                    shaText = await client.GetStringAsync(shaUrl, ct);
                }
                catch
                {
                    if (string.IsNullOrWhiteSpace(zipDigest))
                    {
                        return (false, "Не удалось скачать файл контрольных сумм SHA-256 sing-box. Обновление отменено.");
                    }
                }
            }

            if (!VerifySha256(zipBytes, zipDigest, shaText, zipName))
            {
                return (false, "Ошибка проверки SHA-256 архива sing-box. Обновление отменено.");
            }

            onStatus?.Invoke("Распаковка sing-box.exe...");
            ZipFile.ExtractToDirectory(zipPath, tempDir, overwriteFiles: true);
            string? extractedExe = Directory.GetFiles(tempDir, "sing-box.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(extractedExe) || !File.Exists(extractedExe))
            {
                return (false, "В архиве не найден sing-box.exe.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(singBoxPath)!);
            File.Copy(extractedExe, singBoxPath, overwrite: true);
            return (true, $"Ядро sing-box обновлено до версии {remoteVersion} (было: {localVersion ?? "неизвестно"}).");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    internal static bool VerifySha256(byte[] data, string? assetDigest, string? shaText, string expectedFileName)
    {
        string actualHash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(assetDigest) &&
            assetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string expected = assetDigest["sha256:".Length..].Trim();
            if (!IsHexSha256(expected) || !string.Equals(actualHash, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(shaText))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(shaText))
        {
            return false;
        }

        string[] lines = shaText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            string[] tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 1 && lines.Length == 1 && IsHexSha256(tokens[0]))
            {
                return string.Equals(actualHash, tokens[0], StringComparison.OrdinalIgnoreCase);
            }

            if (tokens.Length >= 2 && IsHexSha256(tokens[0]))
            {
                string fileToken = tokens[^1].TrimStart('*');
                if (string.Equals(Path.GetFileName(fileToken), expectedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Equals(actualHash, tokens[0], StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return false;
    }

    private static bool IsHexSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);
}
