using System.Security.Cryptography;
using System.Text;
using Kagemusha.Models;
using Microsoft.Win32;

namespace Kagemusha.Services;

public static class HwidService
{
    public static string GetOrCreateHwid(AppSettings settings)
    {
        string? machineGuid = TryReadMachineGuid();
        if (!string.IsNullOrWhiteSpace(machineGuid))
        {
            return ComputeSha256Hex32($"Kagemusha:{machineGuid.Trim()}");
        }

        if (string.IsNullOrWhiteSpace(settings.FallbackDeviceHwid))
        {
            settings.FallbackDeviceHwid = Guid.NewGuid().ToString("N");
        }

        return ComputeSha256Hex32($"Kagemusha:{settings.FallbackDeviceHwid}");
    }

    public static string GetDeviceOs() => "Windows";

    public static string GetOsVersion() => Environment.OSVersion.Version.ToString();

    public static string GetDeviceModel() => Environment.MachineName;

    private static string? TryReadMachineGuid()
    {
        try
        {
            using RegistryKey? baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? subKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return subKey?.GetValue("MachineGuid")?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeSha256Hex32(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }
}
