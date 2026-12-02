using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Kagemusha.Models;
using Kagemusha.Services;
using Microsoft.Win32;

namespace Kagemusha;

public sealed class AppRouteItem : INotifyPropertyChanged
{
    private RuleAction? _assignedAction;

    public string FriendlyName { get; init; } = string.Empty;
    public string ExeName { get; init; } = string.Empty;
    public bool IsRunning { get; init; }
    public ImageSource? Icon { get; init; }

    public RuleAction? AssignedAction
    {
        get => _assignedAction;
        set
        {
            if (_assignedAction == value)
            {
                return;
            }

            _assignedAction = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAuto));
            OnPropertyChanged(nameof(IsVpn));
            OnPropertyChanged(nameof(IsDirect));
        }
    }

    public bool IsAuto => _assignedAction == null;
    public bool IsVpn => _assignedAction == RuleAction.Proxy;
    public bool IsDirect => _assignedAction == RuleAction.Direct;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class AppsRoutingWindow : Window
{
    private readonly List<RoutingRule> _rules;
    private List<AppRouteItem> _items = new();

    public bool HasChanges { get; private set; }

    public AppsRoutingWindow(List<RoutingRule> currentRules)
    {
        _rules = currentRules;
        InitializeComponent();
        WindowThemeHelper.AnimateModalOpen(this);
        LoadApps();
        Loaded += (_, _) => SearchBox.Focus();
    }

    private void LoadApps()
    {
        var ruleByExe = new Dictionary<string, RoutingRule>(StringComparer.OrdinalIgnoreCase);
        foreach (RoutingRule rule in _rules)
        {
            if (rule.Enabled && rule.Type == RuleType.ProcessName && !string.IsNullOrWhiteSpace(rule.Value))
            {
                ruleByExe.TryAdd(rule.Value.Trim(), rule);
            }
        }

        var map = new Dictionary<string, AppRouteItem>(StringComparer.OrdinalIgnoreCase);

        foreach (Process p in Process.GetProcesses())
        {
            try
            {
                string exe = $"{p.ProcessName}.exe";
                string title = p.MainWindowTitle;
                string? fullPath = null;
                try
                {
                    fullPath = p.MainModule?.FileName;
                }
                catch
                {
                    // Access denied for elevated/system processes.
                }

                ImageSource? icon = ProcessIconService.GetIconForProcess(exe, fullPath);
                ruleByExe.TryGetValue(exe, out RoutingRule? existingRule);

                string friendly = !string.IsNullOrWhiteSpace(existingRule?.DisplayName)
                    ? existingRule.DisplayName
                    : (!string.IsNullOrWhiteSpace(title) ? title : Path.GetFileNameWithoutExtension(exe));

                if (!map.TryGetValue(exe, out AppRouteItem? existing) ||
                    (string.Equals(existing.FriendlyName, Path.GetFileNameWithoutExtension(exe), StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(title)))
                {
                    map[exe] = new AppRouteItem
                    {
                        FriendlyName = friendly,
                        ExeName = exe,
                        IsRunning = true,
                        Icon = icon ?? existing?.Icon,
                        AssignedAction = existingRule?.Action
                    };
                }
            }
            catch
            {
                // Ignore transient processes.
            }
            finally
            {
                p.Dispose();
            }
        }

        foreach ((string exe, RoutingRule rule) in ruleByExe)
        {
            if (!map.ContainsKey(exe))
            {
                map[exe] = new AppRouteItem
                {
                    FriendlyName = rule.FriendlyTitle,
                    ExeName = exe,
                    IsRunning = false,
                    Icon = ProcessIconService.GetIconForProcess(exe),
                    AssignedAction = rule.Action
                };
            }
        }

        _items = map.Values
            .OrderByDescending(i => i.AssignedAction != null)
            .ThenByDescending(i => i.IsRunning)
            .ThenBy(i => i.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = SearchBox.Text.Trim();
        IEnumerable<AppRouteItem> filtered = string.IsNullOrEmpty(q)
            ? _items
            : _items.Where(i =>
                i.FriendlyName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.ExeName.Contains(q, StringComparison.OrdinalIgnoreCase));

        AppsList.ItemsSource = filtered.ToList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ModeAuto_Click(object sender, RoutedEventArgs e) => SetAppAction(sender, null);
    private void ModeVpn_Click(object sender, RoutedEventArgs e) => SetAppAction(sender, RuleAction.Proxy);
    private void ModeDirect_Click(object sender, RoutedEventArgs e) => SetAppAction(sender, RuleAction.Direct);

    private void SetAppAction(object sender, RuleAction? action)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not AppRouteItem item)
        {
            return;
        }

        item.AssignedAction = action;
        HasChanges = true;

        RoutingRule? existing = _rules.FirstOrDefault(r =>
            r.Type == RuleType.ProcessName &&
            string.Equals(r.Value.Trim(), item.ExeName, StringComparison.OrdinalIgnoreCase));

        if (action == null)
        {
            if (existing != null)
            {
                _rules.Remove(existing);
            }
            return;
        }

        if (existing != null)
        {
            existing.Enabled = true;
            existing.Action = action.Value;
        }
        else
        {
            _rules.Insert(0, new RoutingRule
            {
                Enabled = true,
                Type = RuleType.ProcessName,
                Value = item.ExeName,
                DisplayName = item.FriendlyName,
                Action = action.Value,
                Icon = item.Icon
            });
        }
    }

    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Программы (*.exe)|*.exe",
            Title = "Выберите .exe файл"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        string exe = Path.GetFileName(dialog.FileName);
        ImageSource? icon = ProcessIconService.GetIconForProcess(exe, dialog.FileName);

        if (!_items.Any(i => string.Equals(i.ExeName, exe, StringComparison.OrdinalIgnoreCase)))
        {
            _items.Insert(0, new AppRouteItem
            {
                FriendlyName = Path.GetFileNameWithoutExtension(exe),
                ExeName = exe,
                IsRunning = false,
                Icon = icon,
                AssignedAction = RuleAction.Proxy
            });

            _rules.Insert(0, new RoutingRule
            {
                Enabled = true,
                Type = RuleType.ProcessName,
                Value = exe,
                Action = RuleAction.Proxy,
                Icon = icon
            });
            HasChanges = true;
            ApplyFilter();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
