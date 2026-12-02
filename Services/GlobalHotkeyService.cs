using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Kagemusha.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private const int VpnHotkeyId = 0x4C56;
    private const int ZapretHotkeyId = 0x4C5A;
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkV = 0x56;
    private const uint VkZ = 0x5A;

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _vpnRegistered;
    private bool _zapretRegistered;

    public event Action? HotkeyPressed;
    public event Action? ZapretHotkeyPressed;

    public void Attach(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    public bool SetEnabled(bool vpnEnabled, bool zapretEnabled = false)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        UnregisterAll();

        bool ok = true;
        if (vpnEnabled)
        {
            _vpnRegistered = RegisterHotKey(_hwnd, VpnHotkeyId, ModControl | ModAlt | ModNoRepeat, VkV);
            ok &= _vpnRegistered;
        }

        if (zapretEnabled)
        {
            _zapretRegistered = RegisterHotKey(_hwnd, ZapretHotkeyId, ModControl | ModAlt | ModNoRepeat, VkZ);
            ok &= _zapretRegistered;
        }

        return ok;
    }

    private void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_vpnRegistered)
        {
            UnregisterHotKey(_hwnd, VpnHotkeyId);
            _vpnRegistered = false;
        }

        if (_zapretRegistered)
        {
            UnregisterHotKey(_hwnd, ZapretHotkeyId);
            _zapretRegistered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id == VpnHotkeyId)
            {
                HotkeyPressed?.Invoke();
                handled = true;
            }
            else if (id == ZapretHotkeyId)
            {
                ZapretHotkeyPressed?.Invoke();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
