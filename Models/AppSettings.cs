using System.Text.Json.Serialization;

namespace Kagemusha.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RoutingMode
{
    Whitelist,
    Blacklist,
    Global
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionMode
{
    Tun,
    SystemProxy
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DnsProvider
{
    Cloudflare,
    Google,
    AdGuard
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TunStack
{
    Gvisor,
    System,
    Mixed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PingMode
{
    Tcp,
    UrlTest
}

public sealed class RuleProfile
{
    public string Name { get; set; } = "Основной";
    public RoutingMode Mode { get; set; } = RoutingMode.Whitelist;
    public bool RussianSitesThroughVpn { get; set; }
    public List<RoutingRule> Rules { get; set; } = new();
}

public sealed class SsidProfileRule
{
    public string Ssid { get; set; } = string.Empty;
    public ConnectionMode ConnectionMode { get; set; } = ConnectionMode.Tun;
    public bool EnableKillSwitch { get; set; }
    public bool EnableZapret { get; set; }
}

public sealed class SubscriptionProvider
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public SubscriptionInfo Info { get; set; } = new();

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? "Провайдер" : Name;
}

public sealed class AppSettings
{
    public string SubscriptionUrl { get; set; } = string.Empty;
    public string SelectedNodeName { get; set; } = string.Empty;
    public RoutingMode Mode { get; set; } = RoutingMode.Whitelist;
    public ConnectionMode ConnectionMode { get; set; } = ConnectionMode.Tun;
    public TunStack TunStack { get; set; } = TunStack.Gvisor;
    public DnsProvider DnsProvider { get; set; } = DnsProvider.Cloudflare;
    public bool AutoSelectBest { get; set; }
    public bool EnableAdBlock { get; set; }
    public bool RussianSitesThroughVpn { get; set; }
    public bool CompatRadminVpn { get; set; } = true;
    public bool CompatZapret { get; set; } = true;
    public bool AutoPauseZapretService { get; set; }
    public bool ZapretEnabled { get; set; }
    public string ZapretStrategy { get; set; } = string.Empty;
    public bool ZapretAutoUpdate { get; set; } = true;
    public string ZapretGameFilter { get; set; } = "disabled";
    public string ZapretIpSetMode { get; set; } = "loaded";
    public string ZapretYoutubeWsMode { get; set; } = "ws-disorder";
    public bool EnableGlobalHotkey { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool SendHwid { get; set; } = true;
    public string FallbackDeviceHwid { get; set; } = string.Empty;
    public bool AutoConnectOnStart { get; set; }
    public bool AutoUpdateSubscriptionOnStart { get; set; }
    public bool AutoCheckAppUpdates { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool KillSwitch { get; set; }
    public bool AllowLan { get; set; }
    public bool BypassTorrentsToDirect { get; set; } = true;
    public bool EnableWatchdogFailover { get; set; } = true;
    public bool EnableDnsShield { get; set; }
    public bool EnableCaptivePortalCheck { get; set; } = true;
    public bool EnableSsidProfiles { get; set; }
    public List<SsidProfileRule> SsidProfiles { get; set; } = new();
    public bool EnableWarpChain { get; set; }
    public string WarpServer { get; set; } = "engage.cloudflareclient.com";
    public int WarpPort { get; set; } = 2408;
    public string WarpPrivateKey { get; set; } = string.Empty;
    public string WarpPeerPublicKey { get; set; } = "bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=";
    public string WarpLocalAddress { get; set; } = "172.16.0.2/32";
    public string WarpReserved { get; set; } = string.Empty;
    public PingMode PingMode { get; set; } = PingMode.Tcp;
    public bool EnableTrayNotifications { get; set; } = true;
    public bool EnableZapretHotkey { get; set; } = true;
    public string ActiveRuleProfile { get; set; } = "Основной";
    public string AccentTheme { get; set; } = "Crimson";
    public string Language { get; set; } = string.Empty;
    public bool ShowZapretOnDashboard { get; set; } = true;
    public string StartPage { get; set; } = "Dashboard";
    public int ClashApiPort { get; set; } = 19090;
    public int ProxyCheckPort { get; set; } = 10808;
    public int SystemProxyPort { get; set; } = 10809;
    public SubscriptionInfo SubscriptionInfo { get; set; } = new();
    public List<SubscriptionProvider> Providers { get; set; } = new();
    public string ActiveProviderId { get; set; } = string.Empty;
    public List<VlessNode> Nodes { get; set; } = new();
    public List<RoutingRule> Rules { get; set; } = new();
    public List<RuleProfile> RuleProfiles { get; set; } = new();
}
