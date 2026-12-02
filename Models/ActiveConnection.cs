using System.Windows.Media;

namespace Kagemusha.Models;

public sealed class ActiveConnection
{
    public string Id { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessPath { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public string Network { get; set; } = "tcp";
    public string Rule { get; set; } = string.Empty;
    public string Outbound { get; set; } = "direct";
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public ImageSource? Icon { get; set; }

    public bool IsProxy => Outbound.Equals("proxy", StringComparison.OrdinalIgnoreCase);

    public string OutboundLabel => IsProxy ? "PROXY" : Outbound.ToUpperInvariant();

    public string OutboundColorHex => IsProxy ? "#34D399" : "#38BDF8";

    public string TargetDisplay => string.IsNullOrWhiteSpace(Host) ? Destination : Host;

    public string ProcessDisplay => string.IsNullOrWhiteSpace(ProcessName) ? "system" : ProcessName;

    public string TrafficDisplay =>
        $"↓ {SubscriptionInfo.FormatBytes(DownloadBytes)}  ↑ {SubscriptionInfo.FormatBytes(UploadBytes)}";
}
