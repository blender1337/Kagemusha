using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Kagemusha.Services;

namespace Kagemusha.Models;

public sealed class VlessNode : INotifyPropertyChanged
{
    private int? _pingMs;

    public string Protocol { get; set; } = "vless";
    public string ProviderId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; } = 443;
    public string Uuid { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public int AlterId { get; set; }
    public string Obfs { get; set; } = string.Empty;
    public string ObfsPassword { get; set; } = string.Empty;
    public string CongestionControl { get; set; } = "bbr";
    public string PrivateKey { get; set; } = string.Empty;
    public string LocalAddress { get; set; } = "10.0.0.2/32";
    public string Reserved { get; set; } = string.Empty;
    public int Mtu { get; set; } = 1280;
    public bool HasAmneziaWgParams { get; set; }
    public string Flow { get; set; } = string.Empty;
    public string Network { get; set; } = "tcp";
    public string Security { get; set; } = "none";
    public string Sni { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = "chrome";
    public string PublicKey { get; set; } = string.Empty;
    public string ShortId { get; set; } = string.Empty;
    public string SpiderX { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public List<string> Alpn { get; set; } = new();
    public bool AllowInsecure { get; set; }
    public string PacketEncoding { get; set; } = "xudp";
    public bool IsManual { get; set; }

    private bool _isFavorite;
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value)
            {
                return;
            }

            _isFavorite = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StarLabel));
            OnPropertyChanged(nameof(StarColorHex));
        }
    }

    [JsonIgnore]
    public string StarLabel => _isFavorite ? "★" : "☆";

    [JsonIgnore]
    public string StarColorHex => _isFavorite ? "#FBC531" : "#475569";

    [JsonIgnore]
    public int? PingMs
    {
        get => _pingMs;
        set
        {
            if (_pingMs == value)
            {
                return;
            }

            _pingMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PingLabel));
            OnPropertyChanged(nameof(PingColorHex));
        }
    }

    [JsonIgnore]
    public string PingLabel => _pingMs switch
    {
        null => "—",
        < 0 => "Таймаут",
        _ => $"{_pingMs} мс"
    };

    [JsonIgnore]
    public string PingColorHex => _pingMs switch
    {
        null => "#94A3B8",
        < 0 => "#FF4757",
        < 100 => "#34D399",
        <= 250 => "#FBC531",
        _ => "#FF4757"
    };

    [JsonIgnore]
    public string MetaBadge
    {
        get
        {
            string proto = string.IsNullOrWhiteSpace(Protocol) ? "VLESS" : Protocol.ToUpperInvariant();
            return proto == "WIREGUARD"
                ? (HasAmneziaWgParams ? "AWG/WG" : "WG")
                : $"{proto} • {Security.ToUpperInvariant()} • {Network.ToUpperInvariant()}";
        }
    }

    [JsonIgnore]
    public string EndpointLabel => $"{Server}:{Port}";

    [JsonIgnore]
    public string CountryCode => FlagIconService.ExtractCountryCode(Name);

    [JsonIgnore]
    public ImageSource FlagIcon => FlagIconService.GetFlagIcon(CountryCode);

    public void NotifyFlagUpdated() => OnPropertyChanged(nameof(FlagIcon));

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            string cleaned = FlagIconService.CleanNodeName(Name);
            return string.IsNullOrWhiteSpace(cleaned) ? Server : cleaned;
        }
    }

    [JsonIgnore]
    public string DisplayLabel => $"{DisplayName} [{Server}:{Port} | {Security}/{Network}]";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
