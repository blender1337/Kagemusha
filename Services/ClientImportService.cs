using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kagemusha.Models;

namespace Kagemusha.Services;

public sealed record ClientImportResult(
    List<VlessNode> Nodes,
    List<string> SubscriptionUrls,
    List<string> DetectedClients);

public static partial class ClientImportService
{
    [GeneratedRegex(@"(?:vless|vmess|trojan|ss|hy2|hysteria2|tuic|wireguard|wg)://[^\s""'<>\\]+", RegexOptions.IgnoreCase)]
    private static partial Regex NodeUriRegex();

    [GeneratedRegex(@"https?://[^\s""'<>\\]+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    public static ClientImportResult ScanInstalledClients()
    {
        var nodes = new List<VlessNode>();
        var subUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var targets = new (string ClientName, string[] Dirs)[]
        {
            ("v2rayN", new[]
            {
                Path.Combine(appData, "v2rayN"),
                Path.Combine(localAppData, "v2rayN"),
                @"C:\v2rayN",
                @"D:\v2rayN"
            }),
            ("Nekoray / Nekobox / Throne", new[]
            {
                Path.Combine(appData, "nekoray"),
                Path.Combine(appData, "nekobox"),
                Path.Combine(appData, "Throne"),
                @"C:\nekoray",
                @"D:\nekoray"
            }),
            ("Hiddify", new[]
            {
                Path.Combine(appData, "Hiddify"),
                Path.Combine(appData, "hiddify-next"),
                Path.Combine(localAppData, "Hiddify")
            }),
            ("Clash Verge / FlClash", new[]
            {
                Path.Combine(appData, "io.github.clash-verge-rev.clash-verge-rev"),
                Path.Combine(appData, "clash-verge"),
                Path.Combine(appData, "FlClash"),
                Path.Combine(userProfile, ".config", "clash")
            }),
            ("AmneziaVPN", new[]
            {
                Path.Combine(appData, "AmneziaVPN"),
                Path.Combine(appData, "AmneziaVPN.ORG"),
                Path.Combine(localAppData, "AmneziaVPN")
            })
        };

        foreach ((string clientName, string[] dirs) in targets)
        {
            foreach (string dir in dirs.Where(Directory.Exists))
            {
                clients.Add(clientName);
                ScanDirectory(dir, nodes, subUrls);
            }
        }

        return new ClientImportResult(nodes, subUrls.ToList(), clients.OrderBy(x => x).ToList());
    }

    public static (List<VlessNode> Nodes, List<string> SubscriptionUrls) ImportFromFile(string filePath)
    {
        var nodes = new List<VlessNode>();
        var subUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(filePath))
        {
            return (nodes, new List<string>());
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        string text = ReadFileBestEffort(filePath);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (nodes, new List<string>());
        }

        if (ext == ".conf")
        {
            VlessNode? wg = SubscriptionService.ParseWireGuardConf(text, Path.GetFileNameWithoutExtension(filePath));
            if (wg != null) nodes.Add(wg);
        }
        else if (ext is ".yaml" or ".yml")
        {
            nodes.AddRange(SubscriptionService.ParseClashYaml(text));
            ExtractSubscriptionUrls(text, subUrls);
        }
        else if (ext == ".json")
        {
            ExtractFromJson(text, nodes, subUrls);
            ExtractUrisFromText(text, nodes);
        }
        else
        {
            List<VlessNode> parsed = SubscriptionService.ParseSubscriptionContent(text);
            nodes.AddRange(parsed);
            if (nodes.Count == 0)
            {
                ExtractUrisFromText(text, nodes);
            }
        }

        return (nodes, subUrls.ToList());
    }

    private static void ScanDirectory(string rootDir, List<VlessNode> nodes, HashSet<string> subUrls)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(rootDir, "*.*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    return ext is ".json" or ".yaml" or ".yml" or ".conf" or ".txt" or ".db";
                })
                .Take(120);
        }
        catch
        {
            return;
        }

        foreach (string file in files)
        {
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length == 0 || fi.Length > 8 * 1024 * 1024)
                {
                    continue;
                }

                string ext = fi.Extension.ToLowerInvariant();
                if (ext == ".db")
                {
                    string raw = ReadFileBestEffort(file);
                    ExtractUrisFromText(raw, nodes);
                    ExtractSubscriptionUrls(raw, subUrls);
                    continue;
                }

                (List<VlessNode> fileNodes, List<string> fileSubs) = ImportFromFile(file);
                nodes.AddRange(fileNodes);
                foreach (string s in fileSubs)
                {
                    subUrls.Add(s);
                }
            }
            catch
            {
            }
        }
    }

    private static void ExtractFromJson(string json, List<VlessNode> nodes, HashSet<string> subUrls)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("outbounds", out JsonElement outbounds) &&
                outbounds.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement ob in outbounds.EnumerateArray())
                {
                    VlessNode? node = ParseSingBoxOutbound(ob);
                    if (node != null)
                    {
                        nodes.Add(node);
                    }
                }
            }
            ExtractSubscriptionUrls(json, subUrls);
        }
        catch
        {
        }
    }

    private static VlessNode? ParseSingBoxOutbound(JsonElement ob)
    {
        if (ob.ValueKind != JsonValueKind.Object) return null;
        string type = ob.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "").ToLowerInvariant() : "";
        if (type is not ("vless" or "vmess" or "trojan" or "shadowsocks" or "hysteria2" or "tuic" or "wireguard"))
        {
            return null;
        }

        string server = ob.TryGetProperty("server", out var sEl) ? (sEl.GetString() ?? "") : "";
        if (string.IsNullOrWhiteSpace(server)) return null;

        int port = ob.TryGetProperty("server_port", out var pEl) && pEl.TryGetInt32(out int p) ? p : 443;
        string tag = ob.TryGetProperty("tag", out var tagEl) ? (tagEl.GetString() ?? "") : $"{server}:{port}";
        string uuid = ob.TryGetProperty("uuid", out var uEl) ? (uEl.GetString() ?? "") : "";
        string password = ob.TryGetProperty("password", out var pwEl) ? (pwEl.GetString() ?? "") : "";
        string method = ob.TryGetProperty("method", out var mEl) ? (mEl.GetString() ?? "aes-256-gcm") : "aes-256-gcm";
        string privKey = ob.TryGetProperty("private_key", out var pkEl) ? (pkEl.GetString() ?? "") : "";
        string peerKey = ob.TryGetProperty("peer_public_key", out var ppkEl) ? (ppkEl.GetString() ?? "") : "";

        string sni = "";
        string security = "none";
        string pubKey = peerKey;
        string shortId = "";
        string fp = "chrome";
        bool insecure = false;

        if (ob.TryGetProperty("tls", out var tlsEl) && tlsEl.ValueKind == JsonValueKind.Object)
        {
            bool enabled = tlsEl.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == JsonValueKind.True;
            if (enabled)
            {
                security = "tls";
                sni = tlsEl.TryGetProperty("server_name", out var snEl) ? (snEl.GetString() ?? "") : "";
                insecure = tlsEl.TryGetProperty("insecure", out var inEl) && inEl.ValueKind == JsonValueKind.True;
                if (tlsEl.TryGetProperty("utls", out var utEl) && utEl.TryGetProperty("fingerprint", out var fpEl))
                {
                    fp = fpEl.GetString() ?? "chrome";
                }
                if (tlsEl.TryGetProperty("reality", out var rEl) && rEl.TryGetProperty("enabled", out var renEl) && renEl.ValueKind == JsonValueKind.True)
                {
                    security = "reality";
                    pubKey = rEl.TryGetProperty("public_key", out var rpkEl) ? (rpkEl.GetString() ?? "") : "";
                    shortId = rEl.TryGetProperty("short_id", out var sidEl) ? (sidEl.GetString() ?? "") : "";
                }
            }
        }

        return new VlessNode
        {
            Protocol = type,
            Name = string.IsNullOrWhiteSpace(tag) || tag == "proxy" ? $"{type.ToUpperInvariant()} {server}:{port}" : tag,
            Server = server,
            Port = port,
            Uuid = uuid,
            Password = password,
            Method = method,
            PrivateKey = privKey,
            PublicKey = pubKey,
            ShortId = shortId,
            Sni = sni,
            Fingerprint = fp,
            Security = security,
            AllowInsecure = insecure
        };
    }

    private static void ExtractUrisFromText(string text, List<VlessNode> nodes)
    {
        foreach (Match match in NodeUriRegex().Matches(text))
        {
            VlessNode? node = SubscriptionService.ParseAnyNodeUri(match.Value);
            if (node != null)
            {
                nodes.Add(node);
            }
        }
    }

    private static void ExtractSubscriptionUrls(string text, HashSet<string> subUrls)
    {
        foreach (Match match in HttpUrlRegex().Matches(text))
        {
            string url = match.Value.TrimEnd('"', '\'', ',', ';', ')', ']');
            if (url.Contains("sub", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("clash", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("token=", StringComparison.OrdinalIgnoreCase))
            {
                if (!url.Contains("github.com", StringComparison.OrdinalIgnoreCase) &&
                    !url.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
                {
                    subUrls.Add(url);
                }
            }
        }
    }

    private static string ReadFileBestEffort(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }
}
