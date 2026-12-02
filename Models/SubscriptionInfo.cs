using System.Globalization;
using System.Text.Json.Serialization;
using Kagemusha.Services;

namespace Kagemusha.Models;

public sealed class SubscriptionInfo
{
    public string ProfileTitle { get; set; } = string.Empty;
    public long UploadBytes { get; set; }
    public long DownloadBytes { get; set; }
    public long TotalBytes { get; set; }
    public long? ExpireUnix { get; set; }
    public DateTime? LastUpdatedUtc { get; set; }

    [JsonIgnore]
    public bool HasData => TotalBytes > 0 || UploadBytes > 0 || DownloadBytes > 0 || ExpireUnix.HasValue;

    [JsonIgnore]
    public long UsedBytes => Math.Max(0, UploadBytes) + Math.Max(0, DownloadBytes);

    [JsonIgnore]
    public double UsagePercent
    {
        get
        {
            if (TotalBytes <= 0)
            {
                return 0;
            }

            return Math.Clamp(UsedBytes * 100.0 / TotalBytes, 0, 100);
        }
    }

    [JsonIgnore]
    public string UsageSummary
    {
        get
        {
            string used = FormatBytes(UsedBytes);
            string total = TotalBytes > 0 ? FormatBytes(TotalBytes) : LocalizationService.Pick("Безлимит", "Unlimited");
            return $"{used} / {total}";
        }
    }

    [JsonIgnore]
    public string ExpireSummary
    {
        get
        {
            if (!ExpireUnix.HasValue || ExpireUnix.Value <= 0)
            {
                return LocalizationService.Pick("Бессрочно", "No expiry");
            }

            DateTime local = DateTimeOffset.FromUnixTimeSeconds(ExpireUnix.Value).LocalDateTime;
            return $"{LocalizationService.Pick("До", "Until")} {local.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}";
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} {LocalizationService.Pick("Б", "B")}";
        }

        double kb = bytes / 1024.0;
        if (kb < 1024)
        {
            return $"{kb:F1} {LocalizationService.Pick("КБ", "KB")}";
        }

        double mb = kb / 1024.0;
        if (mb < 1024)
        {
            return $"{mb:F1} {LocalizationService.Pick("МБ", "MB")}";
        }

        double gb = mb / 1024.0;
        return $"{gb:F2} {LocalizationService.Pick("ГБ", "GB")}";
    }
}
