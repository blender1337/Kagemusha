using System.Text.Json;
using System.Text.RegularExpressions;
using Kagemusha.Models;

namespace Kagemusha.Services;

public static partial class SingBoxConfigBuilder
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    public static string BuildJson(
        AppSettings settings,
        VlessNode node,
        string cacheDbPath,
        string apiSecret,
        IReadOnlyList<VlessNode>? allNodes = null,
        Dictionary<string, string>? outTagToNodeName = null,
        IReadOnlyDictionary<string, string>? localRuleSetPaths = null,
        string tunInterfaceName = "KagemushaTun",
        Dictionary<string, string>? outNodeNameToTag = null)
    {
        List<RoutingRule> activeRules = settings.Mode == RoutingMode.Global
            ? new List<RoutingRule>()
            : settings.Rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Value)).ToList();

        List<string> geositeNames = activeRules
            .Where(r => r.Type == RuleType.Geosite)
            .Select(r => NormalizeTag(r.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (settings.EnableAdBlock &&
            !geositeNames.Contains("category-ads-all", StringComparer.OrdinalIgnoreCase))
        {
            geositeNames.Add("category-ads-all");
        }

        bool needRuRuleSet = (settings.Mode == RoutingMode.Whitelist && settings.RussianSitesThroughVpn) ||
                             (settings.Mode == RoutingMode.Blacklist && !settings.RussianSitesThroughVpn);
        if (needRuRuleSet && !geositeNames.Contains("ru", StringComparer.OrdinalIgnoreCase))
        {
            geositeNames.Add("ru");
        }

        var dnsRules = BuildDnsRules(settings, activeRules);
        var routeRules = BuildRouteRules(settings, activeRules);
        (List<Dictionary<string, object?>> ruleSets, bool hasRemoteRuleSets) =
            BuildRuleSets(geositeNames, localRuleSetPaths);

        int clashPort = settings.ClashApiPort > 0 ? settings.ClashApiPort : 19090;
        int checkPort = settings.ProxyCheckPort > 0 ? settings.ProxyCheckPort : 10808;
        int sysProxyPort = settings.SystemProxyPort > 0 ? settings.SystemProxyPort : 10809;

        string dnsIp = settings.DnsProvider switch
        {
            DnsProvider.Google => "8.8.8.8",
            DnsProvider.AdGuard => "94.140.14.14",
            _ => "1.1.1.1"
        };

        var inbounds = BuildInbounds(settings, checkPort, sysProxyPort, tunInterfaceName);
        var outbounds = BuildOutbounds(settings, node, allNodes, outTagToNodeName, outNodeNameToTag);

        var experimental = new Dictionary<string, object?>
        {
            ["cache_file"] = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["path"] = cacheDbPath
            },
            ["clash_api"] = new Dictionary<string, object?>
            {
                ["external_controller"] = $"127.0.0.1:{clashPort}",
                ["secret"] = apiSecret
            }
        };

        var root = new Dictionary<string, object?>
        {
            ["log"] = new Dictionary<string, object?>
            {
                ["level"] = "info",
                ["timestamp"] = true
            },
            ["dns"] = new Dictionary<string, object?>
            {
                ["servers"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["tag"] = "dns-bootstrap",
                        ["type"] = "local"
                    },
                    settings.EnableDnsShield
                        ? new Dictionary<string, object?>
                        {
                            ["tag"] = "dns-local",
                            ["type"] = "https",
                            ["server"] = dnsIp,
                            ["server_port"] = 443,
                            ["path"] = "/dns-query",
                            ["detour"] = "direct"
                        }
                        : new Dictionary<string, object?>
                        {
                            ["tag"] = "dns-local",
                            ["type"] = "local"
                        },
                    new Dictionary<string, object?>
                    {
                        ["tag"] = "dns-remote",
                        ["type"] = "https",
                        ["server"] = dnsIp,
                        ["server_port"] = 443,
                        ["path"] = "/dns-query",
                        ["detour"] = "proxy"
                    }
                },
                ["rules"] = dnsRules,
                ["final"] = settings.Mode == RoutingMode.Whitelist ? "dns-local" : "dns-remote",
                ["strategy"] = "ipv4_only"
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["route"] = BuildRouteBlock(settings.Mode, routeRules, ruleSets, hasRemoteRuleSets),
            ["experimental"] = experimental
        };

        if (hasRemoteRuleSets)
        {
            root["http_clients"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["tag"] = "direct-http",
                    ["detour"] = "direct"
                }
            };
        }

        return JsonSerializer.Serialize(root, SerializerOptions);
    }

    private static List<object> BuildInbounds(
        AppSettings settings,
        int checkPort,
        int sysProxyPort,
        string tunInterfaceName)
    {
        var list = new List<object>();

        if (settings.ConnectionMode == ConnectionMode.Tun)
        {
            bool relaxStrict = settings.CompatRadminVpn || settings.CompatZapret;
            string stackStr = settings.TunStack switch
            {
                TunStack.System => "system",
                TunStack.Mixed => "mixed",
                _ => "gvisor"
            };
            var tun = new Dictionary<string, object?>
            {
                ["type"] = "tun",
                ["tag"] = "tun-in",
                ["interface_name"] = string.IsNullOrWhiteSpace(tunInterfaceName) ? "KagemushaTun" : tunInterfaceName,
                ["address"] = new[] { "172.19.0.1/30" },
                ["mtu"] = 1400,
                ["auto_route"] = true,
                ["strict_route"] = !relaxStrict,
                ["stack"] = stackStr,
                ["endpoint_independent_nat"] = true
            };

            if (relaxStrict)
            {
                tun["route_exclude_address"] = new[]
                {
                    "26.0.0.0/8",
                    "10.0.0.0/8",
                    "172.16.0.0/12",
                    "192.168.0.0/16",
                    "100.64.0.0/10"
                };
            }

            list.Add(tun);
        }

        list.Add(new Dictionary<string, object?>
        {
            ["type"] = "mixed",
            ["tag"] = "sysproxy-in",
            ["listen"] = settings.AllowLan ? "0.0.0.0" : "127.0.0.1",
            ["listen_port"] = sysProxyPort
        });

        list.Add(new Dictionary<string, object?>
        {
            ["type"] = "mixed",
            ["tag"] = "proxy-check-in",
            ["listen"] = "127.0.0.1",
            ["listen_port"] = checkPort
        });

        return list;
    }

    private static List<object> BuildOutbounds(
        AppSettings settings,
        VlessNode selectedNode,
        IReadOnlyList<VlessNode>? allNodes,
        Dictionary<string, string>? outTagToNodeName,
        Dictionary<string, string>? outNodeNameToTag)
    {
        var outbounds = new List<object>();

        List<VlessNode> realNodes = (allNodes ?? Array.Empty<VlessNode>())
            .Where(n => !SubscriptionService.IsPlaceholderNode(n))
            .OrderByDescending(n => n.IsFavorite)
            .Take(100)
            .ToList();

        if (!SubscriptionService.IsPlaceholderNode(selectedNode) &&
            !realNodes.Any(n => string.Equals(n.Name, selectedNode.Name, StringComparison.Ordinal)))
        {
            realNodes.Insert(0, selectedNode);
        }
        else if (realNodes.Count == 0)
        {
            realNodes.Add(selectedNode);
        }

        bool useWarpChain = settings.EnableWarpChain && !string.IsNullOrWhiteSpace(settings.WarpPrivateKey);
        string mainProxyTag = useWarpChain ? "proxy-hop" : "proxy";

        var memberTags = new List<string>(realNodes.Count);
        string? selectedTag = null;

        for (int i = 0; i < realNodes.Count; i++)
        {
            VlessNode current = realNodes[i];
            string tag = $"node-{i}";
            memberTags.Add(tag);
            outbounds.Add(BuildVlessOutbound(current, tag));

            if (outTagToNodeName != null)
            {
                outTagToNodeName[tag] = current.DisplayName;
            }

            if (outNodeNameToTag != null && !string.IsNullOrEmpty(current.Name))
            {
                outNodeNameToTag.TryAdd(current.Name, tag);
            }

            if (selectedTag == null &&
                (string.Equals(current.Name, selectedNode.Name, StringComparison.Ordinal) ||
                 string.Equals(current.DisplayName, selectedNode.DisplayName, StringComparison.Ordinal)))
            {
                selectedTag = tag;
            }
        }

        selectedTag ??= memberTags[0];

        var selectorMembers = new List<string>();
        if (realNodes.Count >= 2)
        {
            const string autoTag = "auto-urltest";
            outbounds.Add(new Dictionary<string, object?>
            {
                ["type"] = "urltest",
                ["tag"] = autoTag,
                ["outbounds"] = memberTags,
                ["url"] = "https://cp.cloudflare.com/generate_204",
                ["interval"] = "3m",
                ["tolerance"] = 50
            });
            selectorMembers.Add(autoTag);
        }

        selectorMembers.AddRange(memberTags);

        outbounds.Add(new Dictionary<string, object?>
        {
            ["type"] = "selector",
            ["tag"] = mainProxyTag,
            ["outbounds"] = selectorMembers,
            ["default"] = settings.AutoSelectBest && realNodes.Count >= 2 ? "auto-urltest" : selectedTag,
            ["interrupt_exist_connections"] = true
        });

        if (useWarpChain)
        {
            var warpOutbound = new Dictionary<string, object?>
            {
                ["type"] = "wireguard",
                ["tag"] = "proxy",
                ["server"] = string.IsNullOrWhiteSpace(settings.WarpServer) ? "engage.cloudflareclient.com" : settings.WarpServer.Trim(),
                ["server_port"] = settings.WarpPort > 0 ? settings.WarpPort : 2408,
                ["local_address"] = new[] { string.IsNullOrWhiteSpace(settings.WarpLocalAddress) ? "172.16.0.2/32" : settings.WarpLocalAddress.Trim() },
                ["private_key"] = settings.WarpPrivateKey.Trim(),
                ["peer_public_key"] = string.IsNullOrWhiteSpace(settings.WarpPeerPublicKey)
                    ? "bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo="
                    : settings.WarpPeerPublicKey.Trim(),
                ["mtu"] = 1280,
                ["detour"] = mainProxyTag
            };

            if (!string.IsNullOrWhiteSpace(settings.WarpReserved))
            {
                int[] reservedBytes = settings.WarpReserved
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => int.TryParse(s, out int v) ? v : -1)
                    .Where(v => v >= 0 && v <= 255)
                    .Take(3)
                    .ToArray();
                if (reservedBytes.Length == 3)
                {
                    warpOutbound["reserved"] = reservedBytes;
                }
            }

            outbounds.Add(warpOutbound);
        }

        outbounds.Add(new Dictionary<string, object?>
        {
            ["type"] = "direct",
            ["tag"] = "direct"
        });

        return outbounds;
    }

    private static Dictionary<string, object?> BuildRouteBlock(
        RoutingMode mode,
        List<Dictionary<string, object?>> routeRules,
        List<Dictionary<string, object?>> ruleSets,
        bool hasRemoteRuleSets)
    {
        var route = new Dictionary<string, object?>
        {
            ["auto_detect_interface"] = true,
            ["default_domain_resolver"] = "dns-bootstrap",
            ["rules"] = routeRules,
            ["final"] = mode == RoutingMode.Whitelist ? "direct" : "proxy"
        };

        if (hasRemoteRuleSets)
        {
            route["default_http_client"] = "direct-http";
        }

        if (ruleSets.Count > 0)
        {
            route["rule_set"] = ruleSets;
        }

        return route;
    }

    private static List<Dictionary<string, object?>> BuildDnsRules(AppSettings settings, List<RoutingRule> activeRules)
    {
        RoutingMode mode = settings.Mode;
        var dnsRules = new List<Dictionary<string, object?>>();

        if (settings.EnableAdBlock)
        {
            dnsRules.Add(new Dictionary<string, object?>
            {
                ["rule_set"] = new[] { "geosite-category-ads-all" },
                ["action"] = "reject"
            });
        }

        if (mode == RoutingMode.Global)
        {
            return dnsRules;
        }

        AddDnsMatchRules(dnsRules, activeRules, RuleAction.Block, server: null, action: "reject");

        if (mode == RoutingMode.Whitelist && settings.RussianSitesThroughVpn)
        {
            // Explicit Direct rules take precedence over geosite-ru -> dns-remote.
            AddDnsMatchRules(dnsRules, activeRules, RuleAction.Direct, server: "dns-local", action: null);
            dnsRules.Add(new Dictionary<string, object?>
            {
                ["rule_set"] = new[] { "geosite-ru" },
                ["server"] = "dns-remote"
            });
            AddDnsMatchRules(dnsRules, activeRules, RuleAction.Proxy, server: "dns-remote", action: null);
            return dnsRules;
        }

        if (mode == RoutingMode.Blacklist && !settings.RussianSitesThroughVpn)
        {
            // Explicit Proxy rules take precedence over geosite-ru -> dns-local.
            AddDnsMatchRules(dnsRules, activeRules, RuleAction.Proxy, server: "dns-remote", action: null);
            dnsRules.Add(new Dictionary<string, object?>
            {
                ["rule_set"] = new[] { "geosite-ru" },
                ["server"] = "dns-local"
            });
            AddDnsMatchRules(dnsRules, activeRules, RuleAction.Direct, server: "dns-local", action: null);
            return dnsRules;
        }

        if (mode == RoutingMode.Whitelist)
        {
            AddDnsMatchRules(dnsRules, activeRules, RuleAction.Proxy, server: "dns-remote", action: null);
        }
        else
        {
            AddDnsMatchRules(dnsRules, activeRules, RuleAction.Direct, server: "dns-local", action: null);
        }

        return dnsRules;
    }

    private static void AddDnsMatchRules(
        List<Dictionary<string, object?>> dnsRules,
        List<RoutingRule> activeRules,
        RuleAction targetAction,
        string? server,
        string? action)
    {
        void ApplyTarget(Dictionary<string, object?> entry)
        {
            if (!string.IsNullOrEmpty(action))
            {
                entry["action"] = action;
            }
            else if (!string.IsNullOrEmpty(server))
            {
                entry["server"] = server;
            }
            dnsRules.Add(entry);
        }

        var suffixes = activeRules
            .Where(r => r.Action == targetAction && r.Type == RuleType.DomainSuffix)
            .Select(r => r.Value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (suffixes.Count > 0)
        {
            ApplyTarget(new Dictionary<string, object?> { ["domain_suffix"] = suffixes });
        }

        var keywords = activeRules
            .Where(r => r.Action == targetAction && r.Type == RuleType.DomainKeyword)
            .Select(r => r.Value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (keywords.Count > 0)
        {
            ApplyTarget(new Dictionary<string, object?> { ["domain_keyword"] = keywords });
        }

        var geosites = activeRules
            .Where(r => r.Action == targetAction && r.Type == RuleType.Geosite)
            .Select(r => $"geosite-{NormalizeTag(r.Value)}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (geosites.Count > 0)
        {
            ApplyTarget(new Dictionary<string, object?> { ["rule_set"] = geosites });
        }

        if (string.IsNullOrEmpty(action))
        {
            var processNames = activeRules
                .Where(r => r.Action == targetAction && r.Type == RuleType.ProcessName)
                .SelectMany(r =>
                {
                    string val = r.Value.Trim();
                    string lower = val.ToLowerInvariant();
                    return string.Equals(val, lower, StringComparison.Ordinal)
                        ? new[] { val }
                        : new[] { val, lower };
                })
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (processNames.Count > 0)
            {
                ApplyTarget(new Dictionary<string, object?> { ["process_name"] = processNames });
            }
        }
    }

    private static List<Dictionary<string, object?>> BuildRouteRules(AppSettings settings, List<RoutingRule> activeRules)
    {
        var rules = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["ip_is_private"] = true,
                ["outbound"] = "direct"
            },
            new()
            {
                ["inbound"] = new[] { "proxy-check-in", "sysproxy-in" },
                ["outbound"] = "proxy"
            },
            new()
            {
                ["port"] = 53,
                ["action"] = "hijack-dns"
            },
            new()
            {
                ["network"] = new[] { "icmp" },
                ["outbound"] = "direct"
            },
            new()
            {
                ["process_name"] = new[] { "Kagemusha.exe" },
                ["outbound"] = "direct"
            }
        };

        if (settings.CompatRadminVpn)
        {
            rules.Add(new Dictionary<string, object?>
            {
                ["ip_cidr"] = new[] { "26.0.0.0/8" },
                ["outbound"] = "direct"
            });
            rules.Add(new Dictionary<string, object?>
            {
                ["process_name"] = new[] { "RvControlSvc.exe", "RvRvpnGui.exe", "FamItrf.exe" },
                ["outbound"] = "direct"
            });
        }

        if (settings.CompatZapret)
        {
            rules.Add(new Dictionary<string, object?>
            {
                ["process_name"] = new[] { "winws.exe", "winws2.exe" },
                ["outbound"] = "direct"
            });
        }

        if (settings.BypassTorrentsToDirect)
        {
            rules.Add(new Dictionary<string, object?>
            {
                ["process_name"] = new[]
                {
                    "qbittorrent.exe", "utorrent.exe", "bittorrent.exe",
                    "transmission-qt.exe", "deluge.exe", "mediaget.exe"
                },
                ["outbound"] = "direct"
            });
        }

        bool sniffInserted = false;
        void EnsureSniff()
        {
            if (sniffInserted)
                return;

            sniffInserted = true;
            // Sniff TCP (HTTP/TLS) and QUIC (UDP 443/8443) only so gaming UDP never stalls in protocol detection.
            rules.Add(new Dictionary<string, object?>
            {
                ["network"] = new[] { "tcp" },
                ["action"] = "sniff",
                ["timeout"] = "300ms"
            });
            rules.Add(new Dictionary<string, object?>
            {
                ["network"] = new[] { "udp" },
                ["port"] = new[] { 443, 8443 },
                ["action"] = "sniff",
                ["timeout"] = "300ms"
            });
            rules.Add(new Dictionary<string, object?>
            {
                ["protocol"] = "dns",
                ["action"] = "hijack-dns"
            });
        }

        if (settings.EnableAdBlock)
        {
            EnsureSniff();
            rules.Add(new Dictionary<string, object?>
            {
                ["rule_set"] = new[] { "geosite-category-ads-all" },
                ["action"] = "reject"
            });
        }

        if (settings.BypassTorrentsToDirect && settings.Mode != RoutingMode.Whitelist)
        {
            EnsureSniff();
            rules.Add(new Dictionary<string, object?>
            {
                ["protocol"] = new[] { "bittorrent" },
                ["outbound"] = "direct"
            });
        }

        if (settings.Mode == RoutingMode.Whitelist && settings.RussianSitesThroughVpn)
        {
            EnsureSniff();
            rules.Add(new Dictionary<string, object?>
            {
                ["rule_set"] = new[] { "geosite-ru" },
                ["outbound"] = "proxy"
            });
        }
        else if (settings.Mode == RoutingMode.Blacklist && !settings.RussianSitesThroughVpn)
        {
            EnsureSniff();
            rules.Add(new Dictionary<string, object?>
            {
                ["rule_set"] = new[] { "geosite-ru" },
                ["outbound"] = "direct"
            });
        }

        foreach (RoutingRule userRule in activeRules)
        {
            string value = userRule.Value.Trim();
            var entry = new Dictionary<string, object?>();

            if (userRule.Type is RuleType.DomainSuffix or RuleType.DomainKeyword or RuleType.Geosite)
            {
                EnsureSniff();
            }

            switch (userRule.Type)
            {
                case RuleType.ProcessName:
                    string lower = value.ToLowerInvariant();
                    entry["process_name"] = string.Equals(value, lower, StringComparison.Ordinal)
                        ? new[] { value }
                        : new[] { value, lower };
                    break;
                case RuleType.DomainSuffix:
                    entry["domain_suffix"] = new[] { value };
                    break;
                case RuleType.DomainKeyword:
                    entry["domain_keyword"] = new[] { value };
                    break;
                case RuleType.Geosite:
                    entry["rule_set"] = new[] { $"geosite-{NormalizeTag(value)}" };
                    break;
                case RuleType.IpCidr:
                    entry["ip_cidr"] = new[] { value };
                    break;
                default:
                    continue;
            }

            switch (userRule.Action)
            {
                case RuleAction.Block:
                    entry["action"] = "reject";
                    break;
                case RuleAction.Proxy:
                    entry["outbound"] = "proxy";
                    break;
                case RuleAction.Direct:
                    entry["outbound"] = "direct";
                    break;
            }

            rules.Add(entry);
        }

        return rules;
    }

    private static (List<Dictionary<string, object?>> RuleSets, bool HasRemote) BuildRuleSets(
        List<string> geositeNames,
        IReadOnlyDictionary<string, string>? localRuleSetPaths)
    {
        var list = new List<Dictionary<string, object?>>();
        bool hasRemote = false;

        foreach (string name in geositeNames)
        {
            if (localRuleSetPaths != null &&
                localRuleSetPaths.TryGetValue(name, out string? localPath) &&
                !string.IsNullOrWhiteSpace(localPath))
            {
                list.Add(new Dictionary<string, object?>
                {
                    ["tag"] = $"geosite-{name}",
                    ["type"] = "local",
                    ["format"] = "binary",
                    ["path"] = localPath
                });
            }
            else
            {
                hasRemote = true;
                list.Add(new Dictionary<string, object?>
                {
                    ["tag"] = $"geosite-{name}",
                    ["type"] = "remote",
                    ["format"] = "binary",
                    ["url"] = $"https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-{name}.srs",
                    ["http_client"] = "direct-http"
                });
            }
        }

        return (list, hasRemote);
    }

    public static Dictionary<string, object?> BuildVlessOutboundPublic(VlessNode node, string tag) =>
        BuildVlessOutbound(node, tag);

    private static Dictionary<string, object?> BuildVlessOutbound(VlessNode node, string tag)
    {
        string proto = string.IsNullOrWhiteSpace(node.Protocol)
            ? "vless"
            : node.Protocol.Trim().ToLowerInvariant();

        if (proto == "wireguard")
        {
            var wg = new Dictionary<string, object?>
            {
                ["type"] = "wireguard",
                ["tag"] = tag,
                ["server"] = node.Server,
                ["server_port"] = node.Port > 0 ? node.Port : 51820,
                ["local_address"] = new[] { string.IsNullOrWhiteSpace(node.LocalAddress) ? "10.0.0.2/32" : node.LocalAddress },
                ["private_key"] = node.PrivateKey,
                ["peer_public_key"] = node.PublicKey,
                ["mtu"] = node.Mtu > 0 ? node.Mtu : 1280
            };
            if (!string.IsNullOrWhiteSpace(node.Reserved))
            {
                int[] reservedBytes = node.Reserved
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => int.TryParse(s, out int v) ? v : -1)
                    .Where(v => v >= 0 && v <= 255)
                    .Take(3)
                    .ToArray();
                if (reservedBytes.Length == 3)
                {
                    wg["reserved"] = reservedBytes;
                }
            }
            return wg;
        }

        if (proto == "shadowsocks")
        {
            return new Dictionary<string, object?>
            {
                ["type"] = "shadowsocks",
                ["tag"] = tag,
                ["server"] = node.Server,
                ["server_port"] = node.Port,
                ["method"] = string.IsNullOrWhiteSpace(node.Method) ? "aes-256-gcm" : node.Method,
                ["password"] = node.Password
            };
        }

        if (proto == "hysteria2")
        {
            var hy2 = new Dictionary<string, object?>
            {
                ["type"] = "hysteria2",
                ["tag"] = tag,
                ["server"] = node.Server,
                ["server_port"] = node.Port,
                ["password"] = node.Password,
                ["tls"] = BuildTlsBlock(node, forceEnabled: true)
            };
            if (!string.IsNullOrWhiteSpace(node.Obfs))
            {
                hy2["obfs"] = new Dictionary<string, object?>
                {
                    ["type"] = node.Obfs,
                    ["password"] = node.ObfsPassword
                };
            }
            return hy2;
        }

        if (proto == "tuic")
        {
            return new Dictionary<string, object?>
            {
                ["type"] = "tuic",
                ["tag"] = tag,
                ["server"] = node.Server,
                ["server_port"] = node.Port,
                ["uuid"] = node.Uuid,
                ["password"] = node.Password,
                ["congestion_control"] = string.IsNullOrWhiteSpace(node.CongestionControl) ? "bbr" : node.CongestionControl,
                ["tls"] = BuildTlsBlock(node, forceEnabled: true)
            };
        }

        if (proto == "trojan")
        {
            var trojan = new Dictionary<string, object?>
            {
                ["type"] = "trojan",
                ["tag"] = tag,
                ["server"] = node.Server,
                ["server_port"] = node.Port,
                ["password"] = node.Password
            };
            Dictionary<string, object?>? tlsT = BuildTlsBlock(node, forceEnabled: false);
            if (tlsT != null) trojan["tls"] = tlsT;
            Dictionary<string, object?>? trT = BuildTransport(node);
            if (trT != null) trojan["transport"] = trT;
            return trojan;
        }

        if (proto == "vmess")
        {
            var vmess = new Dictionary<string, object?>
            {
                ["type"] = "vmess",
                ["tag"] = tag,
                ["server"] = node.Server,
                ["server_port"] = node.Port,
                ["uuid"] = node.Uuid,
                ["security"] = "auto",
                ["alter_id"] = node.AlterId
            };
            Dictionary<string, object?>? tlsV = BuildTlsBlock(node, forceEnabled: false);
            if (tlsV != null) vmess["tls"] = tlsV;
            Dictionary<string, object?>? trV = BuildTransport(node);
            if (trV != null) vmess["transport"] = trV;
            return vmess;
        }

        var outbound = new Dictionary<string, object?>
        {
            ["type"] = "vless",
            ["tag"] = tag,
            ["server"] = node.Server,
            ["server_port"] = node.Port,
            ["uuid"] = node.Uuid,
            ["tcp_keep_alive"] = "30s",
            ["tcp_keep_alive_interval"] = "10s"
        };

        if (!string.IsNullOrWhiteSpace(node.Flow))
        {
            outbound["flow"] = node.Flow;
        }

        if (!string.IsNullOrWhiteSpace(node.PacketEncoding))
        {
            outbound["packet_encoding"] = node.PacketEncoding;
        }

        Dictionary<string, object?>? tls = BuildTlsBlock(node, forceEnabled: false);
        if (tls != null)
        {
            outbound["tls"] = tls;
        }

        Dictionary<string, object?>? transport = BuildTransport(node);
        if (transport != null)
        {
            outbound["transport"] = transport;
        }

        return outbound;
    }

    private static Dictionary<string, object?>? BuildTlsBlock(VlessNode node, bool forceEnabled)
    {
        string sec = node.Security.ToLowerInvariant();
        if (!forceEnabled && sec is not ("tls" or "reality"))
        {
            return null;
        }

        var tls = new Dictionary<string, object?>
        {
            ["enabled"] = true,
            ["server_name"] = string.IsNullOrWhiteSpace(node.Sni) ? node.Server : node.Sni
        };

        if (node.AllowInsecure)
        {
            tls["insecure"] = true;
        }

        if (node.Alpn.Count > 0)
        {
            tls["alpn"] = node.Alpn;
        }

        if (sec is "tls" or "reality")
        {
            string fp = string.IsNullOrWhiteSpace(node.Fingerprint) ? "chrome" : node.Fingerprint;
            tls["utls"] = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["fingerprint"] = fp
            };
        }

        if (sec == "reality")
        {
            var reality = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["public_key"] = node.PublicKey
            };
            if (!string.IsNullOrWhiteSpace(node.ShortId))
            {
                reality["short_id"] = node.ShortId;
            }

            tls["reality"] = reality;
        }

        return tls;
    }

    private static Dictionary<string, object?>? BuildTransport(VlessNode node)
    {
        string net = node.Network.ToLowerInvariant();
        if (net == "ws")
        {
            var ws = new Dictionary<string, object?>
            {
                ["type"] = "ws",
                ["path"] = string.IsNullOrWhiteSpace(node.Path) ? "/" : node.Path
            };
            if (!string.IsNullOrWhiteSpace(node.Host))
            {
                ws["headers"] = new Dictionary<string, object?>
                {
                    ["Host"] = node.Host
                };
            }

            return ws;
        }

        if (net == "grpc")
        {
            return new Dictionary<string, object?>
            {
                ["type"] = "grpc",
                ["service_name"] = node.ServiceName,
                ["idle_timeout"] = "15s",
                ["ping_timeout"] = "15s"
            };
        }

        if (net == "httpupgrade")
        {
            var hu = new Dictionary<string, object?>
            {
                ["type"] = "httpupgrade",
                ["path"] = string.IsNullOrWhiteSpace(node.Path) ? "/" : node.Path
            };
            if (!string.IsNullOrWhiteSpace(node.Host))
            {
                hu["host"] = node.Host;
            }

            return hu;
        }

        return null;
    }

    private static string NormalizeTag(string raw) =>
        InvalidTagChars().Replace(raw.Trim().ToLowerInvariant(), "-");

    [GeneratedRegex("[^a-z0-9_-]")]
    private static partial Regex InvalidTagChars();
}
