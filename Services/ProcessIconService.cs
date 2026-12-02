using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace Kagemusha.Services;

public static class ProcessIconService
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? GetIconForProcess(string processNameOrExe, string? explicitFullPath = null)
    {
        if (string.IsNullOrWhiteSpace(processNameOrExe) && string.IsNullOrWhiteSpace(explicitFullPath))
        {
            return null;
        }

        string cacheKey = !string.IsNullOrWhiteSpace(explicitFullPath)
            ? explicitFullPath
            : processNameOrExe.Trim();

        if (Cache.TryGetValue(cacheKey, out ImageSource? cached))
        {
            return cached;
        }

        string? resolvedPath = !string.IsNullOrWhiteSpace(explicitFullPath) && File.Exists(explicitFullPath)
            ? explicitFullPath
            : FindRunningProcessPath(processNameOrExe);

        ImageSource? icon = resolvedPath != null ? ExtractFromFile(resolvedPath) : null;
        Cache[cacheKey] = icon;
        if (icon != null && !string.IsNullOrWhiteSpace(processNameOrExe))
        {
            Cache[processNameOrExe.Trim()] = icon;
        }

        return icon;
    }

    public static ImageSource? ExtractFromFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using Drawing.Icon? icon = Drawing.Icon.ExtractAssociatedIcon(filePath);
            if (icon == null)
            {
                return null;
            }

            IntPtr hIcon = icon.Handle;
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(24, 24));
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindRunningProcessPath(string processNameOrExe)
    {
        string targetName = Path.GetFileNameWithoutExtension(processNameOrExe.Trim());
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return null;
        }

        try
        {
            foreach (Process p in Process.GetProcessesByName(targetName))
            {
                try
                {
                    string? fullPath = p.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
                catch
                {
                    // Access denied for elevated/system processes; skip.
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
