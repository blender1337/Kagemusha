using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KagemushaSetup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
    }
}

internal sealed class SetupForm : Form
{
    private readonly TextBox _pathBox;
    private readonly CheckBox _desktopCheck;
    private readonly CheckBox _startMenuCheck;
    private readonly CheckBox _launchCheck;
    private readonly ProgressBar _progress;
    private readonly Label _statusLabel;
    private readonly Button _installBtn;
    private readonly Button _browseBtn;
    private readonly Label _subLabel;
    private readonly Label _pathLabel;
    private readonly Button _langBtn;
    private bool _isEn = !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase);

    private string T(string ru, string en) => _isEn ? en : ru;

    public SetupForm()
    {
        Text = "Установка Kagemusha v3.0";
        Width = 520;
        Height = 350;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0x11, 0x13, 0x18);
        ForeColor = Color.FromArgb(0xF3, 0xF4, 0xF6);
        Font = new Font("Segoe UI", 9.5f);

        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
        }

        var title = new Label
        {
            Text = "Kagemusha VPN Client",
            Font = new Font("Segoe UI", 16f, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(24, 20),
            AutoSize = true
        };

        _subLabel = new Label
        {
            ForeColor = Color.FromArgb(0x9C, 0xA3, 0xAF),
            Location = new Point(24, 52),
            AutoSize = true
        };

        _langBtn = new Button
        {
            Location = new Point(432, 20),
            Width = 56,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0x1F, 0x24, 0x2E),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold)
        };
        _langBtn.FlatAppearance.BorderColor = Color.FromArgb(0x2E, 0x35, 0x44);
        _langBtn.Click += (_, _) =>
        {
            _isEn = !_isEn;
            ApplyLocalization();
        };

        _pathLabel = new Label
        {
            ForeColor = Color.FromArgb(0xD1, 0xD5, 0xDB),
            Location = new Point(24, 92),
            AutoSize = true
        };

        _pathBox = new TextBox
        {
            Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Kagemusha"),
            Location = new Point(24, 116),
            Width = 370,
            BackColor = Color.FromArgb(0x18, 0x1B, 0x22),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };

        _browseBtn = new Button
        {
            Text = "Обзор...",
            Location = new Point(402, 115),
            Width = 86,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0x1F, 0x24, 0x2E),
            ForeColor = Color.White
        };
        _browseBtn.FlatAppearance.BorderColor = Color.FromArgb(0x2E, 0x35, 0x44);
        _browseBtn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _pathBox.Text };
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                _pathBox.Text = Path.Combine(dlg.SelectedPath, "Kagemusha");
            }
        };

        _desktopCheck = new CheckBox
        {
            Text = "Создать ярлык на рабочем столе",
            Checked = true,
            Location = new Point(24, 156),
            AutoSize = true
        };

        _startMenuCheck = new CheckBox
        {
            Text = "Создать ярлык в меню «Пуск»",
            Checked = true,
            Location = new Point(24, 182),
            AutoSize = true
        };

        _launchCheck = new CheckBox
        {
            Text = "Запустить Kagemusha после установки",
            Checked = true,
            Location = new Point(24, 208),
            AutoSize = true
        };

        _progress = new ProgressBar
        {
            Location = new Point(24, 244),
            Width = 464,
            Height = 10,
            Minimum = 0,
            Maximum = 100
        };

        _statusLabel = new Label
        {
            Text = "Готово к установке",
            ForeColor = Color.FromArgb(0x9C, 0xA3, 0xAF),
            Location = new Point(24, 264),
            Width = 340
        };

        _installBtn = new Button
        {
            Text = "Установить",
            Location = new Point(378, 260),
            Width = 110,
            Height = 32,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0x2B, 0x16, 0x1B),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        };
        _installBtn.FlatAppearance.BorderColor = Color.FromArgb(0xEF, 0x44, 0x44);
        _installBtn.Click += async (_, _) => await InstallAsync();

        Controls.AddRange(new Control[]
        {
            title, _subLabel, _langBtn, _pathLabel, _pathBox, _browseBtn,
            _desktopCheck, _startMenuCheck, _launchCheck,
            _progress, _statusLabel, _installBtn
        });
        ApplyLocalization();
    }

    private void ApplyLocalization()
    {
        Text = T("Установка Kagemusha v3.0", "Kagemusha v3.0 Setup");
        _subLabel.Text = T("Мастер установки v3.0 (sing-box + встроенный zapret)", "Setup Wizard v3.0 (sing-box + built-in zapret)");
        _langBtn.Text = _isEn ? "RU" : "EN";
        _pathLabel.Text = T("Папка установки:", "Installation folder:");
        _browseBtn.Text = T("Обзор...", "Browse...");
        _desktopCheck.Text = T("Создать ярлык на рабочем столе", "Create Desktop shortcut");
        _startMenuCheck.Text = T("Создать ярлык в меню «Пуск»", "Create Start Menu shortcut");
        _launchCheck.Text = T("Запустить Kagemusha после установки", "Launch Kagemusha after installation");
        if (_installBtn.Enabled)
        {
            _statusLabel.Text = T("Готово к установке", "Ready to install");
        }
        _installBtn.Text = T("Установить", "Install");
    }

    private async Task InstallAsync()
    {
        string targetDir = _pathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show(T("Укажите папку установки.", "Please specify an installation folder."), "Kagemusha Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _installBtn.Enabled = false;
        _browseBtn.Enabled = false;
        _pathBox.Enabled = false;
        _langBtn.Enabled = false;

        try
        {
            _statusLabel.Text = T("Остановка запущенных процессов...", "Stopping running processes...");
            _progress.Value = 15;
            await Task.Run(() =>
            {
                foreach (string name in new[] { "Kagemusha", "sing-box", "winws", "winws2" })
                {
                    foreach (Process p in Process.GetProcessesByName(name))
                    {
                        try { p.Kill(true); p.WaitForExit(1500); } catch { } finally { p.Dispose(); }
                    }
                }
            });

            _statusLabel.Text = T("Распаковка файлов Kagemusha...", "Extracting Kagemusha files...");
            _progress.Value = 45;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(targetDir);
                using Stream? res = Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("KagemushaSetup.payload.zip");
                if (res == null)
                {
                    throw new InvalidOperationException(T("Встроенный архив payload.zip не найден.", "Embedded payload.zip archive not found."));
                }

                using var archive = new ZipArchive(res, ZipArchiveMode.Read);
                archive.ExtractToDirectory(targetDir, overwriteFiles: true);
            });

            string exePath = Path.Combine(targetDir, "Kagemusha.exe");
            _progress.Value = 75;
            _statusLabel.Text = T("Создание ярлыков и регистрация...", "Creating shortcuts and registering...");

            if (_desktopCheck.Checked)
            {
                string desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "Kagemusha.lnk");
                CreateShortcut(desktopLnk, exePath, targetDir);
            }

            if (_startMenuCheck.Checked)
            {
                string startDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                    "Kagemusha");
                Directory.CreateDirectory(startDir);
                CreateShortcut(Path.Combine(startDir, "Kagemusha.lnk"), exePath, targetDir);
            }

            RegisterUninstaller(targetDir, exePath);
            _progress.Value = 100;
            _statusLabel.Text = T("Установка успешно завершена!", "Installation completed successfully!");

            if (_launchCheck.Checked && File.Exists(exePath))
            {
                Process.Start(new ProcessStartInfo(exePath)
                {
                    WorkingDirectory = targetDir,
                    UseShellExecute = true
                });
            }

            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(T($"Ошибка установки:\n{ex.Message}", $"Installation error:\n{ex.Message}"), "Kagemusha Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _installBtn.Enabled = true;
            _browseBtn.Enabled = true;
            _pathBox.Enabled = true;
            _langBtn.Enabled = true;
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetExe, string workingDir)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null)
        {
            return;
        }

        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell == null)
        {
            return;
        }

        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetExe;
        shortcut.WorkingDirectory = workingDir;
        shortcut.IconLocation = targetExe;
        shortcut.Save();
    }

    private static void RegisterUninstaller(string installDir, string exePath)
    {
        try
        {
            string uninstallCmd = Path.Combine(installDir, "uninstall.cmd");
            string desktopLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "Kagemusha.lnk");
            string startDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                "Kagemusha");

            string trimmedDir = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leafName = Path.GetFileName(trimmedDir);
            string? rootPath = Path.GetPathRoot(trimmedDir);
            bool safeWholeDirDelete = !string.IsNullOrWhiteSpace(leafName) &&
                                      !string.Equals(trimmedDir, rootPath?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(leafName, "Kagemusha", StringComparison.OrdinalIgnoreCase);

            var cmdLines = new List<string>
            {
                "@echo off",
                "taskkill /F /IM Kagemusha.exe >nul 2>&1",
                "taskkill /F /IM sing-box.exe >nul 2>&1",
                "taskkill /F /IM winws.exe >nul 2>&1",
                "taskkill /F /IM winws2.exe >nul 2>&1",
                "netsh advfirewall firewall delete rule name=\"Kagemusha_SingBox_Inbound\" >nul 2>&1",
                "netsh advfirewall firewall delete rule name=\"KagemushaKillSwitch_BlockOut\" >nul 2>&1",
                "netsh advfirewall firewall delete rule name=\"KagemushaKillSwitch_AllowCore\" >nul 2>&1",
                "netsh advfirewall firewall delete rule name=\"KagemushaKillSwitch_AllowApp\" >nul 2>&1",
                "netsh advfirewall firewall delete rule name=\"KagemushaKillSwitch_AllowLan\" >nul 2>&1",
                "netsh advfirewall firewall delete rule name=\"KagemushaKillSwitch_AllowDns\" >nul 2>&1",
                "schtasks /Delete /TN \"KagemushaAutostart\" /F >nul 2>&1",
                $"del /F /Q \"{desktopLnk}\" >nul 2>&1",
                $"rmdir /S /Q \"{startDir}\" >nul 2>&1",
                "reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\Kagemusha\" /f >nul 2>&1"
            };

            if (safeWholeDirDelete)
            {
                cmdLines.Add($"start \"\" /b cmd /c \"timeout /t 1 >nul & rmdir /S /Q \"\"{trimmedDir}\"\"\"");
            }
            else
            {
                cmdLines.Add($"start \"\" /b cmd /c \"timeout /t 1 >nul & rmdir /S /Q \"\"{Path.Combine(trimmedDir, "core")}\"\" & rmdir /S /Q \"\"{Path.Combine(trimmedDir, "data")}\"\" & del /F /Q \"\"{exePath}\"\" & del /F /Q \"\"{uninstallCmd}\"\"\"");
            }

            string cmdBody = string.Join("\r\n", cmdLines);
            File.WriteAllText(uninstallCmd, cmdBody);

            using RegistryKey? key = Registry.LocalMachine.CreateSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Kagemusha");
            if (key != null)
            {
                key.SetValue("DisplayName", "Kagemusha VPN Client");
                key.SetValue("DisplayVersion", "3.0");
                key.SetValue("Publisher", "Kagemusha");
                key.SetValue("DisplayIcon", exePath);
                key.SetValue("InstallLocation", installDir);
                key.SetValue("UninstallString", $"\"{uninstallCmd}\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }
        catch
        {
        }
    }
}
