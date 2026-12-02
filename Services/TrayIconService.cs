using Kagemusha.Models;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace Kagemusha.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _toggleMenuItem;
    private readonly Forms.ToolStripMenuItem _transportMenu;
    private readonly Forms.ToolStripMenuItem _modeMenu;
    private readonly Forms.ToolStripMenuItem _serverMenu;
    private readonly Drawing.Icon _disconnectedIcon;
    private readonly Drawing.Icon _connectedIcon;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleConnectionRequested;
    public event Action<ConnectionMode>? ConnectionModeSelected;
    public event Action<RoutingMode>? RoutingModeSelected;
    public event Action<VlessNode>? ServerSelected;
    public event Action<bool>? AutoSelectToggled;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _disconnectedIcon = CreateLogoTrayIcon(connected: false);
        _connectedIcon = CreateLogoTrayIcon(connected: true);

        var menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem(LocalizationService.Pick("Открыть Kagemusha", "Open Kagemusha"));
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        _toggleMenuItem = new Forms.ToolStripMenuItem(LocalizationService.Pick("Подключить", "Connect"));
        _toggleMenuItem.Click += (_, _) => ToggleConnectionRequested?.Invoke();

        _transportMenu = new Forms.ToolStripMenuItem(LocalizationService.Pick("Транспорт", "Transport"));
        _modeMenu = new Forms.ToolStripMenuItem(LocalizationService.Pick("Режим маршрутизации", "Routing Mode"));
        _serverMenu = new Forms.ToolStripMenuItem(LocalizationService.Pick("Сервер", "Server"));

        var exitItem = new Forms.ToolStripMenuItem(LocalizationService.Pick("Выход", "Exit"));
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(_toggleMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_transportMenu);
        menu.Items.Add(_modeMenu);
        menu.Items.Add(_serverMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "Kagemusha — отключено",
            Icon = _disconnectedIcon,
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.ShowBalloonTip(
                3000,
                title,
                message,
                isWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    public void RefreshMenu(AppSettings settings, bool connected, string? activeNodeName = null)
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.Icon = connected ? _connectedIcon : _disconnectedIcon;
        string modeLabel = settings.ConnectionMode == ConnectionMode.Tun ? "TUN" : "Прокси";
        _toggleMenuItem.Text = connected ? $"Отключить ({modeLabel})" : $"Подключить ({modeLabel})";

        string rawText = connected
            ? $"Kagemusha ({modeLabel}) — {activeNodeName ?? "Подключено"}"
            : "Kagemusha — отключено";
        _notifyIcon.Text = rawText.Length > 63 ? rawText[..63] : rawText;

        _transportMenu.DropDownItems.Clear();
        var tunItem = new Forms.ToolStripMenuItem("TUN режим (весь ПК)")
        {
            Checked = settings.ConnectionMode == ConnectionMode.Tun
        };
        tunItem.Click += (_, _) => ConnectionModeSelected?.Invoke(ConnectionMode.Tun);

        var sysProxyItem = new Forms.ToolStripMenuItem("Системный прокси (без драйвера)")
        {
            Checked = settings.ConnectionMode == ConnectionMode.SystemProxy
        };
        sysProxyItem.Click += (_, _) => ConnectionModeSelected?.Invoke(ConnectionMode.SystemProxy);

        _transportMenu.DropDownItems.Add(tunItem);
        _transportMenu.DropDownItems.Add(sysProxyItem);

        _modeMenu.DropDownItems.Clear();
        foreach (RoutingMode m in Enum.GetValues<RoutingMode>())
        {
            string title = m switch
            {
                RoutingMode.Whitelist => "Whitelist (только выбранное)",
                RoutingMode.Blacklist => "Blacklist (всё кроме исключений)",
                RoutingMode.Global => "Global (весь трафик)",
                _ => m.ToString()
            };

            var item = new Forms.ToolStripMenuItem(title) { Checked = settings.Mode == m };
            RoutingMode captured = m;
            item.Click += (_, _) => RoutingModeSelected?.Invoke(captured);
            _modeMenu.DropDownItems.Add(item);
        }

        _serverMenu.DropDownItems.Clear();
        var autoItem = new Forms.ToolStripMenuItem("Автовыбор (urltest)")
        {
            Checked = settings.AutoSelectBest
        };
        autoItem.Click += (_, _) => AutoSelectToggled?.Invoke(!settings.AutoSelectBest);
        _serverMenu.DropDownItems.Add(autoItem);

        List<VlessNode> realNodes = settings.Nodes
            .Where(n => !SubscriptionService.IsPlaceholderNode(n))
            .OrderByDescending(n => n.IsFavorite)
            .Take(15)
            .ToList();

        if (realNodes.Count > 0)
        {
            _serverMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            foreach (VlessNode node in realNodes)
            {
                string prefix = node.IsFavorite ? "★ " : string.Empty;
                var nodeItem = new Forms.ToolStripMenuItem($"{prefix}{node.DisplayName}")
                {
                    Checked = !settings.AutoSelectBest &&
                              string.Equals(node.Name, settings.SelectedNodeName, StringComparison.Ordinal)
                };
                VlessNode captured = node;
                nodeItem.Click += (_, _) => ServerSelected?.Invoke(captured);
                _serverMenu.DropDownItems.Add(nodeItem);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _disconnectedIcon.Dispose();
        _connectedIcon.Dispose();
    }

    private static Drawing.Icon CreateLogoTrayIcon(bool connected)
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Resources/logo.png"));
            if (streamInfo != null)
            {
                using var srcStream = streamInfo.Stream;
                using var srcImg = Drawing.Image.FromStream(srcStream);
                using var bitmap = new Drawing.Bitmap(32, 32);
                using (Drawing.Graphics g = Drawing.Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = Drawing2D.SmoothingMode.HighQuality;
                    g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.Clear(Drawing.Color.Transparent);
                    g.DrawImage(srcImg, 0, 0, 32, 32);

                    if (connected)
                    {
                        using var borderBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 24, 28));
                        g.FillEllipse(borderBrush, 20, 20, 12, 12);
                        using var dotBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(52, 211, 153));
                        g.FillEllipse(dotBrush, 22, 22, 8, 8);
                    }
                }

                IntPtr hIcon = bitmap.GetHicon();
                try
                {
                    using var temp = Drawing.Icon.FromHandle(hIcon);
                    return (Drawing.Icon)temp.Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }
        catch
        {
        }

        return CreateCircleIcon(connected
            ? Drawing.Color.FromArgb(52, 211, 153)
            : Drawing.Color.FromArgb(140, 150, 165));
    }

    private static Drawing.Icon CreateCircleIcon(Drawing.Color fillColor)
    {
        using var bitmap = new Drawing.Bitmap(16, 16);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 24, 28));
            g.FillEllipse(bgBrush, 1, 1, 14, 14);

            using var innerBrush = new Drawing.SolidBrush(fillColor);
            g.FillEllipse(innerBrush, 3, 3, 10, 10);
        }

        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
