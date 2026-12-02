using System.Net.Http;
using System.Text;
using System.Text.Json;
using Kagemusha.Models;
using YamlDotNet.RepresentationModel;

namespace Kagemusha.Services;

public sealed record SubscriptionFetchResult(
    List<VlessNode> Nodes,
    SubscriptionInfo Info,
    string? WarningMessage);

public sealed class SubscriptionService
{
    private static readonly HttpClient SharedClient = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public async Task<SubscriptionFetchResult> FetchAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        string subscriptionUrl = settings.SubscriptionUrl.Trim();
        if (!Uri.TryCreate(subscriptionUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Укажите корректный URL подписки (http:// или https://).");
        }

        string hwid = HwidService.GetOrCreateHwid(settings);
        string[] userAgents = { "Kagemusha/2.0", "v2rayN/7.0", "clash-verge/v2.0" };
        Exception? lastError = null;
        SubscriptionFetchResult? fallbackPlaceholderResult = null;

        foreach (string ua in userAgents)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", ua);

                if (settings.SendHwid)
                {
                    request.Headers.TryAddWithoutValidation("x-hwid", hwid);
                    request.Headers.TryAddWithoutValidation("x-device-os", HwidService.GetDeviceOs());
                    request.Headers.TryAddWithoutValidation("x-ver-os", HwidService.GetOsVersion());
                    request.Headers.TryAddWithoutValidation("x-device-model", HwidService.GetDeviceModel());
                }

                using HttpResponseMessage response = await SharedClient.SendAsync(request, cancellationToken);

                if (HasTrueHeader(response, "x-hwid-max-devices-reached"))
                {
                    throw new InvalidOperationException(
                        "Достигнут лимит устройств (HWID) на вашей подписке. Отвяжите старые устройства в личном кабинете сервиса.");
                }

                response.EnsureSuccessStatusCode();

                SubscriptionInfo info = ExtractSubscriptionInfo(response);
                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                List<VlessNode> nodes = ParseSubscriptionContent(body);

                if (nodes.Count == 0)
                {
                    continue;
                }

                bool onlyPlaceholders = nodes.All(IsPlaceholderNode);
                bool hwidNotSupported = HasTrueHeader(response, "x-hwid-not-supported");

                if (onlyPlaceholders)
                {
                    string reason = hwidNotSupported
                        ? "Сервер вернул заглушку (x-hwid-not-supported). Проверьте, включена ли передача HWID или поддерживает ли панель сторонние клиенты."
                        : "Сервер вернул заглушки вместо рабочих узлов: " + string.Join(" / ", nodes.Select(n => n.Name));

                    fallbackPlaceholderResult = new SubscriptionFetchResult(nodes, info, reason);
                    continue;
                }

                string? warning = hwidNotSupported
                    ? "Сервер отметил заголовок x-hwid-not-supported."
                    : null;

                return new SubscriptionFetchResult(nodes, info, warning);
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
            }
        }

        if (fallbackPlaceholderResult != null)
        {
            return fallbackPlaceholderResult;
        }

        if (lastError != null)
        {
            throw new InvalidOperationException($"Не удалось загрузить подписку: {lastError.Message}", lastError);
        }

