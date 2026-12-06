using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Kagemusha.Models;

namespace Kagemusha.Services;

public static class SelfTestService
{
    public static async Task<int> RunAsync()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== Kagemusha v3.0 Self-Test ===");

        // 0. Check app.ico exists in dev tree (skip gracefully when running from published output)
        string icoPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Resources", "app.ico"));
        if (File.Exists(icoPath))
        {
            if (new FileInfo(icoPath).Length < 512)
            {
                Console.WriteLine($"[FAIL] Empty app.ico at {icoPath}");
                return 1;
            }
            Console.WriteLine($"[PASS] Verified custom app.ico ({new FileInfo(icoPath).Length} bytes)");
        }
        else
        {
            Console.WriteLine("[INFO] Dev tree Resources/app.ico not present (published layout); skipping icon file check");
        }

        // 1. Test HWID generation & ANSI stripping
        if (CoreRunnerService.StripAnsi("\x1B[36mINFO\x1B[0m") != "INFO")
        {
            Console.WriteLine("[FAIL] StripAnsi failed");
            return 1;
        }
        Console.WriteLine("[PASS] CoreRunnerService.StripAnsi verified");

        var testSettings = new AppSettings();
        string hwid = HwidService.GetOrCreateHwid(testSettings);
        if (string.IsNullOrWhiteSpace(hwid) || hwid.Length != 32 || !hwid.All(Uri.IsHexDigit))
        {
            Console.WriteLine($"[FAIL] Invalid HWID generated: '{hwid}'");
            return 1;
        }
        Console.WriteLine($"[PASS] Generated 32-char hex HWID: {hwid[..8]}...");

        // 1b. Test FlagIconService extraction, cleaning, and bitmap rendering
        const string sampleNodeName = "\U0001F1E9\U0001F1EA\U0001F680 Germany - (Автовыбор)";
        string extractedCode = FlagIconService.ExtractCountryCode(sampleNodeName);
        string cleanedName = FlagIconService.CleanNodeName(sampleNodeName);
        if (extractedCode != "DE" ||
            cleanedName != "Germany - (Автовыбор)" ||
            FlagIconService.GetFlagIcon("DE") == null ||
            FlagIconService.ExtractCountryCode("\U0001F1E6\U0001F1F4 Angola") != "AO" ||
            FlagIconService.ExtractCountryCode("\U0001F1F9\U0001F1ED Thailand") != "TH" ||
            FlagIconService.GetFlagIcon("AO") == null ||
            FlagIconService.GetFlagIcon("TH") == null)
        {
            Console.WriteLine($"[FAIL] FlagIconService check failed: code='{extractedCode}', cleaned='{cleanedName}'");
            return 1;
        }
        Console.WriteLine($"[PASS] FlagIconService: '{cleanedName}' -> {extractedCode}, plus AO & TH");

        // 2. Test subscription-userinfo header parser
        SubscriptionInfo subInfo = SubscriptionService.ParseUserInfoHeader(
            "upload=1073741824; download=2147483648; total=10737418240; expire=1799999999");
        if (subInfo.UploadBytes != 1073741824 ||
            subInfo.DownloadBytes != 2147483648 ||
            subInfo.TotalBytes != 10737418240 ||
            subInfo.ExpireUnix != 1799999999)
        {
            Console.WriteLine("[FAIL] subscription-userinfo parsing mismatch");
            return 1;
        }
        Console.WriteLine($"[PASS] Parsed subscription-userinfo: {subInfo.UsageSummary}, {subInfo.ExpireSummary}");

