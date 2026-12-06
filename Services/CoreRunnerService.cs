using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Kagemusha.Services;

public sealed partial class CoreRunnerService : IDisposable
{
    private const string InboundFirewallRuleName = "Kagemusha_SingBox_Inbound";
    private static bool _firewallInboundEnsured;

    private readonly string _singBoxExePath;
    private readonly object _sync = new();
    private Process? _process;
    private IntPtr _jobHandle = IntPtr.Zero;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public event Action<string>? LogReceived;
    public event Action<string>? FatalErrorOccurred;
    public event Action<bool>? StateChanged;

    public CoreRunnerService()
    {
        _singBoxExePath = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
        InitializeJobObject();
    }

    public static string StripAnsi(string input) =>
        string.IsNullOrEmpty(input) ? string.Empty : AnsiEscapeRegex().Replace(input, string.Empty);

    private void EnsureSingBoxFirewallInboundRule()
    {
        if (_firewallInboundEnsured || !File.Exists(_singBoxExePath))
        {
            return;
        }

        try
        {
            static int RunNetsh(string args)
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
                if (proc == null)
                {
                    return -1;
                }

                proc.WaitForExit(3000);
                return proc.ExitCode;
            }

            RunNetsh($"advfirewall firewall delete rule name=\"{InboundFirewallRuleName}\"");
            int exitCode = RunNetsh(
                $"advfirewall firewall add rule name=\"{InboundFirewallRuleName}\" dir=in action=allow program=\"{_singBoxExePath}\" enable=yes profile=any");

            if (exitCode == 0)
            {
                _firewallInboundEnsured = true;
            }
        }
        catch (Exception ex)
        {
            LogReceived?.Invoke($"[Kagemusha] Не удалось добавить правило Firewall для sing-box: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Output)> CheckConfigAsync(string configPath)
    {
        if (!File.Exists(_singBoxExePath))
        {
            return (false, $"Не найден файл ядра: {_singBoxExePath}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = _singBoxExePath,
            Arguments = $"check -c \"{configPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null)
        {
            return (false, "Не удалось запустить sing-box.exe для проверки конфига.");
        }

        string stdout = await proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        string combined = StripAnsi(string.Join(Environment.NewLine,
            new[] { stdout.Trim(), stderr.Trim() }.Where(s => !string.IsNullOrEmpty(s))));

        return (proc.ExitCode == 0, combined);
    }

    public async Task StartAsync(string configPath, string? tunInterfaceName = null)
    {
        await StopAsync(tunInterfaceName);

        if (!string.IsNullOrWhiteSpace(tunInterfaceName))
        {
            await Task.Run(CleanupDisconnectedWintunDevices);
            await Task.Run(EnsureSingBoxFirewallInboundRule);
        }

        (bool ok, string checkOutput) = await CheckConfigAsync(configPath);
        if (!ok)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(checkOutput)
                    ? "Конфигурация sing-box не прошла проверку."
                    : checkOutput);
        }

        if (!string.IsNullOrWhiteSpace(checkOutput))
        {
            LogReceived?.Invoke($"[check] {checkOutput}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = _singBoxExePath,
            Arguments = $"run -c \"{configPath}\"",
            WorkingDirectory = Path.GetDirectoryName(_singBoxExePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => EmitCoreLog(e.Data);
        proc.ErrorDataReceived += (_, e) => EmitCoreLog(e.Data);
        proc.Exited += (_, _) =>
        {
            lock (_sync)
            {
                if (ReferenceEquals(_process, proc))
                {
                    _process = null;
                }
            }

            LogReceived?.Invoke("[Kagemusha] Процесс sing-box остановлен.");
            StateChanged?.Invoke(false);
        };

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Не удалось запустить sing-box.exe.");
        }

        if (_jobHandle != IntPtr.Zero)
        {
            AssignProcessToJobObject(_jobHandle, proc.Handle);
        }

        lock (_sync)
        {
            _process = proc;
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        LogReceived?.Invoke($"[Kagemusha] Ядро запущено (PID {proc.Id}).");
        StateChanged?.Invoke(true);
    }

    private void EmitCoreLog(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        string clean = StripAnsi(raw);
        LogReceived?.Invoke(clean);

        if (clean.Contains("FATAL", StringComparison.Ordinal))
        {
            FatalErrorOccurred?.Invoke(clean);
        }

        if (clean.Contains("reality verification failed", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("x509: certificate is valid for", StringComparison.OrdinalIgnoreCase))
        {
            string hint = CompatibilityService.IsZapretRunning()
                ? "[ПОДСКАЗКА] Ошибка TLS/Reality: либо часть IP этого узла/ключ в подписке устарели (обновите подписку или выберите другой сервер через URL-test), либо сторонний winws/winws2 ломает рукопожатие на порту 443."
                : "[ПОДСКАЗКА] Ошибка TLS/Reality: проверьте актуальность подписки или переключитесь на другой сервер через URL-test.";
            LogReceived?.Invoke(hint);
        }
    }

    public async Task StopAsync(string? tunInterfaceName = null)
    {
        bool stoppedAny = await Task.Run(() => StopInternal());

        if (!string.IsNullOrWhiteSpace(tunInterfaceName))
        {
            bool adapterPresent = await Task.Run(() => IsNetworkInterfacePresent(tunInterfaceName));
            if (stoppedAny || adapterPresent)
            {
                for (int i = 0; i < 20 && await Task.Run(() => IsNetworkInterfacePresent(tunInterfaceName)); i++)
                {
                    await Task.Delay(150);
                }

                await Task.Delay(500);
            }
        }
    }

    public void Stop() => StopInternal();

    private bool StopInternal()
    {
        Process? procToStop;
        lock (_sync)
        {
            procToStop = _process;
            _process = null;
        }

        if (procToStop == null)
        {
            return false;
        }

        try
        {
            if (!procToStop.HasExited)
            {
                procToStop.Kill(entireProcessTree: true);
                procToStop.WaitForExit(3000);
            }
        }
        catch
        {
            // Ignore race if process exited concurrently.
        }
        finally
        {
            procToStop.Dispose();
            StateChanged?.Invoke(false);
        }

        return true;
    }

    private static bool IsNetworkInterfacePresent(string interfaceName)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(ni =>
                string.Equals(ni.Name, interfaceName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private void CleanupDisconnectedWintunDevices()
    {
        try
        {
            var enumPsi = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = "/enum-devices /class Net /disconnected",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var enumProc = Process.Start(enumPsi);
            if (enumProc == null)
            {
                return;
            }

            string output = enumProc.StandardOutput.ReadToEnd();
            enumProc.WaitForExit(3000);

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                int colon = line.IndexOf(':');
                if (colon < 0)
                {
                    continue;
                }

                string value = line[(colon + 1)..].Trim();
                if (!value.StartsWith(@"SWD\Wintun\", StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith(@"ROOT\WINTUN\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rmPsi = new ProcessStartInfo
                {
                    FileName = "pnputil.exe",
                    Arguments = $"/remove-device \"{value}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var rmProc = Process.Start(rmPsi);
                rmProc?.WaitForExit(3000);
                LogReceived?.Invoke($"[Kagemusha] Удалён зависший Wintun-адаптер: {value}");
            }
        }
        catch
        {
            // Best-effort cleanup; ignore if pnputil is unavailable.
        }
    }

    public void Dispose()
    {
        StopInternal();
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
    }

    private void InitializeJobObject()
    {
        _jobHandle = CreateJobObject(IntPtr.Zero, null);
        if (_jobHandle == IntPtr.Zero)
        {
            return;
        }

        var extendedInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };

        int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(extendedInfo, ptr, false);
            SetInformationJobObject(_jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)length);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiEscapeRegex();

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoType,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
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
