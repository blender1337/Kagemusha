using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Kagemusha.Services;

namespace Kagemusha;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Kagemusha_SingleInstance_Mutex";
    private const string ShowWindowEventName = @"Local\Kagemusha_ShowWindow_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private bool _isShuttingDown;

    public bool IsCleanShutdown { get; set; }
    public CoreRunnerService CoreRunner { get; } = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            int code = await SelfTestService.RunAsync();
            CoreRunner.Dispose();
            Shutdown(code);
            return;
        }

        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowWindowEventName);
                ev.Set();
            }
            catch
            {
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        StartShowWindowListener();

        bool startMinimized = e.Args.Any(a =>
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        bool handlingException = false;
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (handlingException)
            {
                return;
            }

            handlingException = true;
            try
            {
                bool killSwitchActive = KillSwitchService.IsEngaged;
                SystemProxyService.Disable();
                CoreRunner.Dispose();
                string extra = killSwitchActive
                    ? "\n\nKill Switch остался активным для защиты трафика. Сбросить правила можно в Настройках («Починить интернет» / «Сбросить правило»)."
                    : string.Empty;
                MessageBox.Show(
                    $"Неожиданная ошибка:\n{args.Exception.Message}{extra}",
                    "Kagemusha",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                handlingException = false;
            }
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            _isShuttingDown = true;
            _showWindowEvent?.Set();
            _showWindowEvent?.Dispose();
            _instanceMutex?.Dispose();
            if (IsCleanShutdown || !KillSwitchService.IsEngaged)
            {
                KillSwitchService.Disable();
            }
            SystemProxyService.Disable();
            CoreRunner.Dispose();
        };

        var mainWindow = new MainWindow(CoreRunner, startMinimized);
        MainWindow = mainWindow;
        if (startMinimized)
        {
            mainWindow.ShowActivated = false;
            mainWindow.ShowInTaskbar = false;
            mainWindow.Opacity = 0;
            mainWindow.Show();
            mainWindow.Hide();
            mainWindow.Opacity = 1;
            mainWindow.ShowInTaskbar = true;
        }
        else
        {
            mainWindow.Show();
        }
    }

    private void StartShowWindowListener()
    {
        if (_showWindowEvent == null)
        {
            return;
        }

        var thread = new Thread(() =>
        {
            while (!_isShuttingDown && _showWindowEvent != null)
            {
                try
                {
                    if (!_showWindowEvent.WaitOne())
                    {
                        continue;
                    }
                }
                catch
                {
                    break;
                }

                if (_isShuttingDown)
                {
                    break;
                }

                Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow == null)
                    {
                        return;
                    }

                    if (!MainWindow.IsVisible)
                    {
                        MainWindow.Show();
                    }

                    if (MainWindow.WindowState == WindowState.Minimized)
                    {
                        MainWindow.WindowState = WindowState.Normal;
                    }

                    MainWindow.Activate();
                    MainWindow.Topmost = true;
                    MainWindow.Topmost = false;
                });
            }
        })
        {
            IsBackground = true,
            Name = "KagemushaShowWindowListener"
        };
        thread.Start();
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);
}
