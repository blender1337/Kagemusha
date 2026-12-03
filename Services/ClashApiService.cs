using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Kagemusha.Models;

namespace Kagemusha.Services;

public sealed class ClashApiService : IDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource? _wsCts;
    private HttpClient? _apiClient;
    private int _port;
    private string _secret = string.Empty;

    public event Action<long, long>? TrafficTick;

    public void Start(int port, string secret)
    {
        Stop();

        lock (_sync)
        {
            _port = port;
            _secret = secret;
            _apiClient = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            if (!string.IsNullOrEmpty(secret))
            {
                _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            }

            _wsCts = new CancellationTokenSource();
            CancellationToken ct = _wsCts.Token;
            _ = Task.Run(() => TrafficLoopAsync(port, secret, ct), ct);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        HttpClient? client;

        lock (_sync)
        {
            cts = _wsCts;
            _wsCts = null;
            client = _apiClient;
            _apiClient = null;
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation race.
            }
            cts.Dispose();
        }

        client?.Dispose();
    }

    public async Task<List<ActiveConnection>> GetConnectionsAsync(CancellationToken cancellationToken = default)
    {
        HttpClient? client;
        int port;
        lock (_sync)
        {
            client = _apiClient;
            port = _port;
        }

        if (client == null || port <= 0)
        {
            return new List<ActiveConnection>();
        }

        string json = await client.GetStringAsync($"http://127.0.0.1:{port}/connections", cancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);

        var result = new List<ActiveConnection>();
        if (!doc.RootElement.TryGetProperty("connections", out JsonElement conns) ||
            conns.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in conns.EnumerateArray())
        {
            string id = item.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
            long upload = item.TryGetProperty("upload", out JsonElement upEl) ? upEl.GetInt64() : 0;
            long download = item.TryGetProperty("download", out JsonElement dlEl) ? dlEl.GetInt64() : 0;
            string rule = item.TryGetProperty("rule", out JsonElement ruleEl) ? ruleEl.GetString() ?? string.Empty : string.Empty;

            string outbound = "direct";
            if (item.TryGetProperty("chains", out JsonElement chainsEl) &&
                chainsEl.ValueKind == JsonValueKind.Array &&
                chainsEl.GetArrayLength() > 0)
            {
                outbound = chainsEl[0].GetString() ?? "direct";
            }

            string host = string.Empty;
            string destIp = string.Empty;
            string destPort = string.Empty;
            string network = "tcp";
            string processPath = string.Empty;

            if (item.TryGetProperty("metadata", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object)
            {
                host = GetStringProp(meta, "host");
                destIp = GetStringProp(meta, "destinationIP");
                destPort = GetStringProp(meta, "destinationPort");
                network = GetStringProp(meta, "network", "tcp");
                processPath = GetStringProp(meta, "processPath");
            }

            string procName = string.IsNullOrWhiteSpace(processPath)
                ? string.Empty
                : Path.GetFileName(processPath);

            string destination = string.IsNullOrWhiteSpace(destPort) ? destIp : $"{destIp}:{destPort}";
            string targetHost = string.IsNullOrWhiteSpace(host)
                ? destination
                : (string.IsNullOrWhiteSpace(destPort) ? host : $"{host}:{destPort}");

            result.Add(new ActiveConnection
            {
                Id = id,
                ProcessName = procName,
                ProcessPath = processPath,
                Host = targetHost,
                Destination = destination,
                Network = network.ToUpperInvariant(),
                Rule = string.IsNullOrWhiteSpace(rule) ? "final" : rule,
                Outbound = outbound,
                DownloadBytes = download,
                UploadBytes = upload
            });
        }

        return result;
    }

    public async Task CloseConnectionAsync(string id)
    {
        HttpClient? client;
        int port;
        lock (_sync)
        {
            client = _apiClient;
            port = _port;
        }

        if (client == null || string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        try
        {
            await client.DeleteAsync($"http://127.0.0.1:{port}/connections/{Uri.EscapeDataString(id)}");
        }
        catch
        {
            // Ignore closed socket errors.
        }
    }

    public async Task<bool> SelectOutboundAsync(
        string selectorTag,
        string targetTag,
        CancellationToken cancellationToken = default)
    {
        HttpClient? client;
        int port;
        lock (_sync)
        {
            client = _apiClient;
            port = _port;
        }

        if (client == null || port <= 0 || string.IsNullOrWhiteSpace(selectorTag) || string.IsNullOrWhiteSpace(targetTag))
        {
            return false;
        }

        try
        {
            string payload = JsonSerializer.Serialize(new { name = targetTag });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await client.PutAsync(
                $"http://127.0.0.1:{port}/proxies/{Uri.EscapeDataString(selectorTag)}",
                content,
                cancellationToken);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> GetActiveUrlTestNodeTagAsync(CancellationToken cancellationToken = default)
    {
        HttpClient? client;
        int port;
        lock (_sync)
        {
            client = _apiClient;
            port = _port;
        }

        if (client == null || port <= 0)
        {
            return null;
        }

        foreach (string groupTag in new[] { "auto-urltest", "proxy" })
        {
            try
            {
                using HttpResponseMessage resp = await client.GetAsync(
                    $"http://127.0.0.1:{port}/proxies/{Uri.EscapeDataString(groupTag)}",
                    cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                string json = await resp.Content.ReadAsStringAsync(cancellationToken);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("now", out JsonElement nowEl) &&
                    nowEl.ValueKind == JsonValueKind.String)
                {
                    return nowEl.GetString();
                }
            }
            catch
            {
                // Ignore transient API errors.
            }
        }

        return null;
    }

    public async Task<int> MeasureProxyDelayAsync(
        string outboundTag = "proxy",
        int timeoutMs = 4000,
        CancellationToken cancellationToken = default)
    {
        HttpClient? client;
        int port;
        lock (_sync)
        {
            client = _apiClient;
            port = _port;
        }

        if (client == null || port <= 0)
        {
            return -1;
        }

        try
        {
            string url =
                $"http://127.0.0.1:{port}/proxies/{Uri.EscapeDataString(outboundTag)}/delay?timeout={timeoutMs}&url={Uri.EscapeDataString("https://cp.cloudflare.com/generate_204")}";
            using var resp = await client.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                return -1;
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("delay", out JsonElement delayEl) &&
                delayEl.TryGetInt32(out int ms))
            {
                return ms;
            }
        }
        catch
        {
            // Delay check timed out or failed.
        }

        return -1;
    }

    public async Task<(string Ip, string Location)> FetchExitIpAsync(
        int proxyPort,
        CancellationToken cancellationToken = default)
    {
        var handler = new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
            UseProxy = true
        };

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };

        try
        {
            string body = await client.GetStringAsync("https://ipwho.is/", cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;

            bool ok = !root.TryGetProperty("success", out JsonElement succEl) || succEl.GetBoolean();
            if (ok && root.TryGetProperty("ip", out JsonElement ipEl))
            {
                string ip = ipEl.GetString() ?? "—";
                string country = GetStringProp(root, "country");
                string city = GetStringProp(root, "city");
                string loc = string.Join(", ", new[] { country, city }.Where(s => !string.IsNullOrWhiteSpace(s)));
                return (ip, string.IsNullOrWhiteSpace(loc) ? "Неизвестно" : loc);
            }
        }
        catch
        {
            // Fall through to secondary endpoint.
        }

        try
        {
            string body = await client.GetStringAsync(
                "http://ip-api.com/json/?fields=status,country,city,query",
                cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            string ip = GetStringProp(root, "query", "—");
            string country = GetStringProp(root, "country");
            string city = GetStringProp(root, "city");
            string loc = string.Join(", ", new[] { country, city }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return (ip, string.IsNullOrWhiteSpace(loc) ? "Неизвестно" : loc);
        }
        catch
        {
            return ("Ошибка", "Не удалось проверить");
        }
    }

    private async Task TrafficLoopAsync(int port, string secret, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                string tokenQuery = string.IsNullOrEmpty(secret)
                    ? string.Empty
                    : $"?token={Uri.EscapeDataString(secret)}";
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/traffic{tokenQuery}"), ct);

                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    WebSocketReceiveResult res = await ws.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    string line = Encoding.UTF8.GetString(buffer, 0, res.Count).Trim();
                    if (string.IsNullOrEmpty(line))
                    {
                        continue;
                    }

                    using JsonDocument doc = JsonDocument.Parse(line);
                    long up = doc.RootElement.TryGetProperty("up", out JsonElement upEl) ? upEl.GetInt64() : 0;
                    long down = doc.RootElement.TryGetProperty("down", out JsonElement dnEl) ? dnEl.GetInt64() : 0;
                    TrafficTick?.Invoke(up, down);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Wait briefly while sing-box starts up or recovers.
            }

            try
            {
                await Task.Delay(750, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static string GetStringProp(JsonElement element, string name, string fallback = "") =>
        element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? fallback
            : fallback;

    public void Dispose() => Stop();
}
