using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Kagemusha.Models;

namespace Kagemusha.Services;

public static class PingService
{
    public static async Task<int> MeasureTcpLatencyAsync(
        string host,
        int port,
        int timeoutMs = 2500,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0 || host == "0.0.0.0")
        {
            return -1;
        }

        var sw = Stopwatch.StartNew();
        using var client = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await client.ConnectAsync(host, port, timeoutCts.Token);
            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return -1;
        }
    }

    public static async Task PingAllAsync(
        IEnumerable<VlessNode> nodes,
        CancellationToken cancellationToken = default)
    {
        using var gate = new SemaphoreSlim(8);
        var tasks = nodes.Select(async node =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                node.PingMs = await MeasureTcpLatencyAsync(node.Server, node.Port, 2500, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    public static async Task UrlTestAllAsync(
        IList<VlessNode> nodes,
        string singBoxExePath,
        CancellationToken cancellationToken = default)
    {
        List<VlessNode> valid = nodes.Where(n => !SubscriptionService.IsPlaceholderNode(n)).ToList();
        if (valid.Count == 0 || !File.Exists(singBoxExePath))
        {
            await PingAllAsync(nodes, cancellationToken);
            return;
        }

        int apiPort = FindFreePort();
        string tempDir = Path.Combine(Path.GetTempPath(), $"kagemusha_urltest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "urltest.json");

        var tagMap = new Dictionary<VlessNode, string>();
        var outbounds = new List<object>();
        for (int i = 0; i < valid.Count; i++)
        {
            string tag = $"node-{i}";
            tagMap[valid[i]] = tag;
            outbounds.Add(SingBoxConfigBuilder.BuildVlessOutboundPublic(valid[i], tag));
        }

        outbounds.Add(new Dictionary<string, object?> { ["type"] = "direct", ["tag"] = "direct" });

        var config = new Dictionary<string, object?>
        {
            ["log"] = new Dictionary<string, object?> { ["level"] = "error" },
            ["outbounds"] = outbounds,
            ["experimental"] = new Dictionary<string, object?>
            {
                ["clash_api"] = new Dictionary<string, object?>
                {
                    ["external_controller"] = $"127.0.0.1:{apiPort}"
                }
            }
        };

        string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = false });
        await File.WriteAllTextAsync(cfgPath, json, cancellationToken);

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = singBoxExePath,
                Arguments = $"run -c \"{cfgPath}\"",
                WorkingDirectory = Path.GetDirectoryName(singBoxExePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            proc = Process.Start(psi);
            if (proc == null)
            {
                await PingAllAsync(nodes, cancellationToken);
                return;
            }

            await Task.Delay(450, cancellationToken);

            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromMilliseconds(4500)
            };

            using var gate = new SemaphoreSlim(6);
            var tasks = valid.Select(async node =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    string tag = tagMap[node];
                    string url = $"http://127.0.0.1:{apiPort}/proxies/{Uri.EscapeDataString(tag)}/delay?timeout=3500&url=https%3A%2F%2Fcp.cloudflare.com%2Fgenerate_204";
                    string resp = await http.GetStringAsync(url, cancellationToken);
                    using JsonDocument doc = JsonDocument.Parse(resp);
                    if (doc.RootElement.TryGetProperty("delay", out JsonElement delayEl) &&
                        delayEl.TryGetInt32(out int delay) &&
                        delay > 0)
                    {
                        node.PingMs = delay;
                    }
                    else
                    {
                        node.PingMs = -1;
                    }
                }
                catch
                {
                    node.PingMs = -1;
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);
        }
        finally
        {
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }

            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static VlessNode? SelectBestNode(IEnumerable<VlessNode> nodes) =>
        nodes.Where(n => n.PingMs is >= 0)
            .OrderBy(n => n.PingMs!.Value)
            .FirstOrDefault();
}
