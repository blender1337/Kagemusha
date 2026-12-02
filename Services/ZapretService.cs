using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kagemusha.Models;

namespace Kagemusha.Services;

public sealed class ZapretService : IDisposable
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/latest";

    private readonly string _zapretDir;
    private readonly string _versionFilePath;
    private readonly string _vpnExcludeFilePath;
    private readonly object _sync = new();
    private Process? _winwsProcess;
    private IntPtr _jobHandle;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _winwsProcess is { HasExited: false };
            }
        }
    }

    public string CurrentStrategy { get; private set; } = string.Empty;
    public string InstalledVersion => File.Exists(_versionFilePath)
        ? File.ReadAllText(_versionFilePath).Trim()
        : string.Empty;

    public bool IsInstalled => File.Exists(GetWinwsExePath());

    public event Action<bool>? StateChanged;
    public event Action<string>? LogReceived;

    public ZapretService(string dataDirectory)
    {
        _zapretDir = Path.Combine(dataDirectory, "zapret");
        _versionFilePath = Path.Combine(_zapretDir, "version.txt");
        _vpnExcludeFilePath = Path.Combine(_zapretDir, "lists", "kagemusha_vpn_exclude.txt");
        _jobHandle = CreateKillOnCloseJob();
    }

    public string GetWinwsExePath() => Path.Combine(_zapretDir, "bin", "winws.exe");

    public async Task<(bool Updated, string Version)> EnsureUpdatedAsync(
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        using var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Kagemusha/3.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        string json = await http.GetStringAsync(LatestReleaseApiUrl, ct);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out JsonElement tagEl)
            ? tagEl.GetString() ?? "latest"
            : "latest";

        string currentVersion = InstalledVersion;
        if (IsInstalled && string.Equals(currentVersion, tagName, StringComparison.OrdinalIgnoreCase))
        {
            return (false, tagName);
        }

        string? downloadUrl = null;
        if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsEl.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
                string? url = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) &&
                    !string.IsNullOrWhiteSpace(url) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = url;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new InvalidOperationException("В последнем релизе Flowseal/zapret-discord-youtube не найден ZIP-архив.");
        }

        bool wasRunning = IsRunning;
        string prevStrategy = CurrentStrategy;
        if (wasRunning)
        {
            Stop();
        }

        log?.Invoke($"[Zapret] Скачивание обновления {tagName}...");
        string tempZip = Path.Combine(Path.GetTempPath(), $"kagemusha_zapret_{Guid.NewGuid():N}.zip");
        string tempExtract = Path.Combine(Path.GetTempPath(), $"kagemusha_zapret_{Guid.NewGuid():N}");

        try
        {
            byte[] zipBytes = await http.GetByteArrayAsync(downloadUrl, ct);
            await File.WriteAllBytesAsync(tempZip, zipBytes, ct);
            ZipFile.ExtractToDirectory(tempZip, tempExtract, overwriteFiles: true);

            string sourceRoot = tempExtract;
            if (!File.Exists(Path.Combine(sourceRoot, "bin", "winws.exe")))
            {
                string? foundWinws = Directory
                    .EnumerateFiles(tempExtract, "winws.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (foundWinws != null)
                {
                    string? binDir = Path.GetDirectoryName(foundWinws);
                    string? parentDir = binDir != null ? Path.GetDirectoryName(binDir) : null;
                    if (!string.IsNullOrWhiteSpace(parentDir))
                    {
                        sourceRoot = parentDir;
                    }
                }
            }

            if (!File.Exists(Path.Combine(sourceRoot, "bin", "winws.exe")))
            {
                throw new InvalidOperationException("В скачанном архиве не найден bin\\winws.exe.");
            }

            Directory.CreateDirectory(_zapretDir);
            CopyDirectoryOverwrite(sourceRoot, _zapretDir);
            await File.WriteAllTextAsync(_versionFilePath, tagName, ct);
            log?.Invoke($"[Zapret] Установлена версия {tagName}.");
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, recursive: true); } catch { }
        }

        return (true, tagName);
    }

    public List<string> GetAvailableStrategies()
    {
        if (!Directory.Exists(_zapretDir))
        {
            return new List<string>();
        }

        return Directory.EnumerateFiles(_zapretDir, "general*.bat", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    public string BuildWinwsArgumentsFromBat(
        string batContent,
        string? vpnExcludeFilePath = null,
        string gameFilterMode = "disabled")
    {
        if (string.IsNullOrWhiteSpace(batContent))
        {
            return string.Empty;
        }

        // Normalize CRLF and join CMD '^' line continuations.
        string normalized = batContent.Replace("\r\n", "\n");
        normalized = Regex.Replace(normalized, @"\^\s*\n", " ");

        string? winwsLine = null;
        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Contains("winws.exe", StringComparison.OrdinalIgnoreCase) &&
                !line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) &&
                !line.StartsWith("::", StringComparison.Ordinal))
            {
                winwsLine = line;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(winwsLine))
        {
            return string.Empty;
        }

        int idx = winwsLine.IndexOf("winws.exe", StringComparison.OrdinalIgnoreCase);
        string args = winwsLine[(idx + "winws.exe".Length)..].Trim();
        if (args.StartsWith('"'))
        {
            args = args[1..].TrimStart();
        }

        string binDir = Path.Combine(_zapretDir, "bin") + Path.DirectorySeparatorChar;
        string listsDir = Path.Combine(_zapretDir, "lists") + Path.DirectorySeparatorChar;

        (string gfAll, string gfTcp, string gfUdp) = gameFilterMode.ToLowerInvariant() switch
        {
            "all" => ("1024-65535", "1024-65535", "1024-65535"),
            "tcp" => ("1024-65535", "1024-65535", "12"),
            "udp" => ("1024-65535", "12", "1024-65535"),
            _ => ("12", "12", "12")
        };

        args = args
            .Replace("%BIN%", binDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%LISTS%", listsDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilter%", gfAll, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterTCP%", gfTcp, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterUDP%", gfUdp, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(vpnExcludeFilePath))
        {
            string excludeArg = $"--ipset-exclude=\"{vpnExcludeFilePath}\"";
            string[] profiles = Regex.Split(args, @"(?=\s--new\b)", RegexOptions.IgnoreCase);
            var sb = new StringBuilder();
            for (int i = 0; i < profiles.Length; i++)
            {
                string segment = profiles[i].Trim();
                if (string.IsNullOrEmpty(segment))
                {
                    continue;
                }

                if (i > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(segment);
                if (!segment.Contains(vpnExcludeFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(' ').Append(excludeArg);
                }
            }

            args = sb.ToString();
        }

        return args.Trim();
    }

    public async Task StartAsync(
        string strategyName,
        IEnumerable<VlessNode> vpnNodes,
        string gameFilterMode = "disabled",
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (!IsInstalled)
        {
            throw new InvalidOperationException("Zapret не установлен. Нажмите «Обновить» для загрузки.");
        }

        EnsureUserListFiles();

        List<string> strategies = GetAvailableStrategies();
        if (strategies.Count == 0)
        {
            throw new InvalidOperationException("В data\\zapret не найдены файлы стратегий general*.bat.");
        }

        string chosen = !string.IsNullOrWhiteSpace(strategyName) &&
                        strategies.Contains(strategyName, StringComparer.OrdinalIgnoreCase)
            ? strategies.First(s => string.Equals(s, strategyName, StringComparison.OrdinalIgnoreCase))
            : strategies[0];

        string batPath = Path.Combine(_zapretDir, chosen + ".bat");
        string batText = await File.ReadAllTextAsync(batPath, ct);

        await BuildVpnExcludeIpSetAsync(vpnNodes, ct);
        string args = BuildWinwsArgumentsFromBat(batText, _vpnExcludeFilePath, gameFilterMode);
        if (string.IsNullOrWhiteSpace(args))
        {
            throw new InvalidOperationException($"Не удалось разобрать аргументы winws.exe из {chosen}.bat.");
        }

        Stop();
        await Task.Run(StopExternalZapretConflicts, ct);

        string? lastError = null;
        var psi = new ProcessStartInfo
        {
            FileName = GetWinwsExePath(),
            Arguments = args,
            WorkingDirectory = Path.Combine(_zapretDir, "bin"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                LogReceived?.Invoke($"[winws] {e.Data}");
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lastError = e.Data;
                LogReceived?.Invoke($"[winws] {e.Data}");
            }
        };
        proc.Exited += (_, _) =>
        {
            lock (_sync)
            {
                if (ReferenceEquals(_winwsProcess, proc))
                {
                    _winwsProcess = null;
                }
            }

            LogReceived?.Invoke("[Zapret] Процесс winws.exe остановлен.");
            StateChanged?.Invoke(false);
        };

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Не удалось запустить winws.exe (возможно, заблокирован антивирусом).");
        }

        if (_jobHandle != IntPtr.Zero)
        {
            AssignProcessToJobObject(_jobHandle, proc.Handle);
        }

        lock (_sync)
        {
            _winwsProcess = proc;
            CurrentStrategy = chosen;
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await Task.Delay(250, ct);
        if (proc.HasExited)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(lastError)
                ? $"winws.exe завершился сразу после запуска (код {proc.ExitCode})."
                : $"winws.exe: {lastError}");
        }

        log?.Invoke($"[Zapret] Запущена стратегия «{chosen}» (GameFilter={gameFilterMode}, VPN-серверы исключены).");
        StateChanged?.Invoke(true);
    }

    public async Task<string> FindOptimalStrategyAsync(
        IEnumerable<VlessNode> vpnNodes,
        string gameFilterMode = "disabled",
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        List<string> strategies = GetAvailableStrategies();
        if (strategies.Count == 0)
        {
            throw new InvalidOperationException("Нет доступных стратегий general*.bat для тестирования.");
        }

        List<(string Name, string Url)> targets = LoadTargetsFromUtils();
        log?.Invoke($"[Zapret] Тестер стратегий (как service.bat): {strategies.Count} стратегий × {targets.Count} целей...");
        List<VlessNode> nodeList = vpnNodes.ToList();

        string? bestStrategy = null;
        int bestPassed = -1;
        long bestTotalMs = long.MaxValue;

        foreach (string strategy in strategies)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await StartAsync(strategy, nodeList, gameFilterMode, null, ct);
                await Task.Delay(400, ct);
                if (!IsRunning)
                {
                    continue;
                }

                var sw = Stopwatch.StartNew();
                Task<bool>[] checks = targets.Select(t => ProbeCurlTargetAsync(t.Url, ct)).ToArray();
                bool[] results = await Task.WhenAll(checks);
                sw.Stop();

                int passed = results.Count(ok => ok);
                log?.Invoke($"[Zapret] Тест «{strategy}»: {passed}/{targets.Count} OK ({sw.ElapsedMilliseconds} мс)");

                if (passed > bestPassed || (passed == bestPassed && sw.ElapsedMilliseconds < bestTotalMs))
                {
                    bestPassed = passed;
                    bestTotalMs = sw.ElapsedMilliseconds;
                    bestStrategy = strategy;
                }

                // Early exit only if all targets passed quickly
                if (passed == targets.Count && sw.ElapsedMilliseconds < 2500)
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        Stop();
        string chosen = bestStrategy ?? strategies[0];
        log?.Invoke($"[Zapret] Оптимальная стратегия: «{chosen}» ({Math.Max(0, bestPassed)}/{targets.Count} OK).");
        return chosen;
    }

    private List<(string Name, string Url)> LoadTargetsFromUtils()
    {
        var list = new List<(string Name, string Url)>();
        string targetsPath = Path.Combine(_zapretDir, "utils", "targets.txt");
        if (File.Exists(targetsPath))
        {
            foreach (string raw in File.ReadAllLines(targetsPath))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                {
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string name = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim().Trim('"');
                if (val.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add((name, val));
                }
            }
        }

        if (list.Count == 0)
        {
            list.Add(("DiscordMain", "https://discord.com"));
            list.Add(("DiscordGateway", "https://gateway.discord.gg"));
            list.Add(("DiscordCDN", "https://cdn.discordapp.com"));
            list.Add(("YouTubeWeb", "https://www.youtube.com"));
            list.Add(("YouTubeImage", "https://i.ytimg.com"));
            list.Add(("YouTubeVideo", "https://redirector.googlevideo.com"));
            list.Add(("GoogleMain", "https://www.google.com"));
            list.Add(("CloudflareWeb", "https://www.cloudflare.com"));
        }

        return list;
    }

    private static async Task<bool> ProbeCurlTargetAsync(string url, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl.exe",
                Arguments = $"-I -s -m 3 --connect-timeout 2 --noproxy \"*\" -o NUL -w \"%{{http_code}}\" \"{url}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return false;
            }

            string code = (await proc.StandardOutput.ReadToEndAsync(ct)).Trim();
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0 && int.TryParse(code, out int httpCode) && httpCode is >= 200 and < 500;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ProbeCurrentStrategyAsync(CancellationToken ct = default)
    {
        if (!IsRunning)
        {
            return false;
        }

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromMilliseconds(2400)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");

        bool ytOk = await ProbeUrlAsync(http, "https://www.youtube.com/generate_204", ct);
        bool dcOk = await ProbeUrlAsync(http, "https://discord.com/api/v10/gateway", ct);
        return ytOk && dcOk;
    }

    public void EnsureUserListFiles()
    {
        string listsDir = Path.Combine(_zapretDir, "lists");
        Directory.CreateDirectory(listsDir);

        string ipsetExcludeUser = Path.Combine(listsDir, "ipset-exclude-user.txt");
        if (!File.Exists(ipsetExcludeUser))
        {
            File.WriteAllText(ipsetExcludeUser, "203.0.113.113/32\r\n");
        }

        string listGeneralUser = Path.Combine(listsDir, "list-general-user.txt");
        if (!File.Exists(listGeneralUser))
        {
            File.WriteAllText(listGeneralUser, "# Never leave this file empty\r\ndomain.example.abc\r\n");
        }

        string listExcludeUser = Path.Combine(listsDir, "list-exclude-user.txt");
        if (!File.Exists(listExcludeUser))
        {
            File.WriteAllText(listExcludeUser, "domain.example.abc\r\n");
        }
    }

    public string GetIpSetMode()
    {
        string listFile = Path.Combine(_zapretDir, "lists", "ipset-all.txt");
        if (!File.Exists(listFile))
        {
            return "loaded";
        }

        string content = File.ReadAllText(listFile);
        if (string.IsNullOrWhiteSpace(content))
        {
            return "any";
        }

        return content.Contains("203.0.113.113/32", StringComparison.Ordinal)
            ? "none"
            : "loaded";
    }

    public void SetIpSetMode(string mode)
    {
        string listsDir = Path.Combine(_zapretDir, "lists");
        Directory.CreateDirectory(listsDir);
        string listFile = Path.Combine(listsDir, "ipset-all.txt");
        string backupFile = listFile + ".backup";

        string target = mode.ToLowerInvariant();
        if (target == "none")
        {
            if (File.Exists(listFile) && !File.ReadAllText(listFile).Contains("203.0.113.113/32", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(File.ReadAllText(listFile)))
            {
                File.Copy(listFile, backupFile, overwrite: true);
            }
            File.WriteAllText(listFile, "203.0.113.113/32\r\n");
        }
        else if (target == "any")
        {
            if (File.Exists(listFile) && !File.ReadAllText(listFile).Contains("203.0.113.113/32", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(File.ReadAllText(listFile)))
            {
                File.Copy(listFile, backupFile, overwrite: true);
            }
            File.WriteAllText(listFile, string.Empty);
        }
        else if (File.Exists(backupFile))
        {
            File.Copy(backupFile, listFile, overwrite: true);
        }
    }

    public async Task UpdateIpSetListAsync(CancellationToken ct = default)
    {
        string listsDir = Path.Combine(_zapretDir, "lists");
        Directory.CreateDirectory(listsDir);
        string listFile = Path.Combine(listsDir, "ipset-all.txt");
        string backupFile = listFile + ".backup";

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Kagemusha/3.0");
        string content = await http.GetStringAsync(
            "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/lists/ipset-all.txt",
            ct);
        await File.WriteAllTextAsync(backupFile, content, ct);
        await File.WriteAllTextAsync(listFile, content, ct);
    }

    public void OpenUserListFile(string fileName)
    {
        EnsureUserListFiles();
        string fullPath = Path.Combine(_zapretDir, "lists", fileName);
        Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
    }

    public void Stop()
    {
        Process? proc;
        lock (_sync)
        {
            proc = _winwsProcess;
            _winwsProcess = null;
        }

        if (proc == null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch
        {
        }
        finally
        {
            proc.Dispose();
            StateChanged?.Invoke(false);
        }
    }

    private async Task BuildVpnExcludeIpSetAsync(IEnumerable<VlessNode> nodes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_vpnExcludeFilePath)!);
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        List<string> hosts = nodes
            .Select(n => n.Server?.Trim() ?? string.Empty)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var toResolve = new List<string>();
        foreach (string host in hosts)
        {
            if (IPAddress.TryParse(host, out IPAddress? parsed))
            {
                AddIpAndSubnet(ips, parsed);
            }
            else
            {
                toResolve.Add(host);
            }
        }

        if (toResolve.Count > 0)
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(1500);

            Task<IPAddress[]>[] resolveTasks = toResolve.Select(async host =>
            {
                try
                {
                    return await Dns.GetHostAddressesAsync(host, dnsCts.Token);
                }
                catch
                {
                    return Array.Empty<IPAddress>();
                }
            }).ToArray();

            IPAddress[][] results = await Task.WhenAll(resolveTasks);
            foreach (IPAddress[] resolved in results)
            {
                foreach (IPAddress ip in resolved)
                {
                    AddIpAndSubnet(ips, ip);
                }
            }
        }

        if (ips.Count == 0)
        {
            if (File.Exists(_vpnExcludeFilePath) && new FileInfo(_vpnExcludeFilePath).Length > 0)
            {
                return;
            }
            ips.Add("127.0.0.254");
        }

        await File.WriteAllLinesAsync(_vpnExcludeFilePath, ips.OrderBy(x => x, StringComparer.Ordinal), ct);
    }

    private static void AddIpAndSubnet(HashSet<string> ips, IPAddress ip)
    {
        ips.Add(ip.ToString());
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            ips.Add($"{b[0]}.{b[1]}.{b[2]}.0/24");
        }
    }

    private static async Task<bool> ProbeUrlAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)resp.StatusCode is >= 200 and < 500;
        }
        catch
        {
            return false;
        }
    }

    private static void StopExternalZapretConflicts()
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("winws"))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(1500);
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
    }

    private static void CopyDirectoryOverwrite(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string destFile = Path.Combine(targetDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (string dir in Directory.GetDirectories(sourceDir))
        {
            string destSubDir = Path.Combine(targetDir, Path.GetFileName(dir));
            CopyDirectoryOverwrite(dir, destSubDir);
        }
    }

    public void Dispose()
    {
        Stop();
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = 0x2000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };

            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(job, 9, ptr, (uint)size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
