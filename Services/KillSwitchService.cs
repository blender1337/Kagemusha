using System.Diagnostics;
using System.IO;

namespace Kagemusha.Services;

public static class KillSwitchService
{
    private const string BlockRuleName = "KagemushaKillSwitch_BlockOut";
    private const string AllowSingBoxRuleName = "KagemushaKillSwitch_AllowCore";
    private const string AllowAppRuleName = "KagemushaKillSwitch_AllowApp";
    private const string AllowLanRuleName = "KagemushaKillSwitch_AllowLan";
    private const string AllowDnsRuleName = "KagemushaKillSwitch_AllowDns";

    public static bool IsEngaged { get; private set; }

    public static void Enable(string singBoxExePath)
    {
        try
        {
            Disable();

            string? appExe = Process.GetCurrentProcess().MainModule?.FileName;
            RunNetsh($"advfirewall firewall add rule name=\"{AllowLanRuleName}\" dir=out action=allow remoteip=127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,169.254.0.0/16 enable=yes");

            if (!string.IsNullOrWhiteSpace(singBoxExePath) && File.Exists(singBoxExePath))
            {
                RunNetsh($"advfirewall firewall add rule name=\"{AllowSingBoxRuleName}\" dir=out action=allow program=\"{singBoxExePath}\" enable=yes");
            }

            if (!string.IsNullOrWhiteSpace(appExe) && File.Exists(appExe))
            {
                RunNetsh($"advfirewall firewall add rule name=\"{AllowAppRuleName}\" dir=out action=allow program=\"{appExe}\" enable=yes");
            }

            string svchostExe = Path.Combine(Environment.SystemDirectory, "svchost.exe");
            if (File.Exists(svchostExe))
            {
                RunNetsh($"advfirewall firewall add rule name=\"{AllowDnsRuleName}\" dir=out action=allow program=\"{svchostExe}\" protocol=UDP remoteport=53 enable=yes");
            }

            RunNetsh($"advfirewall firewall add rule name=\"{BlockRuleName}\" dir=out action=block enable=yes");
            IsEngaged = true;
        }
        catch
        {
            IsEngaged = false;
        }
    }

    public static void Disable()
    {
        try
        {
            RunNetsh($"advfirewall firewall delete rule name=\"{BlockRuleName}\"");
            RunNetsh($"advfirewall firewall delete rule name=\"{AllowSingBoxRuleName}\"");
            RunNetsh($"advfirewall firewall delete rule name=\"{AllowAppRuleName}\"");
            RunNetsh($"advfirewall firewall delete rule name=\"{AllowLanRuleName}\"");
            RunNetsh($"advfirewall firewall delete rule name=\"{AllowDnsRuleName}\"");
        }
        catch
        {
        }
        finally
        {
            IsEngaged = false;
        }
    }

    private static void RunNetsh(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        proc?.WaitForExit(3000);
    }
}
