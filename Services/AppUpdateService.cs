using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kagemusha.Services;

public sealed record AppUpdateInfo(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? InstallerDownloadUrl,
    string? Sha256Url,
    string ReleaseNotes,
    string? InstallerDigest = null);

public static class AppUpdateService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/blender1337/Kagemusha/releases/latest";

    public static string GetCurrentVersion()
    {
        Version? ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver == null || (ver.Major == 1 && ver.Minor == 0 && ver.Build == 0 && ver.Revision == 0))
        {
            return "3.0.0";
        }
        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
    }

    public static async Task<AppUpdateInfo> CheckForUpdateAsync(CancellationToken ct = default)
    {
        string current = GetCurrentVersion();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Kagemusha-VPN/{current}");

        string json = await client.GetStringAsync(LatestReleaseApi, ct);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
        string latest = tag.TrimStart('v', 'V');
        string releaseUrl = root.TryGetProperty("html_url", out var urlEl)
            ? (urlEl.GetString() ?? "https://github.com/blender1337/Kagemusha/releases")
            : "https://github.com/blender1337/Kagemusha/releases";
        string notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty) : string.Empty;

        string? installerUrl = null;
        string? shaUrl = null;
        string? installerDigest = null;

        if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                if (name.Equals("Kagemusha-Setup.exe", StringComparison.OrdinalIgnoreCase))
                {
                    installerUrl = dl;
                    if (asset.TryGetProperty("digest", out var digEl) && digEl.ValueKind == JsonValueKind.String)
                    {
                        installerDigest = digEl.GetString();
                    }
                }
                else if (name.Equals("sha256sum.txt", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = dl;
                }
            }
        }

        bool hasUpdate = false;
        if (Version.TryParse(NormalizeVersionString(latest), out Version? vLatest) &&
            Version.TryParse(NormalizeVersionString(current), out Version? vCurrent))
        {
            hasUpdate = vLatest > vCurrent;
        }
        else if (!string.IsNullOrWhiteSpace(latest) &&
                 !string.Equals(latest, current, StringComparison.OrdinalIgnoreCase))
        {
            hasUpdate = true;
        }

        return new AppUpdateInfo(hasUpdate, current, latest, releaseUrl, installerUrl, shaUrl, notes, installerDigest);
    }

    public static async Task<bool> DownloadAndRunInstallerAsync(
        AppUpdateInfo info,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl))
        {
            Process.Start(new ProcessStartInfo(info.ReleaseUrl) { UseShellExecute = true });
            return false;
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Kagemusha-VPN/{info.CurrentVersion}");

        onStatus?.Invoke(LocalizationService.Pick(
            $"Скачивание Kagemusha-Setup.exe ({info.LatestVersion})...",
            $"Downloading Kagemusha-Setup.exe ({info.LatestVersion})..."));

        byte[] exeBytes = await client.GetByteArrayAsync(info.InstallerDownloadUrl, ct);

        string? shaText = !string.IsNullOrWhiteSpace(info.Sha256Url)
            ? await client.GetStringAsync(info.Sha256Url, ct)
            : null;

        if (!CoreUpdateService.VerifySha256(exeBytes, info.InstallerDigest, shaText, "Kagemusha-Setup.exe"))
        {
            throw new InvalidOperationException(LocalizationService.Pick(
                "Ошибка проверки SHA-256 файла Kagemusha-Setup.exe. Обновление отменено.",
                "SHA-256 verification failed for Kagemusha-Setup.exe. Update cancelled."));
        }

        string tempExe = Path.Combine(Path.GetTempPath(), $"Kagemusha-Setup-{info.LatestVersion}.exe");
        await File.WriteAllBytesAsync(tempExe, exeBytes, ct);

        Process.Start(new ProcessStartInfo(tempExe)
        {
            UseShellExecute = true
        });
        return true;
    }

    private static string NormalizeVersionString(string raw)
    {
        string clean = raw.Split('-', '+')[0].Trim();
        return clean;
    }
}