        throw new InvalidOperationException("Подписка загружена, но VLESS-серверы в ней не найдены.");
    }

    public static SubscriptionInfo ParseUserInfoHeader(string? headerValue)
    {
        var info = new SubscriptionInfo { LastUpdatedUtc = DateTime.UtcNow };
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return info;
        }

        foreach (string part in headerValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eqIdx = part.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            string key = part[..eqIdx].Trim().ToLowerInvariant();
            string valStr = part[(eqIdx + 1)..].Trim();

            if (!long.TryParse(valStr, out long val))
            {
                continue;
            }

            switch (key)
            {
                case "upload":
                    info.UploadBytes = Math.Max(0, val);
                    break;
                case "download":
                    info.DownloadBytes = Math.Max(0, val);
                    break;
                case "total":
                    info.TotalBytes = Math.Max(0, val);
                    break;
                case "expire":
                    info.ExpireUnix = val > 0 ? val : null;
                    break;
            }
        }

        return info;
    }

    public static bool IsPlaceholderNode(VlessNode node) =>
        node.Server == "0.0.0.0" || node.Port <= 1;

    private static SubscriptionInfo ExtractSubscriptionInfo(HttpResponseMessage response)
    {
        string? userInfoHeader = TryGetHeaderValue(response, "subscription-userinfo");
        SubscriptionInfo info = ParseUserInfoHeader(userInfoHeader);

        string? titleHeader = TryGetHeaderValue(response, "profile-title");
        if (!string.IsNullOrWhiteSpace(titleHeader))
        {
            info.ProfileTitle = DecodeProfileTitle(titleHeader);
        }

        return info;
    }

    private static string DecodeProfileTitle(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
        {
            string b64 = trimmed["base64:".Length..].Trim();
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            }
            catch
            {
                return trimmed;
            }
        }

        return Uri.UnescapeDataString(trimmed);
    }

    private static bool HasTrueHeader(HttpResponseMessage response, string headerName)
    {
        string? val = TryGetHeaderValue(response, headerName);
        return val != null && val.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetHeaderValue(HttpResponseMessage response, string headerName)
    {
        if (response.Headers.TryGetValues(headerName, out IEnumerable<string>? values))
        {
            return values.FirstOrDefault();
        }

        if (response.Content.Headers.TryGetValues(headerName, out IEnumerable<string>? contentValues))
        {
            return contentValues.FirstOrDefault();
        }

        return null;
    }

    public static List<VlessNode> ParseSubscriptionContent(string rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return new List<VlessNode>();
        }

        string trimmed = rawContent.Trim();

        if (LooksLikeClashYaml(trimmed))
        {
            List<VlessNode> yamlNodes = ParseClashYaml(trimmed);
            if (yamlNodes.Count > 0)
            {
                return yamlNodes;
            }
        }

        if (LooksLikeWireGuardConf(trimmed))
        {
            VlessNode? wgNode = ParseWireGuardConf(trimmed);
            if (wgNode != null)
            {
                return new List<VlessNode> { wgNode };
            }
        }

        string textToScan = TryDecodeBase64(trimmed) ?? trimmed;

        if (LooksLikeClashYaml(textToScan))
        {
            List<VlessNode> yamlNodes = ParseClashYaml(textToScan);
            if (yamlNodes.Count > 0)
            {
                return yamlNodes;
            }
        }

        var nodes = new List<VlessNode>();
        string[] lines = textToScan.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            VlessNode? node = ParseAnyNodeUri(line.Trim());
            if (node != null)
            {
                nodes.Add(node);
            }
        }

        return nodes;
    }

    public static VlessNode? ParseAnyNodeUri(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
        {
            return null;
        }

        string trimmed = uriText.Trim();
        if (trimmed.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)) return ParseVlessUri(trimmed);
        if (trimmed.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase)) return ParseVmessUri(trimmed);
        if (trimmed.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase)) return ParseTrojanUri(trimmed);
        if (trimmed.StartsWith("ss://", StringComparison.OrdinalIgnoreCase)) return ParseShadowsocksUri(trimmed);
        if (trimmed.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase)) return ParseHysteria2Uri(trimmed);
        if (trimmed.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase)) return ParseTuicUri(trimmed);
        if (trimmed.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("wg://", StringComparison.OrdinalIgnoreCase)) return ParseWireGuardUri(trimmed);
        return null;
    }

    public static VlessNode? ParseVlessUri(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText) ||
            !uriText.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(uriText.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        string uuid = Uri.UnescapeDataString(uri.UserInfo);
        if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        Dictionary<string, string> query = ParseQuery(uri.Query);

        string name = uri.Fragment.Length > 1
            ? Uri.UnescapeDataString(uri.Fragment[1..])
            : $"{uri.Host}:{uri.Port}";

        string security = GetQuery(query, "security", "none").ToLowerInvariant();
        string network = GetQuery(query, "type", "tcp").ToLowerInvariant();
        string alpnRaw = GetQuery(query, "alpn");
        List<string> alpn = string.IsNullOrWhiteSpace(alpnRaw)
            ? new List<string>()
            : alpnRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        string allowInsecureRaw = GetQuery(query, "allowInsecure");
        bool allowInsecure = allowInsecureRaw == "1" ||
                             allowInsecureRaw.Equals("true", StringComparison.OrdinalIgnoreCase);

        return new VlessNode
        {
            Name = name,
            Server = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 443,
            Uuid = uuid,
            Flow = GetQuery(query, "flow"),
            Network = string.IsNullOrWhiteSpace(network) ? "tcp" : network,
            Security = string.IsNullOrWhiteSpace(security) ? "none" : security,
            Sni = GetQuery(query, "sni"),
            Fingerprint = GetQuery(query, "fp", "chrome"),
            PublicKey = GetQuery(query, "pbk"),
            ShortId = GetQuery(query, "sid"),
            SpiderX = GetQuery(query, "spx"),
            Path = GetQuery(query, "path"),
            Host = GetQuery(query, "host"),
            ServiceName = GetQuery(query, "serviceName"),
            Alpn = alpn,
            AllowInsecure = allowInsecure,
            PacketEncoding = GetQuery(query, "packetEncoding", "xudp")
        };
    }

    public static List<VlessNode> ParseClashYaml(string yamlContent)
    {
        var nodes = new List<VlessNode>();
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new System.IO.StringReader(yamlContent));
            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            {
                return nodes;
            }

            if (!TryGetMapValue(root, "proxies", out YamlNode? proxiesNode) ||
                proxiesNode is not YamlSequenceNode proxiesSeq)
            {
                return nodes;
            }

            foreach (YamlNode item in proxiesSeq.Children)
            {
                if (item is not YamlMappingNode map)
                {
                    continue;
                }

                string type = GetScalar(map, "type").ToLowerInvariant();
                string normalizedProto = type switch
                {
                    "ss" or "shadowsocks" => "shadowsocks",
                    "hy2" or "hysteria2" => "hysteria2",
                    "vless" or "vmess" or "trojan" or "tuic" or "wireguard" => type,
                    _ => string.Empty
                };
                if (string.IsNullOrEmpty(normalizedProto))
                {
                    continue;
                }

                string server = GetScalar(map, "server");
                if (string.IsNullOrWhiteSpace(server))
                {
                    continue;
                }

                string uuid = GetScalar(map, "uuid");
                string password = GetScalar(map, "password");
                string method = GetScalar(map, "cipher");
                string privateKey = GetScalar(map, "private-key");

                if (normalizedProto is "vless" or "vmess" or "tuic" && string.IsNullOrWhiteSpace(uuid))
                {
                    continue;
                }
                if (normalizedProto is "trojan" or "shadowsocks" or "hysteria2" && string.IsNullOrWhiteSpace(password))
                {
                    continue;
                }
                if (normalizedProto == "wireguard" && string.IsNullOrWhiteSpace(privateKey))
                {
                    continue;
                }

                int port = int.TryParse(GetScalar(map, "port"), out int p) && p > 0 ? p : 443;
                bool tlsEnabled = GetBool(map, "tls") || normalizedProto is "trojan" or "hysteria2" or "tuic";
                string sni = GetScalar(map, "servername");
                if (string.IsNullOrWhiteSpace(sni))
                {
                    sni = GetScalar(map, "sni");
                }

                string fp = GetScalar(map, "client-fingerprint", "chrome");
                string network = GetScalar(map, "network", "tcp").ToLowerInvariant();
                string flow = GetScalar(map, "flow");
                bool skipCertVerify = GetBool(map, "skip-cert-verify");

                string publicKey = GetScalar(map, "public-key");
                string shortId = string.Empty;
                string security = tlsEnabled ? "tls" : "none";

                if (TryGetMapValue(map, "reality-opts", out YamlNode? realityNode) &&
                    realityNode is YamlMappingNode realityMap)
                {
                    publicKey = GetScalar(realityMap, "public-key");
                    shortId = GetScalar(realityMap, "short-id");
                    if (!string.IsNullOrWhiteSpace(publicKey))
                    {
                        security = "reality";
                    }
                }

                string path = string.Empty;
                string host = string.Empty;
                string serviceName = string.Empty;

                if (TryGetMapValue(map, "ws-opts", out YamlNode? wsNode) && wsNode is YamlMappingNode wsMap)
                {
                    path = GetScalar(wsMap, "path");
                    if (TryGetMapValue(wsMap, "headers", out YamlNode? headersNode) &&
                        headersNode is YamlMappingNode headersMap)
                    {
                        host = GetScalar(headersMap, "Host");
                    }
                }

                if (TryGetMapValue(map, "grpc-opts", out YamlNode? grpcNode) && grpcNode is YamlMappingNode grpcMap)
                {
                    serviceName = GetScalar(grpcMap, "grpc-service-name");
                }

                var alpn = new List<string>();
                if (TryGetMapValue(map, "alpn", out YamlNode? alpnNode) && alpnNode is YamlSequenceNode alpnSeq)
                {
                    foreach (YamlNode child in alpnSeq.Children)
                    {
                        if (child is YamlScalarNode scalar && !string.IsNullOrWhiteSpace(scalar.Value))
                        {
                            alpn.Add(scalar.Value);
                        }
                    }
                }

                nodes.Add(new VlessNode
                {
                    Protocol = normalizedProto,
                    Name = GetScalar(map, "name", $"{server}:{port}"),
                    Server = server,
                    Port = port,
                    Uuid = uuid,
                    Password = password,
                    Method = string.IsNullOrWhiteSpace(method) ? "aes-256-gcm" : method,
                    AlterId = int.TryParse(GetScalar(map, "alterId"), out int aid) ? aid : 0,
                    Obfs = GetScalar(map, "obfs"),
                    ObfsPassword = GetScalar(map, "obfs-password"),
                    CongestionControl = GetScalar(map, "congestion-controller", "bbr"),
                    PrivateKey = privateKey,
                    LocalAddress = GetScalar(map, "ip", "10.0.0.2/32"),
                    Mtu = int.TryParse(GetScalar(map, "mtu"), out int mtu) && mtu > 0 ? mtu : 1280,
                    Flow = flow,
                    Network = network,
                    Security = normalizedProto == "wireguard" ? "none" : security,
                    Sni = sni,
                    Fingerprint = fp,
                    PublicKey = publicKey,
                    ShortId = shortId,
                    Path = path,
                    Host = host,
                    ServiceName = serviceName,
                    Alpn = alpn,
                    AllowInsecure = skipCertVerify,
                    PacketEncoding = "xudp"
                });
            }
        }
        catch
        {
            return new List<VlessNode>();
        }

        return nodes;
    }

    private static bool LooksLikeWireGuardConf(string text) =>
        text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) &&
        text.Contains("[Peer]", StringComparison.OrdinalIgnoreCase);

    public static VlessNode? ParseWireGuardConf(string confText, string? defaultName = null)
    {
        if (!LooksLikeWireGuardConf(confText))
        {
            return null;
        }

        string section = string.Empty;
        string privateKey = string.Empty;
        string address = "10.0.0.2/32";
        string peerPublicKey = string.Empty;
        string endpoint = string.Empty;
        int mtu = 1280;
        bool hasAwg = false;

        foreach (string rawLine in confText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line.ToLowerInvariant();
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string k = line[..eq].Trim().ToLowerInvariant();
            string v = line[(eq + 1)..].Trim();

            if (k is "jc" or "jmin" or "jmax" or "s1" or "s2" or "h1" or "h2" or "h3" or "h4")
            {
                hasAwg = true;
            }

            if (section == "[interface]")
            {
                if (k == "privatekey") privateKey = v;
                else if (k == "address") address = v.Split(',')[0].Trim();
                else if (k == "mtu" && int.TryParse(v, out int m) && m > 0) mtu = m;
            }
            else if (section == "[peer]")
            {
                if (k == "publickey") peerPublicKey = v;
                else if (k == "endpoint") endpoint = v;
            }
        }

        if (string.IsNullOrWhiteSpace(privateKey) || string.IsNullOrWhiteSpace(peerPublicKey) || string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        int lastColon = endpoint.LastIndexOf(':');
        if (lastColon <= 0)
        {
            return null;
        }

        string host = endpoint[..lastColon].Trim('[', ']');
        int port = int.TryParse(endpoint[(lastColon + 1)..], out int p) && p > 0 ? p : 51820;

        return new VlessNode
        {
            Protocol = "wireguard",
            Name = string.IsNullOrWhiteSpace(defaultName) ? $"WG {host}:{port}" : defaultName,
            Server = host,
            Port = port,
            PrivateKey = privateKey,
            PublicKey = peerPublicKey,
            LocalAddress = address.Contains('/') ? address : $"{address}/32",
            Mtu = mtu,
            HasAmneziaWgParams = hasAwg,
            Security = "none",
            Network = "udp"
        };
    }

    private static VlessNode? ParseVmessUri(string uriText)
    {
        try
        {
            string b64 = uriText["vmess://".Length..].Trim();
            string? json = DecodeBase64Loose(b64);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string server = GetJsonStr(root, "add");
            string uuid = GetJsonStr(root, "id");
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(uuid))
            {
                return null;
            }

            int port = GetJsonInt(root, "port", 443);
            string tls = GetJsonStr(root, "tls").ToLowerInvariant();
            string net = GetJsonStr(root, "net", "tcp").ToLowerInvariant();

            return new VlessNode
            {
                Protocol = "vmess",
                Name = GetJsonStr(root, "ps", $"{server}:{port}"),
                Server = server,
                Port = port,
                Uuid = uuid,
                AlterId = GetJsonInt(root, "aid", 0),
                Network = string.IsNullOrWhiteSpace(net) ? "tcp" : net,
                Security = tls == "tls" ? "tls" : "none",
                Sni = GetJsonStr(root, "sni"),
                Host = GetJsonStr(root, "host"),
                Path = GetJsonStr(root, "path"),
                Fingerprint = GetJsonStr(root, "fp", "chrome")
            };
        }
        catch
        {
            return null;
        }
    }

    private static VlessNode? ParseTrojanUri(string uriText)
    {
        if (!Uri.TryCreate(uriText.Trim(), UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrWhiteSpace(uri.Host) || string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            return null;
        }

        Dictionary<string, string> query = ParseQuery(uri.Query);
        string name = uri.Fragment.Length > 1 ? Uri.UnescapeDataString(uri.Fragment[1..]) : $"{uri.Host}:{uri.Port}";
        string security = GetQuery(query, "security", "tls").ToLowerInvariant();
        string alpnRaw = GetQuery(query, "alpn");
        string allowInsecureRaw = GetQuery(query, "allowInsecure");

        return new VlessNode
        {
            Protocol = "trojan",
            Name = name,
            Server = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 443,
            Password = Uri.UnescapeDataString(uri.UserInfo),
            Network = GetQuery(query, "type", "tcp").ToLowerInvariant(),
            Security = string.IsNullOrWhiteSpace(security) ? "tls" : security,
            Sni = GetQuery(query, "sni"),
            Fingerprint = GetQuery(query, "fp", "chrome"),
            Path = GetQuery(query, "path"),
            Host = GetQuery(query, "host"),
            ServiceName = GetQuery(query, "serviceName"),
            Alpn = string.IsNullOrWhiteSpace(alpnRaw) ? new List<string>() : alpnRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            AllowInsecure = allowInsecureRaw == "1" || allowInsecureRaw.Equals("true", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static VlessNode? ParseShadowsocksUri(string uriText)
    {
        try
        {
            string body = uriText["ss://".Length..].Trim();
            string name = string.Empty;
            int hashIdx = body.IndexOf('#');
            if (hashIdx >= 0)
            {
                name = Uri.UnescapeDataString(body[(hashIdx + 1)..]);
                body = body[..hashIdx];
            }

            int queryIdx = body.IndexOf('?');
            if (queryIdx >= 0)
            {
                body = body[..queryIdx];
            }

            string method = "aes-256-gcm";
            string password = string.Empty;
            string host = string.Empty;
            int port = 443;

            int atIdx = body.LastIndexOf('@');
            if (atIdx > 0)
            {
                string userPart = body[..atIdx];
                string hostPart = body[(atIdx + 1)..];
                string decodedUser = userPart.Contains(':') ? Uri.UnescapeDataString(userPart) : (DecodeBase64Loose(userPart) ?? userPart);
                int colon = decodedUser.IndexOf(':');
                if (colon > 0)
                {
                    method = decodedUser[..colon];
                    password = decodedUser[(colon + 1)..];
                }

                int hpColon = hostPart.LastIndexOf(':');
                if (hpColon > 0)
                {
                    host = hostPart[..hpColon].Trim('[', ']');
                    port = int.TryParse(hostPart[(hpColon + 1)..], out int p) && p > 0 ? p : 443;
                }
            }
            else
            {
                string? decoded = DecodeBase64Loose(body);
                if (!string.IsNullOrWhiteSpace(decoded) && decoded.Contains('@'))
                {
                    return ParseShadowsocksUri($"ss://{decoded}#{Uri.EscapeDataString(name)}");
                }
            }

            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(password))
            {
                return null;
            }

            return new VlessNode
            {
                Protocol = "shadowsocks",
                Name = string.IsNullOrWhiteSpace(name) ? $"{host}:{port}" : name,
                Server = host,
                Port = port,
                Method = method,
                Password = password,
                Security = "none",
                Network = "tcp"
            };
        }
        catch
        {
            return null;
        }
    }

    private static VlessNode? ParseHysteria2Uri(string uriText)
    {
        string normalized = uriText.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
            ? "hysteria2://" + uriText["hy2://".Length..]
            : uriText;

        if (!Uri.TryCreate(normalized.Trim(), UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        Dictionary<string, string> query = ParseQuery(uri.Query);
        string name = uri.Fragment.Length > 1 ? Uri.UnescapeDataString(uri.Fragment[1..]) : $"{uri.Host}:{uri.Port}";
        string insecureRaw = GetQuery(query, "insecure");

        return new VlessNode
        {
            Protocol = "hysteria2",
            Name = name,
            Server = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 443,
            Password = Uri.UnescapeDataString(uri.UserInfo),
            Obfs = GetQuery(query, "obfs"),
            ObfsPassword = GetQuery(query, "obfs-password"),
            Sni = GetQuery(query, "sni"),
            AllowInsecure = insecureRaw == "1" || insecureRaw.Equals("true", StringComparison.OrdinalIgnoreCase),
            Security = "tls",
            Network = "udp"
        };
    }

    private static VlessNode? ParseTuicUri(string uriText)
    {
        if (!Uri.TryCreate(uriText.Trim(), UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        string userInfo = Uri.UnescapeDataString(uri.UserInfo);
        int colon = userInfo.IndexOf(':');
        if (colon <= 0)
        {
            return null;
        }

        Dictionary<string, string> query = ParseQuery(uri.Query);
        string name = uri.Fragment.Length > 1 ? Uri.UnescapeDataString(uri.Fragment[1..]) : $"{uri.Host}:{uri.Port}";
        string alpnRaw = GetQuery(query, "alpn");
        string insecureRaw = GetQuery(query, "allow_insecure");

        return new VlessNode
        {
            Protocol = "tuic",
            Name = name,
            Server = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 443,
            Uuid = userInfo[..colon],
            Password = userInfo[(colon + 1)..],
            CongestionControl = GetQuery(query, "congestion_control", "bbr"),
            Sni = GetQuery(query, "sni"),
            Alpn = string.IsNullOrWhiteSpace(alpnRaw) ? new List<string>() : alpnRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            AllowInsecure = insecureRaw == "1" || insecureRaw.Equals("true", StringComparison.OrdinalIgnoreCase),
            Security = "tls",
            Network = "udp"
        };
    }

    private static VlessNode? ParseWireGuardUri(string uriText)
    {
        if (!Uri.TryCreate(uriText.Trim(), UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        Dictionary<string, string> query = ParseQuery(uri.Query);
        string privateKey = Uri.UnescapeDataString(uri.UserInfo);
        string pubKey = GetQuery(query, "publickey");
        if (string.IsNullOrWhiteSpace(privateKey) || string.IsNullOrWhiteSpace(pubKey))
        {
            return null;
        }

        string name = uri.Fragment.Length > 1 ? Uri.UnescapeDataString(uri.Fragment[1..]) : $"WG {uri.Host}:{uri.Port}";
        return new VlessNode
        {
            Protocol = "wireguard",
            Name = name,
            Server = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 51820,
            PrivateKey = privateKey,
            PublicKey = pubKey,
            LocalAddress = GetQuery(query, "address", "10.0.0.2/32").Split(',')[0].Trim(),
            Reserved = GetQuery(query, "reserved"),
            Mtu = int.TryParse(GetQuery(query, "mtu"), out int m) && m > 0 ? m : 1280,
            Security = "none",
            Network = "udp"
        };
    }

    private static string? DecodeBase64Loose(string raw)
    {
        string normalized = raw.Replace("\r", string.Empty).Replace("\n", string.Empty)
            .Replace('-', '+').Replace('_', '/').Trim();
        int rem = normalized.Length % 4;
        if (rem != 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - rem), '=');
        }
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
        }
        catch
        {
            return null;
        }
    }

    private static string GetJsonStr(JsonElement el, string prop, string fallback = "") =>
        el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String
            ? (val.GetString() ?? fallback)
            : (el.TryGetProperty(prop, out val) && val.ValueKind == JsonValueKind.Number ? val.ToString() : fallback);

    private static int GetJsonInt(JsonElement el, string prop, int fallback)
    {
        if (!el.TryGetProperty(prop, out JsonElement val)) return fallback;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num)) return num;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out int parsed)) return parsed;
        return fallback;
    }

    private static bool LooksLikeClashYaml(string text) =>
        text.Contains("proxies:", StringComparison.Ordinal) ||
        text.StartsWith("port:", StringComparison.Ordinal) ||
        text.StartsWith("mixed-port:", StringComparison.Ordinal);

    private static string? TryDecodeBase64(string text)
    {
        if (text.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        string? decoded = DecodeBase64Loose(text);
        if (string.IsNullOrWhiteSpace(decoded))
        {
            return null;
        }

        return decoded.Contains("://", StringComparison.Ordinal) ||
               decoded.Contains("proxies:", StringComparison.Ordinal)
            ? decoded
            : null;
    }

    private static Dictionary<string, string> ParseQuery(string rawQuery)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return result;
        }

        string trimmed = rawQuery.TrimStart('?');
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = pair.IndexOf('=');
            if (idx <= 0)
            {
                continue;
            }

            string key = Uri.UnescapeDataString(pair[..idx]);
            string val = Uri.UnescapeDataString(pair[(idx + 1)..]);
            result[key] = val;
        }

        return result;
    }

    private static string GetQuery(Dictionary<string, string> query, string key, string fallback = "") =>
        query.TryGetValue(key, out string? value) && !string.IsNullOrEmpty(value) ? value : fallback;

    private static bool TryGetMapValue(YamlMappingNode map, string key, out YamlNode? value)
    {
        foreach (KeyValuePair<YamlNode, YamlNode> entry in map.Children)
        {
            if (entry.Key is YamlScalarNode scalar &&
                string.Equals(scalar.Value, key, StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string GetScalar(YamlMappingNode map, string key, string fallback = "") =>
        TryGetMapValue(map, key, out YamlNode? node) && node is YamlScalarNode scalar && scalar.Value != null
            ? scalar.Value
            : fallback;

    private static bool GetBool(YamlMappingNode map, string key)
    {
        string raw = GetScalar(map, key);
        return raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1";
    }
}
