using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kagemusha.Models;

namespace Kagemusha.Services;

public sealed partial class ZapretService : IDisposable
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/latest";
    private const string IpSetServiceUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";

    private static readonly string[] PreservedUserListFiles =
    {
        "list-general-user.txt",
        "list-exclude-user.txt",
        "ipset-exclude-user.txt",
        "kagemusha_vpn_exclude.txt"
    };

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

    public bool IsZapret2Installed => File.Exists(GetWinws2ExePath());

    public bool IsInstalled => File.Exists(GetWinws2ExePath()) || File.Exists(GetLegacyWinwsExePath());

    public event Action<bool>? StateChanged;
    public event Action<string>? LogReceived;

    public ZapretService(string dataDirectory)
    {
        _zapretDir = Path.Combine(dataDirectory, "zapret");
        _versionFilePath = Path.Combine(_zapretDir, "version.txt");
        _vpnExcludeFilePath = Path.Combine(_zapretDir, "lists", "kagemusha_vpn_exclude.txt");
        _jobHandle = CreateKillOnCloseJob();
    }

    public string GetWinws2ExePath() => Path.Combine(_zapretDir, "bin", "winws2.exe");

    public string GetLegacyWinwsExePath() => Path.Combine(_zapretDir, "bin", "winws.exe");

    public string GetWinwsExePath() =>
        File.Exists(GetWinws2ExePath()) ? GetWinws2ExePath() : GetLegacyWinwsExePath();

    private static HttpClient CreateHttpClient(bool useProxy, TimeSpan timeout)
    {
        var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = useProxy,
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = timeout
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Kagemusha/3.0.9");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    private static async Task<string> GetStringWithFallbackAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using HttpClient direct = CreateHttpClient(useProxy: false, timeout);
            return await direct.GetStringAsync(url, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            using HttpClient proxied = CreateHttpClient(useProxy: true, timeout);
            return await proxied.GetStringAsync(url, ct);
        }
    }

    private static async Task<byte[]> GetBytesWithFallbackAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using HttpClient direct = CreateHttpClient(useProxy: false, timeout);
            return await direct.GetByteArrayAsync(url, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            using HttpClient proxied = CreateHttpClient(useProxy: true, timeout);
            return await proxied.GetByteArrayAsync(url, ct);
        }
    }

    public async Task<(bool Updated, string Version)> EnsureUpdatedAsync(
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        string json = await GetStringWithFallbackAsync(LatestReleaseApiUrl, TimeSpan.FromSeconds(25), ct);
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
        string? expectedDigest = null;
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
                    if (asset.TryGetProperty("digest", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String)
                    {
                        expectedDigest = dEl.GetString();
                    }
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new InvalidOperationException("В последнем релизе Flowseal/zapret-discord-youtube не найден ZIP-архив.");
        }

        log?.Invoke($"[Zapret] Скачивание обновления {tagName}...");
        string tempZip = Path.Combine(Path.GetTempPath(), $"kagemusha_zapret_{Guid.NewGuid():N}.zip");
        string tempExtract = Path.Combine(Path.GetTempPath(), $"kagemusha_zapret_{Guid.NewGuid():N}");

        try
        {
            byte[] zipBytes = await GetBytesWithFallbackAsync(downloadUrl, TimeSpan.FromSeconds(60), ct);
            string actualSha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
            log?.Invoke($"[Zapret] Архив получен ({zipBytes.Length} байт, sha256: {actualSha256[..12]}...).");

            if (!string.IsNullOrWhiteSpace(expectedDigest) &&
                expectedDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                string expectedHex = expectedDigest["sha256:".Length..].Trim();
                if (!string.Equals(actualSha256, expectedHex, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Ошибка проверки SHA-256 архива zapret. Обновление отменено.");
                }
            }

            await File.WriteAllBytesAsync(tempZip, zipBytes, ct);
            ZipFile.ExtractToDirectory(tempZip, tempExtract, overwriteFiles: true);

            (string? sourceRoot, string? exeRelativePath) = LocateExtractedSourceRoot(tempExtract);
            if (string.IsNullOrWhiteSpace(sourceRoot) || string.IsNullOrWhiteSpace(exeRelativePath))
            {
                throw new InvalidOperationException("В скачанном архиве не найден bin\\winws2.exe или bin\\winws.exe.");
            }

            string locatedExe = Path.Combine(sourceRoot, exeRelativePath);
            if (!IsValidPeBinary(locatedExe))
            {
                throw new InvalidOperationException($"Файл {exeRelativePath} в архиве повреждён или не является исполняемым PE-файлом.");
            }

            Dictionary<string, byte[]> preservedLists = BackupPreservedUserLists();
            string prevIpSetMode = IsInstalled ? GetIpSetMode() : "loaded";

            if (IsRunning)
            {
                Stop();
            }

            await Task.Run(() =>
            {
                StopExternalZapretConflicts();
                StopWinDivertDriverServices();
            }, ct);
            await Task.Delay(250, ct);

            Directory.CreateDirectory(_zapretDir);
            CleanObsoleteZapretFiles(sourceRoot);
            CopyDirectoryOverwriteWithRetry(sourceRoot, _zapretDir);
            RestorePreservedUserLists(preservedLists);
            EnsureUserListFiles();

            if (prevIpSetMode == "any")
            {
                SetIpSetMode("any");
            }

            string versionTmp = _versionFilePath + ".tmp";
            await File.WriteAllTextAsync(versionTmp, tagName, ct);
            File.Move(versionTmp, _versionFilePath, overwrite: true);

            string engineLabel = exeRelativePath.Contains("winws2", StringComparison.OrdinalIgnoreCase)
                ? "zapret2 (winws2.exe)"
                : "zapret (winws.exe)";
            log?.Invoke($"[Zapret] Установлена версия {tagName} [{engineLabel}].");
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, recursive: true); } catch { }
        }

        return (true, tagName);
    }

    private static (string? SourceRoot, string? ExeRelativePath) LocateExtractedSourceRoot(string tempExtract)
    {
        string[] candidateExes = { "winws2.exe", "winws.exe" };
        foreach (string exeName in candidateExes)
        {
            string direct = Path.Combine(tempExtract, "bin", exeName);
            if (File.Exists(direct))
            {
                return (tempExtract, Path.Combine("bin", exeName));
            }

            string? found = Directory
                .EnumerateFiles(tempExtract, exeName, SearchOption.AllDirectories)
                .FirstOrDefault();
            if (found != null)
            {
                string? binDir = Path.GetDirectoryName(found);
                string? parentDir = binDir != null ? Path.GetDirectoryName(binDir) : null;
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    return (parentDir, Path.Combine("bin", exeName));
                }
            }
        }

        return (null, null);
    }

    private static bool IsValidPeBinary(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 64)
            {
                return false;
            }
            Span<byte> magic = stackalloc byte[2];
            int read = fs.Read(magic);
            return read == 2 && magic[0] == (byte)'M' && magic[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    private Dictionary<string, byte[]> BackupPreservedUserLists()
    {
        var backup = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string listsDir = Path.Combine(_zapretDir, "lists");
        if (!Directory.Exists(listsDir))
        {
            return backup;
        }

        foreach (string fileName in PreservedUserListFiles)
        {
            string fullPath = Path.Combine(listsDir, fileName);
            if (File.Exists(fullPath))
            {
                try
                {
                    backup[fileName] = File.ReadAllBytes(fullPath);
                }
                catch
                {
                }
            }
        }

        return backup;
    }

    private void RestorePreservedUserLists(Dictionary<string, byte[]> backup)
    {
        if (backup.Count == 0)
        {
            return;
        }

        string listsDir = Path.Combine(_zapretDir, "lists");
        Directory.CreateDirectory(listsDir);

        foreach ((string fileName, byte[] content) in backup)
        {
            try
            {
                File.WriteAllBytes(Path.Combine(listsDir, fileName), content);
            }
            catch
            {
            }
        }
    }

    private void CleanObsoleteZapretFiles(string sourceRoot)
    {
        try
        {
            if (Directory.Exists(_zapretDir))
            {
                foreach (string bat in Directory.EnumerateFiles(_zapretDir, "general*.bat", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(bat); } catch { }
                }
            }

            bool incomingHasWinws2 = File.Exists(Path.Combine(sourceRoot, "bin", "winws2.exe"));
            bool incomingHasWinws = File.Exists(Path.Combine(sourceRoot, "bin", "winws.exe"));

            string binDir = Path.Combine(_zapretDir, "bin");
            if (Directory.Exists(binDir))
            {
                if (incomingHasWinws2 && !incomingHasWinws)
                {
                    string legacy = Path.Combine(binDir, "winws.exe");
                    if (File.Exists(legacy))
                    {
                        try { File.Delete(legacy); } catch { }
                    }
                }
                else if (incomingHasWinws && !incomingHasWinws2)
                {
                    string v2 = Path.Combine(binDir, "winws2.exe");
                    if (File.Exists(v2))
                    {
                        try { File.Delete(v2); } catch { }
                    }
                }

                foreach (string oldFile in Directory.EnumerateFiles(binDir, "*.old.*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }

            string luaDir = Path.Combine(_zapretDir, "lua");
            if (Directory.Exists(luaDir))
            {
                foreach (string lua in Directory.EnumerateFiles(luaDir, "*.lua", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(lua); } catch { }
                }
            }
        }
        catch
        {
        }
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
        string gameFilterMode = "disabled",
        string youtubeWsMode = "ws-disorder")
    {
        if (string.IsNullOrWhiteSpace(batContent))
        {
            return string.Empty;
        }

        // Normalize CRLF and join CMD '^' line continuations.
        string normalized = batContent.Replace("\r\n", "\n");
        normalized = LineContinuationRegex().Replace(normalized, " ");

        string? winwsLine = null;
        Match? exeMatch = null;
        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("::", StringComparison.Ordinal))
            {
                continue;
            }

            Match match = WinwsExeRegex().Match(line);
            if (match.Success)
            {
                winwsLine = line;
                exeMatch = match;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(winwsLine) || exeMatch == null)
        {
            return string.Empty;
        }

        string args = winwsLine[(exeMatch.Index + exeMatch.Length)..].Trim();
        if (args.StartsWith('"'))
        {
            args = args[1..].TrimStart();
        }

        string binDir = Path.Combine(_zapretDir, "bin") + Path.DirectorySeparatorChar;
        string listsDir = Path.Combine(_zapretDir, "lists") + Path.DirectorySeparatorChar;
        string luaDir = Path.Combine(_zapretDir, "lua") + Path.DirectorySeparatorChar;

        (string gfAll, string gfTcp, string gfUdp) = gameFilterMode.ToLowerInvariant() switch
        {
            "all" => ("1024-65535", "1024-65535", "1024-65535"),
            "tcp" => ("1024-65535", "1024-65535", "12"),
            "udp" => ("1024-65535", "12", "1024-65535"),
            _ => ("12", "12", "12")
        };

        (string ytWsOptions, string ytWsProfile) = BuildYoutubeWsArgs(luaDir, youtubeWsMode);

        args = args
            .Replace("%BIN%", binDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%LISTS%", listsDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%LUA%", luaDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilter%", gfAll, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterTCP%", gfTcp, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterUDP%", gfUdp, StringComparison.OrdinalIgnoreCase)
            .Replace("%YoutubeWSOptions%", ytWsOptions, StringComparison.OrdinalIgnoreCase)
            .Replace("%YoutubeWSProfile%", ytWsProfile, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(vpnExcludeFilePath))
        {
            string excludeArg = $"--ipset-exclude=\"{vpnExcludeFilePath}\"";
            bool isZapret2Templates = TemplateDirectiveRegex().IsMatch(args);
            string[] profiles = ProfileSplitRegex().Split(args);
            var sb = new StringBuilder();

            for (int i = 0; i < profiles.Length; i++)
            {
                string segment = profiles[i].Trim();
                if (string.IsNullOrEmpty(segment))
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(segment);

                bool alreadyHasExclude = segment.Contains(vpnExcludeFilePath, StringComparison.OrdinalIgnoreCase);
                if (alreadyHasExclude)
                {
                    continue;
                }

                if (isZapret2Templates)
                {
                    bool hasTemplateI = TemplateIRegex().IsMatch(segment);
                    bool hasAnyTemplate = TemplateAnyRegex().IsMatch(segment);
                    bool importsIorH = ImportIOrHRegex().IsMatch(segment);

                    if (hasTemplateI || (!hasAnyTemplate && !importsIorH) || (hasAnyTemplate && !importsIorH))
                    {
                        sb.Append(' ').Append(excludeArg);
                    }
                }
                else
                {
                    sb.Append(' ').Append(excludeArg);
                }
            }

            args = sb.ToString();
        }
        else
        {
            string[] segments = ProfileSplitRegex().Split(args)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray();
            args = string.Join(" ", segments);
        }

        return args.Trim();
    }

    private static (string Options, string Profile) BuildYoutubeWsArgs(string luaDir, string youtubeWsMode)
    {
        string mode = string.IsNullOrWhiteSpace(youtubeWsMode)
            ? "ws-disorder"
            : youtubeWsMode.Trim().ToLowerInvariant();

        if (mode == "disabled")
        {
            return (string.Empty, string.Empty);
        }

        (string actions, string extra) = mode switch
        {
            "ws-fake" => (
                "--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero",
                " --blob=gz:0x00000000"),
            "ws-disorder2" => (
                "--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero",
                string.Empty),
            _ => (
                "--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero",
                string.Empty)
        };

        string options =
            $"--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"{luaDir}wssize-compensate.lua\" --lua-init=@\"{luaDir}wssize-retry.lua\"{extra}";

        string profile =
            $"--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello {actions} --new";

        return (options, profile);
    }

    public async Task StartAsync(
        string strategyName,
        IEnumerable<VlessNode> vpnNodes,
        string gameFilterMode = "disabled",
        Action<string>? log = null,
        CancellationToken ct = default,
        string youtubeWsMode = "ws-disorder")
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

        string exePath = ResolveExecutableForBat(batText);
        bool isZapret2 = exePath.EndsWith("winws2.exe", StringComparison.OrdinalIgnoreCase);

        string effectiveYoutubeWsMode = youtubeWsMode;
        if (isZapret2 &&
            !string.Equals(effectiveYoutubeWsMode, "disabled", StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(Path.Combine(_zapretDir, "lua", "wssize-compensate.lua")))
        {
            effectiveYoutubeWsMode = "disabled";
        }

        await BuildVpnExcludeIpSetAsync(vpnNodes, ct);
        string args = BuildWinwsArgumentsFromBat(batText, _vpnExcludeFilePath, gameFilterMode, effectiveYoutubeWsMode);
        if (string.IsNullOrWhiteSpace(args))
        {
            throw new InvalidOperationException($"Не удалось разобрать аргументы winws из {chosen}.bat.");
        }

        Stop();
        await Task.Run(StopExternalZapretConflicts, ct);

        if (isZapret2)
        {
            await Task.Run(EnsureTcpTimestampsEnabled, ct);
        }

        string? lastError = null;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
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

            LogReceived?.Invoke("[Zapret] Процесс winws остановлен.");
            StateChanged?.Invoke(false);
        };

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException($"Не удалось запустить {Path.GetFileName(exePath)} (возможно, заблокирован антивирусом).");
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
                ? $"{Path.GetFileName(exePath)} завершился сразу после запуска (код {proc.ExitCode})."
                : $"{Path.GetFileName(exePath)}: {lastError}");
        }

        string wsInfo = isZapret2 ? $", YoutubeWS={effectiveYoutubeWsMode}" : string.Empty;
        log?.Invoke($"[Zapret] Запущена стратегия «{chosen}» ({Path.GetFileName(exePath)}, GameFilter={gameFilterMode}{wsInfo}, VPN-серверы исключены).");
        StateChanged?.Invoke(true);
    }

    private string ResolveExecutableForBat(string batText)
    {
        if (batText.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(GetWinws2ExePath()))
        {
            return GetWinws2ExePath();
        }

        if (batText.Contains("winws.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(GetLegacyWinwsExePath()))
        {
            return GetLegacyWinwsExePath();
        }

        return GetWinwsExePath();
    }

    private static void EnsureTcpTimestampsEnabled()
    {
        try
        {
            var showPsi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = "interface tcp show global",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process? showProc = Process.Start(showPsi);
            if (showProc == null)
            {
                return;
            }

            string output = showProc.StandardOutput.ReadToEnd();
            showProc.WaitForExit(2000);

            foreach (string line in output.Split('\n'))
            {
                if (line.Contains("timestamps", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("enabled", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            var setPsi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = "interface tcp set global timestamps=enabled",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process? setProc = Process.Start(setPsi);
            setProc?.WaitForExit(2000);
        }
        catch
        {
        }
    }

    public async Task<string> FindOptimalStrategyAsync(
        IEnumerable<VlessNode> vpnNodes,
        string gameFilterMode = "disabled",
        Action<string>? log = null,
        CancellationToken ct = default,
        string youtubeWsMode = "ws-disorder")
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
                await StartAsync(strategy, nodeList, gameFilterMode, null, ct, youtubeWsMode);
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
            if (File.Exists(listFile))
            {
                string existing = File.ReadAllText(listFile);
                if (!existing.Contains("203.0.113.113/32", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(existing))
                {
                    File.Copy(listFile, backupFile, overwrite: true);
                }
            }
            File.WriteAllText(listFile, "203.0.113.113/32\r\n");
        }
        else if (target == "any")
        {
            if (File.Exists(listFile))
            {
                string existing = File.ReadAllText(listFile);
                if (!existing.Contains("203.0.113.113/32", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(existing))
                {
                    File.Copy(listFile, backupFile, overwrite: true);
                }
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

        string content = await GetStringWithFallbackAsync(IpSetServiceUrl, TimeSpan.FromSeconds(25), ct);
        string[] nonEmptyLines = content
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
            .ToArray();

        if (nonEmptyLines.Length < 10 ||
            (nonEmptyLines.Length == 1 && nonEmptyLines[0].Equals("203.0.113.113/32", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Получен некорректный или заглушечный список ipset-service.txt.");
        }

        string backupTmp = backupFile + ".tmp";
        string listTmp = listFile + ".tmp";
        await File.WriteAllTextAsync(backupTmp, content, ct);
        File.Move(backupTmp, backupFile, overwrite: true);
        await File.WriteAllTextAsync(listTmp, content, ct);
        File.Move(listTmp, listFile, overwrite: true);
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

    internal async Task BuildVpnExcludeIpSetAsync(IEnumerable<VlessNode> nodes, CancellationToken ct)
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

        string tempPath = _vpnExcludeFilePath + ".tmp";
        await File.WriteAllLinesAsync(tempPath, ips.OrderBy(x => x, StringComparer.Ordinal), ct);
        File.Move(tempPath, _vpnExcludeFilePath, overwrite: true);
    }

    private static void AddIpAndSubnet(HashSet<string> ips, IPAddress ip)
    {
        // Exclude only exact server IPs (/32 or /128) so shared /24 CDN/game subnets keep DPI bypass active.
        ips.Add(ip.ToString());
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
        foreach (string processName in new[] { "winws", "winws2" })
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName(processName))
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
    }

    internal static void StopWinDivertDriverServices()
    {
        foreach (string svc in new[] { "WinDivert", "WinDivert14" })
        {
            RunScQuiet($"stop \"{svc}\"");
            RunScQuiet($"delete \"{svc}\"");
        }

        for (int i = 0; i < 10; i++)
        {
            string state = QueryScOutput("query WinDivert");
            if (!state.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) &&
                !state.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            Thread.Sleep(200);
        }
    }

    private static void RunScQuiet(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process? proc = Process.Start(psi);
            proc?.WaitForExit(3000);
        }
        catch
        {
        }
    }

    private static string QueryScOutput(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                return string.Empty;
            }
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return output;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void CopyDirectoryOverwriteWithRetry(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string destFile = Path.Combine(targetDir, Path.GetFileName(file));
            CopyFileWithRetry(file, destFile);
        }

        foreach (string dir in Directory.GetDirectories(sourceDir))
        {
            string destSubDir = Path.Combine(targetDir, Path.GetFileName(dir));
            CopyDirectoryOverwriteWithRetry(dir, destSubDir);
        }
    }

    internal static void CopyFileWithRetry(string sourceFile, string destFile)
    {
        if (FilesAreIdentical(sourceFile, destFile))
        {
            return;
        }

        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Copy(sourceFile, destFile, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
            {
                if (attempt == 1)
                {
                    StopWinDivertDriverServices();
                }
                Thread.Sleep(300);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                string oldBackup = $"{destFile}.old.{Guid.NewGuid().ToString("N")[..6]}";
                File.Move(destFile, oldBackup, overwrite: true);
                File.Copy(sourceFile, destFile, overwrite: true);
                try { File.Delete(oldBackup); } catch { }
                return;
            }
        }
    }

    private static bool FilesAreIdentical(string sourceFile, string destFile)
    {
        try
        {
            if (!File.Exists(destFile))
            {
                return false;
            }

            if (new FileInfo(sourceFile).Length != new FileInfo(destFile).Length)
            {
                return false;
            }

            using var srcStream = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dstStream = new FileStream(destFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] srcHash = SHA256.HashData(srcStream);
            byte[] dstHash = SHA256.HashData(dstStream);
            return CryptographicOperations.FixedTimeEquals(srcHash, dstHash);
        }
        catch
        {
            return false;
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

    [GeneratedRegex(@"\^\s*\n")]
    private static partial Regex LineContinuationRegex();

    [GeneratedRegex(@"winws2?\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex WinwsExeRegex();

    [GeneratedRegex(@"--template\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex TemplateDirectiveRegex();

    [GeneratedRegex(@"--template\s*=\s*i\b", RegexOptions.IgnoreCase)]
    private static partial Regex TemplateIRegex();

    [GeneratedRegex(@"--template\b", RegexOptions.IgnoreCase)]
    private static partial Regex TemplateAnyRegex();

    [GeneratedRegex(@"--import\s*=\s*[ih]\b", RegexOptions.IgnoreCase)]
    private static partial Regex ImportIOrHRegex();

    [GeneratedRegex(@"(?=\s--new\b)", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileSplitRegex();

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
