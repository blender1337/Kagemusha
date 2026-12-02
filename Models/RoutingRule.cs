using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Kagemusha.Services;

namespace Kagemusha.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuleType
{
    ProcessName,
    DomainSuffix,
    DomainKeyword,
    Geosite,
    IpCidr
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuleAction
{
    Proxy,
    Direct,
    Block
}

public sealed class RoutingRule : INotifyPropertyChanged
{
    private bool _enabled = true;
    private RuleType _type = RuleType.ProcessName;
    private string _value = string.Empty;
    private string _displayName = string.Empty;
    private RuleAction _action = RuleAction.Proxy;
    private ImageSource? _icon;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            _enabled = value;
            OnPropertyChanged();
        }
    }

    public RuleType Type
    {
        get => _type;
        set
        {
            if (_type == value)
            {
                return;
            }

            _type = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TypeBadge));
            OnPropertyChanged(nameof(TypeLabel));
            OnPropertyChanged(nameof(TypeBadgeColorHex));
            OnPropertyChanged(nameof(HasProcessIcon));
            OnPropertyChanged(nameof(FriendlyTitle));
            OnPropertyChanged(nameof(FriendlySubtitle));
        }
    }

    public string Value
    {
        get => _value;
        set
        {
            if (_value == value)
            {
                return;
            }

            _value = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FriendlyTitle));
            OnPropertyChanged(nameof(FriendlySubtitle));
        }
    }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (_displayName == value)
            {
                return;
            }

            _displayName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FriendlyTitle));
        }
    }

    public RuleAction Action
    {
        get => _action;
        set
        {
            if (_action == value)
            {
                return;
            }

            _action = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActionColorHex));
            OnPropertyChanged(nameof(ActionLabel));
            OnPropertyChanged(nameof(FriendlyActionLabel));
        }
    }

    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value))
            {
                return;
            }

            _icon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasProcessIcon));
        }
    }

    [JsonIgnore]
    public bool HasProcessIcon => Type == RuleType.ProcessName && _icon != null;

    [JsonIgnore]
    public string FriendlyTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName))
            {
                return DisplayName.Trim();
            }

            if (Type == RuleType.ProcessName && !string.IsNullOrWhiteSpace(Value))
            {
                string withoutExt = Path.GetFileNameWithoutExtension(Value.Trim());
                return string.IsNullOrWhiteSpace(withoutExt) ? Value : withoutExt;
            }

            return Value;
        }
    }

    [JsonIgnore]
    public string FriendlySubtitle => Type switch
    {
        RuleType.ProcessName => $"{LocalizationService.Pick("Программа", "App")} {Value}",
        RuleType.DomainSuffix => $"{LocalizationService.Pick("Домен", "Domain")} {Value}",
        RuleType.DomainKeyword => $"{LocalizationService.Pick("Слово в домене:", "Keyword:")} {Value}",
        RuleType.Geosite => $"{LocalizationService.Pick("Сайты и сервисы", "Sites & services")} {Value}",
        RuleType.IpCidr => $"{LocalizationService.Pick("IP / подсеть", "IP / CIDR")} {Value}",
        _ => Value
    };

    [JsonIgnore]
    public string TypeBadge => Type switch
    {
        RuleType.ProcessName => "APP",
        RuleType.DomainSuffix => "DOM",
        RuleType.DomainKeyword => "KEY",
        RuleType.Geosite => "GEO",
        RuleType.IpCidr => "IP",
        _ => "RULE"
    };

    [JsonIgnore]
    public string TypeLabel => Type switch
    {
        RuleType.ProcessName => LocalizationService.Pick("Программа (.exe)", "App (.exe)"),
        RuleType.DomainSuffix => LocalizationService.Pick("Домен", "Domain"),
        RuleType.DomainKeyword => LocalizationService.Pick("Ключевое слово", "Keyword"),
        RuleType.Geosite => LocalizationService.Pick("Geosite группа", "Geosite group"),
        RuleType.IpCidr => LocalizationService.Pick("IP / подсеть", "IP / CIDR"),
        _ => LocalizationService.Pick("Правило", "Rule")
    };

    [JsonIgnore]
    public string TypeBadgeColorHex => Type switch
    {
        RuleType.ProcessName => "#B388FF",
        RuleType.DomainSuffix => "#38BDF8",
        RuleType.DomainKeyword => "#FBC531",
        RuleType.Geosite => "#7C8CFF",
        RuleType.IpCidr => "#FB923C",
        _ => "#94A3B8"
    };

    [JsonIgnore]
    public string ActionColorHex => Action switch
    {
        RuleAction.Proxy => "#34D399",
        RuleAction.Direct => "#38BDF8",
        RuleAction.Block => "#FF4757",
        _ => "#94A3B8"
    };

    [JsonIgnore]
    public string ActionLabel => Action switch
    {
        RuleAction.Proxy => "PROXY",
        RuleAction.Direct => "DIRECT",
        RuleAction.Block => "BLOCK",
        _ => "PROXY"
    };

    [JsonIgnore]
    public string FriendlyActionLabel => Action switch
    {
        RuleAction.Proxy => LocalizationService.Pick("Через VPN", "Via VPN"),
        RuleAction.Direct => LocalizationService.Pick("Без VPN", "Direct"),
        RuleAction.Block => LocalizationService.Pick("Блокировать", "Block"),
        _ => LocalizationService.Pick("Через VPN", "Via VPN")
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
