using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Kagemusha.Services;
using Microsoft.Win32;

namespace Kagemusha;

public sealed class ProcessItem
{
    public string ExeName { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public bool HasTitle => !string.IsNullOrWhiteSpace(WindowTitle);
}

public partial class ProcessPickerWindow : Window
{
    private List<ProcessItem> _allProcesses = new();

    public string? SelectedProcessExe { get; private set; }

    public ProcessPickerWindow()
    {
        InitializeComponent();
        WindowThemeHelper.AnimateModalOpen(this);
        LoadProcesses();
        Loaded += (_, _) => SearchBox.Focus();
    }

    private void LoadProcesses()
    {
        var map = new Dictionary<string, ProcessItem>(StringComparer.OrdinalIgnoreCase);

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

                if (!map.TryGetValue(exe, out ProcessItem? existing) ||
                    (string.IsNullOrWhiteSpace(existing.WindowTitle) && !string.IsNullOrWhiteSpace(title)))
                {
                    map[exe] = new ProcessItem
                    {
                        ExeName = exe,
                        WindowTitle = title,
                        Icon = icon ?? existing?.Icon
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

        _allProcesses = map.Values
            .OrderByDescending(i => i.HasTitle)
            .ThenBy(i => i.ExeName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string query = SearchBox.Text.Trim();
        IEnumerable<ProcessItem> filtered = string.IsNullOrEmpty(query)
            ? _allProcesses
            : _allProcesses.Where(p =>
                p.ExeName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase));

        ProcessList.ItemsSource = filtered.ToList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadProcesses();

    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Программы (*.exe)|*.exe",
            Title = "Выберите исполняемый файл (.exe)"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            string exeName = Path.GetFileName(dialog.FileName);
            _ = ProcessIconService.GetIconForProcess(exeName, dialog.FileName);
            SelectedProcessExe = exeName;
            DialogResult = true;
            Close();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Select_Click(object sender, RoutedEventArgs e) => ConfirmSelection();

    private void ProcessList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ConfirmSelection();

    private void ConfirmSelection()
    {
        if (ProcessList.SelectedItem is ProcessItem selected)
        {
            SelectedProcessExe = selected.ExeName;
            DialogResult = true;
            Close();
        }
    }
}