        // 3. Test snowvpn-rules.json parsing
        string snowPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "snowvpn-rules.json");

        List<RoutingRule> rules;
        if (File.Exists(snowPath))
        {
            rules = RuleImportService.ImportFromFile(snowPath);
            Console.WriteLine($"[PASS] Parsed {rules.Count} rules from {snowPath}");
            if (rules.Count != 16)
            {
                Console.WriteLine($"[FAIL] Expected 16 rules from snowvpn-rules.json, got {rules.Count}");
                return 1;
            }
        }
        else
        {
            const string fallbackJson =
                "[\"PROCESS-NAME,Cursor.exe,Proxy\",\"GEOSITE,youtube,Proxy\",\"DOMAIN-SUFFIX,claude.ai,Proxy\",\"DOMAIN-KEYWORD,hostland,DIRECT\"]";
            rules = RuleImportService.ImportFromContent(fallbackJson);
            Console.WriteLine($"[PASS] Parsed {rules.Count} fallback rules");
        }

        // 4. Test vless:// Reality+Vision and WS+TLS parsing
        const string realityUri =
            "vless://11111111-1111-1111-1111-111111111111@198.51.100.10:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.microsoft.com&fp=chrome&pbk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&sid=1234abcd&type=tcp#Reality-Test";
        const string wsUri =
            "vless://22222222-2222-2222-2222-222222222222@example.org:443?encryption=none&security=tls&sni=example.org&fp=firefox&type=ws&host=cdn.example.org&path=%2Fws#WS-Test";

        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{realityUri}\n{wsUri}"));
        List<VlessNode> uriNodes = SubscriptionService.ParseSubscriptionContent(b64);
        if (uriNodes.Count != 2 || uriNodes[0].Security != "reality" || uriNodes[1].Network != "ws")
        {
            Console.WriteLine($"[FAIL] Base64/vless:// parsing failed (count={uriNodes.Count})");
            return 1;
        }
        Console.WriteLine($"[PASS] Parsed Base64 vless:// nodes: {uriNodes[0].Name}, {uriNodes[1].Name}");

        // 5. Test Clash YAML VLESS parsing
        const string clashYaml = """
            proxies:
              - name: Clash-VLESS
                type: vless
                server: 198.51.100.20
                port: 443
                uuid: 33333333-3333-3333-3333-333333333333
                tls: true
                servername: yahoo.com
                client-fingerprint: chrome
                flow: xtls-rprx-vision
                network: tcp
                reality-opts:
                  public-key: BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB
                  short-id: ab12
            """;

        List<VlessNode> yamlNodes = SubscriptionService.ParseSubscriptionContent(clashYaml);
        if (yamlNodes.Count != 1 || yamlNodes[0].Security != "reality" || yamlNodes[0].PublicKey.Length < 10)
        {
            Console.WriteLine($"[FAIL] Clash YAML parsing failed (count={yamlNodes.Count})");
            return 1;
        }
        Console.WriteLine($"[PASS] Parsed Clash YAML node: {yamlNodes[0].Name}");

        // 6. Build and validate sing-box configs across v3.0 scenarios
        string tempDir = Path.Combine(Path.GetTempPath(), $"Kagemusha_selftest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var runner = new CoreRunnerService();

            var localRuleSets = await RuleSetService.EnsureRuleSetsDownloadedAsync(
                tempDir,
                new[] { "youtube" });
            Console.WriteLine($"[PASS] Local rule-set prefetch count: {localRuleSets.Count}");

            var scenarios = new[]
            {
                (Label: "TUN_Whitelist_UrlTest_AdBlock_Radmin_Zapret", Settings: new AppSettings
                {
                    Mode = RoutingMode.Whitelist,
                    ConnectionMode = ConnectionMode.Tun,
                    DnsProvider = DnsProvider.AdGuard,
                    AutoSelectBest = true,
                    EnableAdBlock = true,
                    CompatRadminVpn = true,
                    CompatZapret = true,
                    RussianSitesThroughVpn = true,
                    Rules = rules
                }),
                (Label: "TUN_Blacklist_GoogleDNS", Settings: new AppSettings
                {
                    Mode = RoutingMode.Blacklist,
                    ConnectionMode = ConnectionMode.Tun,
                    TunStack = TunStack.System,
                    DnsProvider = DnsProvider.Google,
                    AutoSelectBest = false,
                    EnableAdBlock = false,
                    CompatRadminVpn = false,
                    CompatZapret = false,
                    Rules = rules
                }),
                (Label: "SystemProxy_Global_CloudflareDNS", Settings: new AppSettings
                {
                    Mode = RoutingMode.Global,
                    ConnectionMode = ConnectionMode.SystemProxy,
                    DnsProvider = DnsProvider.Cloudflare,
                    AutoSelectBest = false,
                    EnableAdBlock = false,
                    Rules = rules
                }),
                (Label: "TUN_Blacklist_DnsShield_AdBlock", Settings: new AppSettings
                {
                    Mode = RoutingMode.Blacklist,
                    ConnectionMode = ConnectionMode.Tun,
                    DnsProvider = DnsProvider.Cloudflare,
                    EnableDnsShield = true,
                    EnableAdBlock = true,
                    CompatZapret = true,
                    RussianSitesThroughVpn = false,
                    Rules = rules
                })
            };

            foreach (var scenario in scenarios)
            {
                string configPath = Path.Combine(tempDir, $"config_{scenario.Label}.json");
                string cachePath = Path.Combine(tempDir, $"cache_{scenario.Label}.db");
                var tagMap = new Dictionary<string, string>();

                string json = SingBoxConfigBuilder.BuildJson(
                    scenario.Settings,
                    uriNodes[0],
                    cachePath,
                    "selftestsecret123",
                    uriNodes,
                    tagMap,
                    localRuleSets);

                if (json.Contains("\"proxy-http\"", StringComparison.Ordinal))
                {
                    Console.WriteLine("[FAIL] Config still references proxy-http instead of direct-http");
                    return 1;
                }

                if (scenario.Settings.ConnectionMode == ConnectionMode.Tun)
                {
                    string expectedStack = scenario.Settings.TunStack.ToString().ToLowerInvariant();
                    if (!json.Contains($"\"stack\": \"{expectedStack}\"", StringComparison.Ordinal) ||
                        !json.Contains("\"ipv4_only\"", StringComparison.Ordinal) ||
                        !json.Contains("\"cursor.exe\"", StringComparison.Ordinal))
                    {
                        Console.WriteLine($"[FAIL] TUN scenario missing {expectedStack} stack, ipv4_only DNS, or lowercase process_name");
                        return 1;
                    }
                }

                if (scenario.Settings.ConnectionMode == ConnectionMode.SystemProxy &&
                    (json.Contains("\"type\": \"tun\"", StringComparison.Ordinal) ||
                     !json.Contains("\"sysproxy-in\"", StringComparison.Ordinal)))
                {
                    Console.WriteLine($"[FAIL] SystemProxy scenario generated invalid inbound layout");
                    return 1;
                }

                if (scenario.Settings.CompatZapret &&
                    !json.Contains("\"winws2.exe\"", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[FAIL] CompatZapret scenario missing winws2.exe bypass");
                    return 1;
                }

                if (scenario.Settings.EnableDnsShield &&
                    !json.Contains("\"detour\": \"direct\"", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[FAIL] EnableDnsShield scenario missing detour=direct on dns-local");
                    return 1;
                }

                if (scenario.Settings.EnableAdBlock &&
                    !json.Contains("\"action\": \"reject\"", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[FAIL] EnableAdBlock scenario missing reject rule");
                    return 1;
                }

                await File.WriteAllTextAsync(configPath, json);

                (bool ok, string output) = await runner.CheckConfigAsync(configPath);
                if (!ok)
                {
                    Console.WriteLine($"[FAIL] sing-box check failed for {scenario.Label}:");
                    Console.WriteLine(output);
                    return 1;
                }

                Console.WriteLine($"[PASS] sing-box check passed for {scenario.Label}" +
                    (string.IsNullOrWhiteSpace(output) ? string.Empty : $" | output: {output}"));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best effort temp cleanup.
            }
        }

        string zapretTempDir = Path.Combine(Path.GetTempPath(), $"kagemusha_ztest_{Guid.NewGuid():N}");
        using var zapret = new ZapretService(zapretTempDir);
        const string sampleBat = """
            @echo off
            start "zapret: general" /min "%BIN%winws.exe" --wf-tcp=80,443 --wf-udp=443,%GameFilter% ^
            --filter-tcp=443 --hostlist="%LISTS%list-general.txt" --dpi-desync=fake --new ^
            --filter-udp=443 --dpi-desync=fake
            """;
        string parsedWinwsArgs = zapret.BuildWinwsArgumentsFromBat(sampleBat, @"C:\data\vpn_exclude.txt", "all");
        if (!parsedWinwsArgs.Contains("--wf-tcp=80,443", StringComparison.Ordinal) ||
            !parsedWinwsArgs.Contains("1024-65535", StringComparison.Ordinal) ||
            parsedWinwsArgs.Split("--ipset-exclude=").Length - 1 != 2)
        {
            Console.WriteLine($"[FAIL] ZapretService legacy .bat parsing failed: {parsedWinwsArgs}");
            return 1;
        }
        Console.WriteLine("[PASS] ZapretService parsed legacy winws.exe .bat & injected per-profile --ipset-exclude");

        const string sampleZapret2Bat = """
            @echo off
            start "zapret: general" /min "%BIN%winws2.exe" --wf-tcp-out=80,443,%GameFilterTCP% --wf-udp-out=443,%GameFilterUDP% %YoutubeWSOptions% ^
            --lua-init=@"%LUA%blobs.lua" ^
            --template=i ^
            --ipset-exclude="%LISTS%ipset-exclude.txt" ^
            --new ^
            --template=h ^
            --hostlist-exclude="%LISTS%list-exclude.txt" ^
            --import=i ^
            --new ^
            %YoutubeWSProfile% ^
            --name="Domain Quic" ^
            --filter-udp=443 ^
            --import=h ^
            --new ^
            --name="Discord Voice" ^
            --filter-udp=50000-50100 ^
            --lua-desync=fake:blob=ACTIVE_DISCORD:repeats=6
            """;
        string parsedV2Ws = zapret.BuildWinwsArgumentsFromBat(sampleZapret2Bat, @"C:\data\vpn_exclude.txt", "tcp", "ws-disorder");
        if (Regex.IsMatch(parsedV2Ws, @"%[A-Za-z0-9_]+%") ||
            !parsedV2Ws.Contains("blobs.lua", StringComparison.Ordinal) ||
            !parsedV2Ws.Contains("wssize-compensate.lua", StringComparison.Ordinal) ||
            parsedV2Ws.Split(@"--ipset-exclude=""C:\data\vpn_exclude.txt""").Length - 1 != 3)
        {
            Console.WriteLine($"[FAIL] ZapretService zapret2 .bat parsing (ws-disorder) failed: {parsedV2Ws}");
            return 1;
        }

        string parsedV2NoWs = zapret.BuildWinwsArgumentsFromBat(sampleZapret2Bat, @"C:\data\vpn_exclude.txt", "disabled", "disabled");
        if (Regex.IsMatch(parsedV2NoWs, @"%[A-Za-z0-9_]+%") ||
            parsedV2NoWs.Contains("wssize-compensate.lua", StringComparison.Ordinal) ||
            parsedV2NoWs.Split(@"--ipset-exclude=""C:\data\vpn_exclude.txt""").Length - 1 != 2)
        {
            Console.WriteLine($"[FAIL] ZapretService zapret2 .bat parsing (disabled) failed: {parsedV2NoWs}");
            return 1;
        }
        Console.WriteLine("[PASS] ZapretService parsed zapret2 winws2.exe .bat (YoutubeWS + template/import without duplicates)");

        await zapret.BuildVpnExcludeIpSetAsync(new[] { new VlessNode { Server = "198.51.100.42", Port = 443 } }, CancellationToken.None);
        string excludeContent = await File.ReadAllTextAsync(Path.Combine(zapretTempDir, "zapret", "lists", "kagemusha_vpn_exclude.txt"));
        if (!excludeContent.Contains("198.51.100.42", StringComparison.Ordinal) ||
            excludeContent.Contains("/24", StringComparison.Ordinal))
        {
            Console.WriteLine($"[FAIL] VPN exclude list contains /24 or missing IP: {excludeContent}");
            return 1;
        }
        Console.WriteLine("[PASS] ZapretService writes exact /32 VPN exclusion IPs without /24 overblocking");

        string lockSrc = Path.Combine(zapretTempDir, "WinDivert64.src.sys");
        string lockDst = Path.Combine(zapretTempDir, "WinDivert64.dst.sys");
        byte[] sysBytes = Encoding.ASCII.GetBytes("MZ-simulated-windivert-driver-binary");
        await File.WriteAllBytesAsync(lockSrc, sysBytes);
        await File.WriteAllBytesAsync(lockDst, sysBytes);
        using (var exclusiveLock = new FileStream(lockDst, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ZapretService.CopyFileWithRetry(lockSrc, lockDst);
        }
        Console.WriteLine("[PASS] ZapretService.CopyFileWithRetry skipped locked identical WinDivert64.sys cleanly");

        try { Directory.Delete(zapretTempDir, recursive: true); } catch { }

        // 7. Test DPAPI SecretProtector & atomic SettingsService
        const string secretVal = "vless-super-secret-key-123";
        string protectedVal = SecretProtector.Protect(secretVal);
        if (!protectedVal.StartsWith("dpapi:", StringComparison.Ordinal) ||
            protectedVal.Contains(secretVal, StringComparison.Ordinal) ||
            SecretProtector.Unprotect(protectedVal) != secretVal ||
            SecretProtector.Unprotect("legacy-plaintext") != "legacy-plaintext")
        {
            Console.WriteLine("[FAIL] SecretProtector DPAPI round-trip or legacy migration failed");
            return 1;
        }

        string settingsTempDir = Path.Combine(Path.GetTempPath(), $"kagemusha_stest_{Guid.NewGuid():N}");
        try
        {
            var svc = new SettingsService(settingsTempDir);
            var orig = new AppSettings
            {
                SubscriptionUrl = "https://sub.example.test/secret-token",
                WarpPrivateKey = "warp-priv-key-xyz",
                Nodes = new List<VlessNode>
                {
                    new() { Name = "Node1", Server = "198.51.100.1", Port = 443, Uuid = "secret-uuid-999" }
                }
            };
            svc.Save(orig);

            if (orig.WarpPrivateKey != "warp-priv-key-xyz" || orig.SubscriptionUrl != "https://sub.example.test/secret-token")
            {
                Console.WriteLine("[FAIL] SettingsService.Save mutated in-memory secrets");
                return 1;
            }

            string diskJson = await File.ReadAllTextAsync(svc.SettingsFilePath);
            if (diskJson.Contains("warp-priv-key-xyz", StringComparison.Ordinal) ||
                diskJson.Contains("secret-token", StringComparison.Ordinal) ||
                diskJson.Contains("secret-uuid-999", StringComparison.Ordinal))
            {
                Console.WriteLine("[FAIL] SettingsService persisted plaintext secrets on disk");
                return 1;
            }

            AppSettings reloaded = svc.Load();
            if (reloaded.WarpPrivateKey != "warp-priv-key-xyz" ||
                reloaded.SubscriptionUrl != "https://sub.example.test/secret-token" ||
                reloaded.Nodes.Count != 1 ||
                reloaded.Nodes[0].Uuid != "secret-uuid-999")
            {
                Console.WriteLine("[FAIL] SettingsService.Load failed to decrypt persisted secrets");
                return 1;
            }
            Console.WriteLine("[PASS] SecretProtector DPAPI & atomic SettingsService verified");
        }
        finally
        {
            try { Directory.Delete(settingsTempDir, recursive: true); } catch { }
        }

        // 8. Test strict SHA-256 verification helper
        byte[] sampleBytes = Encoding.UTF8.GetBytes("kagemusha-payload-check");
        string sampleHex = Convert.ToHexString(SHA256.HashData(sampleBytes)).ToLowerInvariant();
        if (!CoreUpdateService.VerifySha256(sampleBytes, $"sha256:{sampleHex}", null, "a.zip") ||
            CoreUpdateService.VerifySha256(sampleBytes, "sha256:" + new string('0', 64), null, "a.zip") ||
            !CoreUpdateService.VerifySha256(sampleBytes, null, $"{sampleHex}  Kagemusha-Setup.exe\n", "Kagemusha-Setup.exe") ||
            CoreUpdateService.VerifySha256(sampleBytes, null, $"{sampleHex}  other.exe\n", "Kagemusha-Setup.exe") ||
            CoreUpdateService.VerifySha256(sampleBytes, null, null, "a.zip"))
        {
            Console.WriteLine("[FAIL] CoreUpdateService.VerifySha256 check failed");
            return 1;
        }
        Console.WriteLine("[PASS] Strict SHA-256 verification helper verified");

        Console.WriteLine("=== All v3.0.9 Self-Tests Passed ===");
        return 0;
    }
}
