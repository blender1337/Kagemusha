using System.Diagnostics;
using Microsoft.Win32;

namespace Kagemusha.Services;

public static class CompatibilityService
{
    private static string? _pausedServiceName;

    public static bool IsZapretRunning() => IsAnyProcessRunning("winws", "winws2");

    public static bool IsRadminRunning() =>
        IsAnyProcessRunning("RvControlSvc", "RvRvpnGui");

    public static string? FindZapretServiceName()
    {
        try
        {
            using RegistryKey? servicesKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (servicesKey == null)
            {
                return null;
            }

            foreach (string subKeyName in servicesKey.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? svc = servicesKey.OpenSubKey(subKeyName);
                    string? imagePath = svc?.GetValue("ImagePath")?.ToString();
                    if (!string.IsNullOrWhiteSpace(imagePath) &&
                        (imagePath.Contains("winws.exe", StringComparison.OrdinalIgnoreCase) ||
                         imagePath.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        return subKeyName;
                    }
                }
                catch
                {
                    // Skip unreadable service keys.
                }
            }
        }
        catch
        {
            // Ignore registry access failures.
        }

        return null;
    }

    public static async Task<string?> PauseZapretServiceAsync()
    {
        if (!IsZapretRunning())
        {
            return null;
        }

        string? serviceName = FindZapretServiceName();
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return null;
        }

        (bool ok, _) = await RunScAsync($"stop \"{serviceName}\"");
        if (!ok)
        {
            return null;
        }

        for (int i = 0; i < 15 && IsZapretRunning(); i++)
        {
            await Task.Delay(200);
        }

        _pausedServiceName = serviceName;
        return serviceName;
    }

    public static async Task<string?> ResumeZapretServiceAsync()
    {
        string? name = _pausedServiceName;
        _pausedServiceName = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        (bool ok, _) = await RunScAsync($"start \"{name}\"");
        return ok ? name : null;
    }

    public static void ResumeZapretServiceSync()
    {
        string? name = _pausedServiceName;
        _pausedServiceName = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"start \"{name}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(3000);
        }
        catch
        {
            // Best-effort restore on exit.
        }
    }

    public static async Task<(bool Success, string Output)> FlushDnsAsync()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/flushdns",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (false, "Не удалось запустить ipconfig.exe.");
            }

            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            string msg = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            return (proc.ExitCode == 0, msg.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static async Task<(bool Success, string Output)> RunScAsync(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (false, string.Empty);
            }

            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (proc.ExitCode == 0, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static bool IsAnyProcessRunning(params string[] names)
    {
        foreach (string name in names)
        {
            Process[] procs = Process.GetProcessesByName(name);
            bool found = procs.Length > 0;
            foreach (Process p in procs)
            {
                p.Dispose();
            }

            if (found)
            {
                return true;
            }
        }

        return false;
    }
}
