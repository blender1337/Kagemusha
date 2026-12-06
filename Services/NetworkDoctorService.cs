using System.Diagnostics;

namespace Kagemusha.Services;

public static class NetworkDoctorService
{
    public static async Task<string> RepairNetworkAsync()
    {
        return await Task.Run(() =>
        {
            var report = new List<string>();

            try
            {
                SystemProxyService.Disable();
                report.Add("Системный прокси сброшен (ProxyEnable = 0)");
            }
            catch (Exception ex)
            {
                report.Add($"Ошибка сброса прокси: {ex.Message}");
            }

            try
            {
                KillSwitchService.Disable();
                report.Add("Правила Kill Switch в Firewall очищены");
            }
            catch (Exception ex)
            {
                report.Add($"Ошибка очистки Firewall: {ex.Message}");
            }

            int killedSingBox = KillProcessesByName("sing-box");
            int killedWinws = KillProcessesByName("winws");
            int killedWinws2 = KillProcessesByName("winws2");
            ZapretService.StopWinDivertDriverServices();
            report.Add($"Завершено зависших процессов: sing-box ({killedSingBox}), winws ({killedWinws}), winws2 ({killedWinws2})");
            report.Add("Служба драйвера WinDivert остановлена (если была активна)");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ipconfig.exe",
                    Arguments = "/flushdns",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(3000);
                report.Add("DNS-кэш Windows очищен (/flushdns)");
            }
            catch (Exception ex)
            {
                report.Add($"Не удалось очистить DNS-кэш: {ex.Message}");
            }

            return string.Join(Environment.NewLine, report);
        });
    }

    private static int KillProcessesByName(string name)
    {
        int count = 0;
        foreach (Process proc in Process.GetProcessesByName(name))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
                count++;
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
            }
        }
        return count;
    }
}
