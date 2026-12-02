using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Kagemusha.Services;

public static class SystemProxyService
{
    private const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string BypassList =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;26.*;<local>";

    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    public static bool IsApplied { get; private set; }

    public static void Enable(int port)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true);
        if (key == null)
        {
            throw new InvalidOperationException("Не удалось открыть ветку реестра Internet Settings.");
        }

        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", $"127.0.0.1:{port}", RegistryValueKind.String);
        key.SetValue("ProxyOverride", BypassList, RegistryValueKind.String);
        NotifyInternetOptionsChanged();
        IsApplied = true;
    }

    public static void Disable()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true);
            if (key != null)
            {
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                NotifyInternetOptionsChanged();
            }
        }
        catch
        {
            // Best-effort cleanup on exit.
        }
        finally
        {
            IsApplied = false;
        }
    }

    private static void NotifyInternetOptionsChanged()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(
        IntPtr hInternet,
        int dwOption,
        IntPtr lpBuffer,
        int dwBufferLength);
}
