using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using Kagemusha.Models;

namespace Kagemusha.Services;

public static class NetworkEnvironmentService
{
    private static readonly HashSet<string> AntiCheatProcessSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "vgtray",
        "vgc",
        "faceitclient",
        "faceitservice",
        "EasyAntiCheat",
        "EasyAntiCheat_EOS",
        "BEService"
    };

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string? GetCurrentWifiSsid()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = "wlan show interfaces",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) &&
                    !line.StartsWith("BSSID", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = line.IndexOf(':');
                    if (colon >= 0 && colon + 1 < line.Length)
                    {
                        string ssid = line[(colon + 1)..].Trim();
                        if (!string.IsNullOrWhiteSpace(ssid))
                        {
                            return ssid;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    public static async Task<bool> CheckCaptivePortalAsync(CancellationToken ct = default)
    {
        if (!NetworkInterface.GetIsNetworkAvailable())
        {
            return false;
        }

        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(2500)
            };

            using HttpResponseMessage resp = await client.GetAsync("http://cp.cloudflare.com/generate_204", ct);
            if (resp.StatusCode == HttpStatusCode.Redirect ||
                resp.StatusCode == HttpStatusCode.MovedPermanently ||
                resp.StatusCode == HttpStatusCode.TemporaryRedirect ||
                resp.StatusCode == HttpStatusCode.OK)
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    public static List<string> DetectRunningAntiCheats()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (AntiCheatProcessSet.Contains(p.ProcessName))
                    {
                        found.Add(p.ProcessName);
                    }
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
        }
        return found.ToList();
    }

    public static (bool HasWarnings, string TooltipText) BuildRiskSummary(
        AppSettings settings,
        bool externalWinwsRunning,
        bool zapretServiceRunning,
        IReadOnlyList<string> antiCheats,
        string? currentSsid)
    {
        var issues = new List<string>();
        bool isAdmin = IsAdministrator();

        if (!isAdmin && (settings.ConnectionMode == ConnectionMode.Tun || settings.KillSwitch || settings.ZapretEnabled))
        {
            issues.Add(LocalizationService.Pick(
                "Нет прав администратора: TUN, Kill Switch и Zapret могут не запуститься.",
                "Missing Administrator privileges: TUN, Kill Switch and Zapret may fail to start."));
        }

        if ((externalWinwsRunning || zapretServiceRunning) && !settings.AutoPauseZapretService)
        {
            issues.Add(LocalizationService.Pick(
                "Активен сторонний Zapret (WinDivert): возможен срыв VLESS Reality на 443 порту.",
                "External Zapret (WinDivert) is running: may break VLESS Reality handshakes on port 443."));
        }

        if (settings.KillSwitch)
        {
            issues.Add(LocalizationService.Pick(
                "Включён Kill Switch: при обрыве или краше VPN весь трафик блокируется Firewall (есть кнопка «Починить интернет» в Настройках).",
                "Kill Switch is enabled: traffic will be blocked by Firewall if VPN drops (use Repair Network in Settings if stuck)."));
        }

        if (settings.AllowLan)
        {
            issues.Add(LocalizationService.Pick(
                "Открыт Allow LAN (0.0.0.0): в публичном Wi-Fi устройства из сети могут видеть локальный прокси.",
                "Allow LAN (0.0.0.0) is enabled: devices on public Wi-Fi may reach your local proxy."));
        }

        if (antiCheats.Count > 0)
        {
            issues.Add(LocalizationService.Pick(
                $"Обнаружен античит ({string.Join(", ", antiCheats)}): TUN и WinDivert могут конфликтовать с драйвером античита.",
                $"Anti-cheat detected ({string.Join(", ", antiCheats)}): TUN and WinDivert may conflict with kernel anti-cheat drivers."));
        }

        var sb = new StringBuilder();
        if (issues.Count > 0)
        {
            sb.AppendLine(LocalizationService.Pick("Возможные проблемы и риски:", "Potential issues & risks:"));
            foreach (string item in issues)
            {
                sb.AppendLine($"• {item}");
            }
        }
        else
        {
            sb.AppendLine(LocalizationService.Pick("Активных конфликтов не обнаружено.", "No active conflicts detected."));
        }

        sb.AppendLine();
        sb.AppendLine($"{LocalizationService.Pick("Режим", "Mode")}: {(settings.ConnectionMode == ConnectionMode.Tun ? "TUN" : LocalizationService.Pick("Системный прокси", "System Proxy"))} | {LocalizationService.Pick("DNS-щит", "DNS Shield")}: {(settings.EnableDnsShield ? "DoH" : LocalizationService.Pick("Локальный", "Local"))}");
        if (!string.IsNullOrWhiteSpace(currentSsid))
        {
            sb.Append($"{LocalizationService.Pick("Wi-Fi сеть", "Wi-Fi SSID")}: {currentSsid}");
        }

        return (issues.Count > 0, sb.ToString().TrimEnd());
    }

    public static async Task WaitForNetworkReadyAsync(int maxWaitMs = 15000, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs && !ct.IsCancellationRequested)
        {
            try
            {
                if (NetworkInterface.GetIsNetworkAvailable())
                {
                    bool hasGateway = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                     ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                     ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                        .Any(ni => ni.GetIPProperties().GatewayAddresses.Any(g => g.Address != null));
                    if (hasGateway)
                    {
                        return;
                    }
                }
            }
            catch
            {
            }

            await Task.Delay(500, ct);
        }
    }

    public static async Task<bool> VerifyProxyConnectivityAsync(int proxyPort, int timeoutMs = 3000, CancellationToken ct = default)
    {
        string[] probeUrls =
        {
            "https://cp.cloudflare.com/generate_204",
            "https://www.gstatic.com/generate_204"
        };

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(timeoutMs)
            };

            var tasks = probeUrls.Select(async url =>
            {
                try
                {
                    using HttpResponseMessage resp = await client.GetAsync(url, linkedCts.Token);
                    return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 400;
                }
                catch
                {
                    return false;
                }
            }).ToList();

            while (tasks.Count > 0)
            {
                Task<bool> finished = await Task.WhenAny(tasks);
                tasks.Remove(finished);
                if (await finished)
                {
                    linkedCts.Cancel();
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
