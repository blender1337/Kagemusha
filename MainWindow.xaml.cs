using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kagemusha.Models;
using Kagemusha.Services;
using Microsoft.Win32;

namespace Kagemusha;

public partial class MainWindow : Window
{
    private const int MaxLogLines = 500;
    private const int SparklineHistorySize = 45;

    private readonly CoreRunnerService _coreRunner;
    private readonly SettingsService _settingsService = new();
    private readonly ZapretService _zapretService;
    private readonly SubscriptionService _subscriptionService = new();
    private readonly ClashApiService _clashApi = new();
    private readonly TrayIconService _trayService = new();
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly ObservableCollection<RoutingRule> _rules = new();
    private readonly Queue<string> _logLines = new();
    private readonly ConcurrentQueue<string> _pendingLogLines = new();
    private readonly Queue<long> _dlHistory = new();
    private readonly Queue<long> _ulHistory = new();
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private AppSettings _settings = new();
    private List<VlessNode> _allNodes = new();
    private Dictionary<string, string> _tagToNodeName = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _nodeNameToTag = new(StringComparer.Ordinal);
    private string _activeSelectorGroupTag = "proxy";
    private string _activeTunInterfaceName = "KagemushaTun";
    private string? _activeUrlTestNodeName;
    private DateTime? _connectedSinceUtc;
    private long _sessionDlBytes;
    private long _sessionUlBytes;
    private CancellationTokenSource? _restartDebounceCts;
    private bool _isInitializing = true;
    private bool _isExplicitExit;
    private bool _isExplicitDisconnect;
    private bool _isTransitioning;
    private bool _isConnPaused;
    private bool _isFetchingConnections;
    private int _autoReconnectAttempts;
    private int _uiPollTick;
    private int _watchdogFailures;
    private bool _isWatchdogChecking;
    private bool _startupTasksStarted;
    private DateTime _lastRiskBadgeCheckUtc = DateTime.MinValue;

    public MainWindow(CoreRunnerService coreRunner, bool startMinimized = false)
    {
        _coreRunner = coreRunner;
        _zapretService = new ZapretService(_settingsService.DataDirectory);
        InitializeComponent();

        for (int i = 0; i < SparklineHistorySize; i++)
        {
            _dlHistory.Enqueue(0);
            _ulHistory.Enqueue(0);
        }

        _coreRunner.LogReceived += OnCoreLogReceived;
        _coreRunner.FatalErrorOccurred += OnCoreFatalError;
        _coreRunner.StateChanged += OnCoreStateChanged;
        _zapretService.LogReceived += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));
        _zapretService.StateChanged += _ => Dispatcher.BeginInvoke(RefreshZapretUi);
        _clashApi.TrafficTick += OnTrafficTick;
        FlagIconService.FlagLoaded += OnFlagLoaded;

        _trayService.OpenRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _trayService.ToggleConnectionRequested += () => Dispatcher.Invoke(async () => await ToggleConnectionAsync());
        _trayService.ConnectionModeSelected += mode => Dispatcher.Invoke(async () => await ApplyTrayConnectionModeAsync(mode));
        _trayService.RoutingModeSelected += mode => Dispatcher.Invoke(async () => await ApplyTrayRoutingModeAsync(mode));
        _trayService.ServerSelected += node => Dispatcher.Invoke(async () => await ApplyTrayServerAsync(node));
        _trayService.AutoSelectToggled += enabled => Dispatcher.Invoke(async () => await ApplyTrayAutoSelectAsync(enabled));
        _trayService.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        SourceInitialized += (_, _) =>
        {
            _hotkeyService.Attach(this);
            _hotkeyService.HotkeyPressed += () => Dispatcher.Invoke(async () => await ToggleConnectionAsync());
            _hotkeyService.ZapretHotkeyPressed += () => Dispatcher.Invoke(() =>
            {
                ZapretDashToggle.IsChecked = !_zapretService.IsRunning;
                ZapretToggle_Click(ZapretDashToggle, new RoutedEventArgs());
            });
            _hotkeyService.SetEnabled(_settings.EnableGlobalHotkey, _settings.EnableZapretHotkey);
        };

        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        LoadInitialState();
        _ = Dispatcher.BeginInvoke(async () => await HandleStartupTasksAsync());
    }

    private void LoadInitialState()
    {
        _isInitializing = true;
        _settings = _settingsService.Load();

        SubscriptionUrlBox.Text = _settings.SubscriptionUrl;

        _rules.Clear();
        foreach (RoutingRule rule in _settings.Rules)
        {
            PopulateRuleIcon(rule);
            _rules.Add(rule);
        }
        RefreshRulesView();

        _allNodes = _settings.Nodes;
        EnsureProvidersInitialized();
        RefreshProvidersCombo();
        RefreshNodesView();
        UpdateSubscriptionCard();

        ConnModeTunRadio.IsChecked = _settings.ConnectionMode == ConnectionMode.Tun;
        ConnModeSysProxyRadio.IsChecked = _settings.ConnectionMode == ConnectionMode.SystemProxy;

        TunStackGvisorRadio.IsChecked = _settings.TunStack == TunStack.Gvisor;
        TunStackSystemRadio.IsChecked = _settings.TunStack == TunStack.System;
        TunStackMixedRadio.IsChecked = _settings.TunStack == TunStack.Mixed;

        ModeWhitelistRadio.IsChecked = _settings.Mode == RoutingMode.Whitelist;
        ModeBlacklistRadio.IsChecked = _settings.Mode == RoutingMode.Blacklist;
        ModeGlobalRadio.IsChecked = _settings.Mode == RoutingMode.Global;

        RulesModeGlobalCard.IsChecked = _settings.Mode == RoutingMode.Global;
        RulesModeAppsCard.IsChecked = _settings.Mode != RoutingMode.Global;
        UpdateRulesModeHint();

        RuFlagImage.Source = FlagIconService.GetFlagIcon("RU");
        RuSitesToggle.IsChecked = _settings.RussianSitesThroughVpn;
        UpdateRuSitesUi();

        AutoSelectCheck.IsChecked = _settings.AutoSelectBest;

        DnsCloudflareRadio.IsChecked = _settings.DnsProvider == DnsProvider.Cloudflare;
        DnsGoogleRadio.IsChecked = _settings.DnsProvider == DnsProvider.Google;
        DnsAdGuardRadio.IsChecked = _settings.DnsProvider == DnsProvider.AdGuard;
        AdBlockCheck.IsChecked = _settings.EnableAdBlock;
        RulesAdBlockToggle.IsChecked = _settings.EnableAdBlock;

        CompatRadminCheck.IsChecked = _settings.CompatRadminVpn;
        CompatZapretCheck.IsChecked = _settings.CompatZapret;
        AutoPauseZapretCheck.IsChecked = _settings.AutoPauseZapretService;

        SendHwidCheck.IsChecked = _settings.SendHwid;
        HwidTextBox.Text = HwidService.GetOrCreateHwid(_settings);
        GlobalHotkeyCheck.IsChecked = _settings.EnableGlobalHotkey;
        AutoConnectCheck.IsChecked = _settings.AutoConnectOnStart;
        AutoUpdateSubCheck.IsChecked = _settings.AutoUpdateSubscriptionOnStart;
        AutoCheckAppUpdatesCheck.IsChecked = _settings.AutoCheckAppUpdates;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        AutoReconnectCheck.IsChecked = _settings.AutoReconnect;
        WatchdogFailoverCheck.IsChecked = _settings.EnableWatchdogFailover;
        KillSwitchCheck.IsChecked = _settings.KillSwitch;
        CaptivePortalCheck.IsChecked = _settings.EnableCaptivePortalCheck;
        BypassTorrentsCheck.IsChecked = _settings.BypassTorrentsToDirect;
        AllowLanCheck.IsChecked = _settings.AllowLan;
        DnsShieldCheck.IsChecked = _settings.EnableDnsShield;
        EnableWarpChainCheck.IsChecked = _settings.EnableWarpChain;
        WarpServerBox.Text = _settings.WarpServer;
        WarpPortBox.Text = _settings.WarpPort.ToString();
        WarpLocalAddrBox.Text = _settings.WarpLocalAddress;
        WarpPrivateKeyBox.Text = _settings.WarpPrivateKey;
        WarpPeerKeyBox.Text = _settings.WarpPeerPublicKey;
        WarpReservedBox.Text = _settings.WarpReserved;
        EnableSsidProfilesCheck.IsChecked = _settings.EnableSsidProfiles;
        RefreshSsidUi();
        _ = RefreshCoreVersionAsync();
        RefreshHeroRiskBadge();
        PingModeTcpRadio.IsChecked = _settings.PingMode == PingMode.Tcp;
        PingModeUrlTestRadio.IsChecked = _settings.PingMode == PingMode.UrlTest;
        ZapretHotkeyCheck.IsChecked = _settings.EnableZapretHotkey;
        TrayNotificationsCheck.IsChecked = _settings.EnableTrayNotifications;
        EnsureRuleProfilesInitialized();
        RefreshRuleProfilesCombo();
        LocalProxyPortBox.Text = _settings.SystemProxyPort.ToString();
        LocalProxyCopyBtn.Content = $"127.0.0.1:{_settings.SystemProxyPort}";
        ShowZapretDashCheck.IsChecked = _settings.ShowZapretOnDashboard;
        ZapretDashboardCard.Visibility = _settings.ShowZapretOnDashboard ? Visibility.Visible : Visibility.Collapsed;

        ApplyAccentTheme(_settings.AccentTheme);
        LocalizationService.ApplyLanguage(_settings.Language);
        foreach (ComboBoxItem item in LanguageCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString() ?? string.Empty, _settings.Language ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = item;
                break;
            }
        }
        ThemeCrimsonRadio.IsChecked = string.Equals(_settings.AccentTheme, "Crimson", StringComparison.OrdinalIgnoreCase);
        ThemeIndigoRadio.IsChecked = string.Equals(_settings.AccentTheme, "Indigo", StringComparison.OrdinalIgnoreCase);
        ThemeEmeraldRadio.IsChecked = string.Equals(_settings.AccentTheme, "Emerald", StringComparison.OrdinalIgnoreCase);
        ThemeCyanRadio.IsChecked = string.Equals(_settings.AccentTheme, "Cyan", StringComparison.OrdinalIgnoreCase);

        foreach (ComboBoxItem item in StartPageCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), _settings.StartPage, StringComparison.OrdinalIgnoreCase))
            {
                StartPageCombo.SelectedItem = item;
                break;
            }
        }

        if (string.Equals(_settings.StartPage, "Servers", StringComparison.OrdinalIgnoreCase))
        {
            NavServers.IsChecked = true;
        }
        else if (string.Equals(_settings.StartPage, "Rules", StringComparison.OrdinalIgnoreCase))
        {
            NavRules.IsChecked = true;
        }

        ZapretDashToggle.IsChecked = _settings.ZapretEnabled;
        ZapretAutoUpdateCheck.IsChecked = _settings.ZapretAutoUpdate;
        RefreshZapretUi();
        _settingsService.Save(_settings);

        RefreshCompatibilityStatus();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        _isInitializing = false;
    }

    private async Task HandleStartupTasksAsync()
    {
        if (_startupTasksStarted)
        {
            return;
        }
        _startupTasksStarted = true;

        bool autostartEnabled = await Task.Run(() => AutostartService.IsEnabled());
        bool prevInit = _isInitializing;
        _isInitializing = true;
        AutostartCheck.IsChecked = autostartEnabled;
        _isInitializing = prevInit;

        if (_settings.AutoConnectOnStart || _settings.AutoUpdateSubscriptionOnStart || _settings.ZapretAutoUpdate)
        {
            await NetworkEnvironmentService.WaitForNetworkReadyAsync(15000);
        }

        if (_settings.AutoUpdateSubscriptionOnStart && !string.IsNullOrWhiteSpace(_settings.SubscriptionUrl))
        {
            await FetchSubscriptionInternalAsync(silent: true);
        }

        if (_settings.ZapretAutoUpdate && (_settings.ZapretEnabled || _zapretService.IsInstalled))
        {
            _ = UpdateZapretInBackgroundAsync();
        }
        else if (_settings.ZapretEnabled)
        {
            await EnableZapretAsync(autoPickIfEmpty: true, verifyWorking: true);
        }

        if (_settings.AutoConnectOnStart && !_coreRunner.IsRunning && GetSelectedNode() != null)
        {
            await ToggleConnectionAsync();
        }

        if (_settings.AutoCheckAppUpdates)
        {
            _ = CheckAppUpdateInBackgroundAsync();
        }
    }

    private void RefreshCompatibilityStatus()
    {
        bool radmin = CompatibilityService.IsRadminRunning();
        bool zapret = CompatibilityService.IsZapretRunning();

        CompatStatusText.Text =
            $"Radmin VPN: {(radmin ? LocalizationService.Pick("запущен", "running") : LocalizationService.Pick("не обнаружен", "not detected"))}   |   Zapret (winws / winws2): {(zapret ? LocalizationService.Pick("запущен", "running") : LocalizationService.Pick("не обнаружен", "not detected"))}";

        var messages = new List<string>();
        if (radmin)
        {
            messages.Add(_settings.CompatRadminVpn
                ? LocalizationService.Pick("Radmin VPN обнаружен: сеть 26.0.0.0/8 и процессы Radmin исключены из TUN.", "Radmin VPN detected: 26.0.0.0/8 subnet and Radmin processes are bypassed from TUN.")
                : LocalizationService.Pick("Radmin VPN обнаружен, но совместимость выключена в Настройках.", "Radmin VPN detected, but compatibility is disabled in Settings."));
        }

        if (zapret)
        {
            if (_settings.ConnectionMode == ConnectionMode.Tun)
            {
                messages.Add(_settings.CompatZapret
                    ? LocalizationService.Pick("Zapret (winws / winws2) запущен: для полной изоляции от WinDivert используйте режим «Системный прокси» или отключите пересекающиеся домены.", "Zapret (winws / winws2) is running: for full isolation from WinDivert, use System Proxy mode or disable overlapping domains.")
                    : LocalizationService.Pick("Zapret (winws / winws2) запущен: включите совместимость в Настройках или переключитесь на «Системный прокси».", "Zapret (winws / winws2) is running: enable compatibility in Settings or switch to System Proxy."));
            }
            else
            {
                messages.Add(LocalizationService.Pick("Zapret (winws / winws2) запущен: режим «Системный прокси» работает без конфликта драйверов.", "Zapret (winws / winws2) is running: System Proxy mode works without driver conflicts."));
            }
        }

        if (messages.Count > 0)
        {
            CompatBannerText.Text = string.Join(Environment.NewLine, messages);
            CompatBanner.Visibility = Visibility.Visible;
        }
        else
        {
            CompatBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        UIElement? activeView = null;
        if (NavDashboard.IsChecked == true) activeView = ViewDashboard;
        else if (NavServers.IsChecked == true) activeView = ViewServers;
        else if (NavRules.IsChecked == true) activeView = ViewRules;
        else if (NavConnections.IsChecked == true) activeView = ViewConnections;
        else if (NavSettings.IsChecked == true) activeView = ViewSettings;
        else if (NavLogs.IsChecked == true) activeView = ViewLogs;

        ViewDashboard.Visibility = activeView == ViewDashboard ? Visibility.Visible : Visibility.Collapsed;
        ViewServers.Visibility = activeView == ViewServers ? Visibility.Visible : Visibility.Collapsed;
        ViewRules.Visibility = activeView == ViewRules ? Visibility.Visible : Visibility.Collapsed;
        ViewConnections.Visibility = activeView == ViewConnections ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = activeView == ViewSettings ? Visibility.Visible : Visibility.Collapsed;
        ViewLogs.Visibility = activeView == ViewLogs ? Visibility.Visible : Visibility.Collapsed;

        if (activeView != null)
        {
            AnimateViewEntrance(activeView);
        }

        if (NavDashboard.IsChecked == true || NavSettings.IsChecked == true)
        {
            RefreshCompatibilityStatus();
        }

        if (NavConnections.IsChecked == true && _coreRunner.IsRunning && !_isConnPaused)
        {
            _ = RefreshConnectionsAsync();
        }

        if (NavLogs.IsChecked == true)
        {
            FlushPendingLogs();
        }
    }

    private static void AnimateViewEntrance(UIElement view)
    {
        if (view.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            view.RenderTransform = tt;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };

        view.BeginAnimation(OpacityProperty, fade);
        tt.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void SetHeroPulse(bool active)
    {
        if (active)
        {
            HeroCoreDot.Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            HeroPulseRing.Opacity = 0.45;
        }
        else
        {
            HeroPulseRing.Opacity = 0;
            HeroCoreDot.Fill = new SolidColorBrush(Color.FromRgb(113, 120, 136));
        }
    }

    private void RefreshNodesView()
    {
        string query = ServerSearchBox?.Text.Trim() ?? string.Empty;
        string activeProvId = _settings.ActiveProviderId;
        IEnumerable<VlessNode> ordered = _allNodes
            .Where(n => n.IsManual ||
                        string.IsNullOrWhiteSpace(n.ProviderId) ||
                        string.IsNullOrWhiteSpace(activeProvId) ||
                        string.Equals(n.ProviderId, activeProvId, StringComparison.Ordinal))
            .OrderByDescending(n => n.IsFavorite)
            .ThenByDescending(n => n.IsManual);

        List<VlessNode> filtered = string.IsNullOrEmpty(query)
            ? ordered.ToList()
            : ordered.Where(n =>
                n.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.Server.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        bool prevInit = _isInitializing;
        _isInitializing = true;
        NodesList.ItemsSource = filtered;

        VlessNode? selected = filtered.FirstOrDefault(n =>
            string.Equals(n.Name, _settings.SelectedNodeName, StringComparison.Ordinal))
            ?? filtered.FirstOrDefault(n =>
                string.Equals(n.DisplayName, _settings.SelectedNodeName, StringComparison.Ordinal))
            ?? filtered.FirstOrDefault();

        if (selected != null)
        {
            NodesList.SelectedItem = selected;
            if (string.IsNullOrEmpty(_settings.SelectedNodeName))
            {
                _settings.SelectedNodeName = selected.Name;
            }
        }
        _isInitializing = prevInit;
    }

    private void RefreshRulesView()
    {
        string query = RuleSearchBox?.Text.Trim() ?? string.Empty;
        IEnumerable<RoutingRule> view = _rules;

        if (RuleFilterProxyRadio?.IsChecked == true)
        {
            view = view.Where(r => r.Action == RuleAction.Proxy);
        }
        else if (RuleFilterDirectRadio?.IsChecked == true)
        {
            view = view.Where(r => r.Action == RuleAction.Direct);
        }
        else if (RuleFilterBlockRadio?.IsChecked == true)
        {
            view = view.Where(r => r.Action == RuleAction.Block);
        }

        if (!string.IsNullOrEmpty(query))
        {
            view = view.Where(r =>
                r.Value.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.FriendlyTitle.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        RulesListBox.ItemsSource = view.ToList();
        RulesCountText.Text = $"{_rules.Count}";
        RulesSummaryText.Text = $"{LocalizationService.Pick("Правил:", "Rules:")} {_rules.Count(r => r.Enabled)}";
    }

    private void UpdateRulesModeHint()
    {
        if (RulesModeHintText == null)
        {
            return;
        }

        RulesModeHintText.Text = _settings.Mode switch
        {
            RoutingMode.Global => LocalizationService.Pick("Весь трафик идёт через VPN", "All traffic goes via VPN"),
            RoutingMode.Blacklist => LocalizationService.Pick("Blacklist · всё кроме исключений", "Blacklist · everything except exclusions"),
            _ => LocalizationService.Pick("Whitelist · только выбранные", "Whitelist · selected only")
        };
    }

    private void UpdateRuSitesUi()
    {
        bool thruVpn = _settings.RussianSitesThroughVpn;
        RuSitesBadgeText.Text = thruVpn ? "VPN" : LocalizationService.Pick("Прямо", "Direct");
        var color = thruVpn ? Color.FromRgb(52, 211, 153) : Color.FromRgb(56, 189, 248);
        var brush = new SolidColorBrush(color);
        RuSitesBadgeText.Foreground = brush;
        RuSitesBadge.BorderBrush = brush;
    }

    private void UpdateSubscriptionCard()
    {
        SubscriptionInfo info = _settings.SubscriptionInfo;
        if (!info.HasData && string.IsNullOrWhiteSpace(info.ProfileTitle))
        {
            SubTitleText.Text = _allNodes.Count > 0
                ? $"{LocalizationService.Pick("Загружено серверов:", "Loaded servers:")} {_allNodes.Count}"
                : LocalizationService.Pick("Подписка не загружена", "No subscription loaded");
            SubExpireText.Text = "—";
            SubProgressBar.Value = 0;
            SubUsageText.Text = _allNodes.Count > 0
                ? LocalizationService.Pick("Квота трафика не передана сервером в заголовке subscription-userinfo", "Traffic quota not provided in subscription-userinfo header")
                : LocalizationService.Pick("Обновите подписку во вкладке «Узлы»", "Update subscription in Nodes tab");
            return;
        }

        SubTitleText.Text = string.IsNullOrWhiteSpace(info.ProfileTitle)
            ? LocalizationService.Pick("Подписка активна", "Subscription active")
            : info.ProfileTitle;
        SubExpireText.Text = info.ExpireSummary;
        SubProgressBar.Value = info.UsagePercent;
        SubUsageText.Text = $"{LocalizationService.Pick("Использовано:", "Used:")} {info.UsageSummary}";
    }

    private VlessNode? GetSelectedNode() =>
        _allNodes.FirstOrDefault(n => string.Equals(n.Name, _settings.SelectedNodeName, StringComparison.Ordinal))
        ?? _allNodes.FirstOrDefault(n => string.Equals(n.DisplayName, _settings.SelectedNodeName, StringComparison.Ordinal))
        ?? _allNodes.FirstOrDefault(n => !SubscriptionService.IsPlaceholderNode(n))
        ?? _allNodes.FirstOrDefault();

    private void PersistSettings()
    {
        _settings.SubscriptionUrl = SubscriptionUrlBox.Text.Trim();
        _settings.Rules = _rules.ToList();
        _settings.Nodes = _allNodes;

        RuleProfile? activeProfile = _settings.RuleProfiles.FirstOrDefault(p =>
            string.Equals(p.Name, _settings.ActiveRuleProfile, StringComparison.OrdinalIgnoreCase));
        if (activeProfile != null)
        {
            activeProfile.Mode = _settings.Mode;
            activeProfile.RussianSitesThroughVpn = _settings.RussianSitesThroughVpn;
            activeProfile.Rules = _rules.Select(r => new RoutingRule
            {
                Enabled = r.Enabled,
                Type = r.Type,
                Value = r.Value,
                DisplayName = r.DisplayName,
                Action = r.Action
            }).ToList();
        }

        _settingsService.Save(_settings);
        _trayService.RefreshMenu(_settings, _coreRunner.IsRunning, _activeUrlTestNodeName ?? GetSelectedNode()?.DisplayName);
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e) => await ToggleConnectionAsync();

    private async Task ToggleConnectionAsync()
    {
        if (_isTransitioning)
        {
            return;
        }

        _isTransitioning = true;
        HeroConnectButton.IsEnabled = false;

        try
        {
            if (_coreRunner.IsRunning)
            {
                _isExplicitDisconnect = true;
                _autoReconnectAttempts = 0;
                KillSwitchService.Disable();
                SystemProxyService.Disable();
                _clashApi.Stop();
                await _coreRunner.StopAsync(_activeTunInterfaceName);
                string? resumed = await CompatibilityService.ResumeZapretServiceAsync();
                if (!string.IsNullOrWhiteSpace(resumed))
                {
                    AppendLog($"[Kagemusha] Служба zapret ({resumed}) запущена обратно.");
                    RefreshCompatibilityStatus();
                }
                UpdateConnectionUi(false);
                return;
            }

            _isExplicitDisconnect = false;
            _watchdogFailures = 0;

            if (_settings.EnableSsidProfiles)
            {
                await ApplyMatchingSsidProfileAsync();
            }

            if (_settings.EnableCaptivePortalCheck && await NetworkEnvironmentService.CheckCaptivePortalAsync())
            {
                AppendLog("[CaptivePortal] Обнаружен экран авторизации Wi-Fi (Captive Portal). Kill Switch временно отключён — пройдите вход в сеть в браузере.");
                if (_settings.KillSwitch)
                {
                    KillSwitchService.Disable();
                }
            }

            await StartTunnelAsync();
            _autoReconnectAttempts = 0;
            KillSwitchService.Disable();
            RefreshHeroRiskBadge();

            // Verify real traffic passes right after startup; if core bound to a stale interface, do 1 clean restart.
            if (_coreRunner.IsRunning)
            {
                int checkPort = _settings.ProxyCheckPort > 0 ? _settings.ProxyCheckPort : 10808;
                await Task.Delay(1500);
                bool ok = await NetworkEnvironmentService.VerifyProxyConnectivityAsync(checkPort, 4000);
                if (!ok && _coreRunner.IsRunning)
                {
                    await Task.Delay(1500);
                    ok = await NetworkEnvironmentService.VerifyProxyConnectivityAsync(checkPort, 4500);
                }
                if (!ok && _coreRunner.IsRunning && !_isExplicitDisconnect)
                {
                    AppendLog("[Kagemusha] Туннель поднялся, но трафик не проходит — выполняю контрольный перезапуск ядра...");
                    SystemProxyService.Disable();
                    _clashApi.Stop();
                    await _coreRunner.StopAsync(_activeTunInterfaceName);
                    await Task.Delay(500);
                    await StartTunnelAsync(restartZapret: false);
                }
            }
        }
        catch (Exception ex)
        {
            SystemProxyService.Disable();
            AppendLog($"[ERROR] {ex.Message}");
            MessageBox.Show(ex.Message, "Kagemusha — ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateConnectionUi(false);
        }
        finally
        {
            _isTransitioning = false;
            HeroConnectButton.IsEnabled = true;
        }
    }

    private async Task StartTunnelAsync(bool restartZapret = true)
    {
        CoreErrorBanner.Visibility = Visibility.Collapsed;
        PersistSettings();
        if (restartZapret && _zapretService.IsRunning)
        {
            await _zapretService.StartAsync(
                _settings.ZapretStrategy,
                _allNodes,
                _settings.ZapretGameFilter,
                msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                youtubeWsMode: _settings.ZapretYoutubeWsMode);
        }
        VlessNode? node = GetSelectedNode();
        if (node == null)
        {
            throw new InvalidOperationException("Список серверов пуст. Вставьте URL подписки или vless:// ссылку во вкладке «Серверы».");
        }

        if (!_settings.AutoSelectBest && SubscriptionService.IsPlaceholderNode(node))
        {
            throw new InvalidOperationException($"Выбран узел-заглушка ({node.Name}). Обновите подписку с включённым HWID.");
        }

        if (_settings.AutoPauseZapretService && CompatibilityService.IsZapretRunning())
        {
            string? pausedSvc = await CompatibilityService.PauseZapretServiceAsync();
            if (!string.IsNullOrWhiteSpace(pausedSvc))
            {
                AppendLog($"[Kagemusha] Служба zapret ({pausedSvc}) временно остановлена для чистого TLS/Reality.");
                RefreshCompatibilityStatus();
            }
        }

        bool needRuRuleSet = (_settings.Mode == RoutingMode.Whitelist && _settings.RussianSitesThroughVpn) ||
                             (_settings.Mode == RoutingMode.Blacklist && !_settings.RussianSitesThroughVpn);

        List<string> neededGeosites = (_settings.Mode == RoutingMode.Global
                ? Enumerable.Empty<string>()
                : _rules.Where(r => r.Enabled && r.Type == RuleType.Geosite && !string.IsNullOrWhiteSpace(r.Value))
                    .Select(r => r.Value))
            .Concat(_settings.EnableAdBlock ? new[] { "category-ads-all" } : Array.Empty<string>())
            .Concat(needRuRuleSet ? new[] { "ru" } : Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Dictionary<string, string> localRuleSets = await RuleSetService.EnsureRuleSetsDownloadedAsync(
            _settingsService.DataDirectory,
            neededGeosites,
            msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));

        var tagMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nodeNameToTag = new Dictionary<string, string>(StringComparer.Ordinal);
        string apiSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string configJson = SingBoxConfigBuilder.BuildJson(
            _settings,
            node,
            _settingsService.CacheDbPath,
            apiSecret,
            _allNodes,
            tagMap,
            localRuleSets,
            _activeTunInterfaceName,
            nodeNameToTag);

        _tagToNodeName = tagMap;
        _nodeNameToTag = nodeNameToTag;
        _activeSelectorGroupTag = (_settings.EnableWarpChain && !string.IsNullOrWhiteSpace(_settings.WarpPrivateKey))
            ? "proxy-hop"
            : "proxy";
        _activeUrlTestNodeName = null;
        await File.WriteAllTextAsync(_settingsService.GeneratedConfigPath, configJson);

        string transport = _settings.ConnectionMode == ConnectionMode.Tun ? "TUN" : "SystemProxy";
        AppendLog($"[Kagemusha] Запуск {transport}: {(_settings.AutoSelectBest ? "Автовыбор (urltest)" : node.DisplayName)} ({_settings.Mode})...");

        string? tunName = _settings.ConnectionMode == ConnectionMode.Tun ? _activeTunInterfaceName : null;
        await _coreRunner.StartAsync(_settingsService.GeneratedConfigPath, tunName);

        if (_settings.ConnectionMode == ConnectionMode.Tun)
        {
            await Task.Delay(450);
            if (!_coreRunner.IsRunning)
            {
                _activeTunInterfaceName = $"KagemushaTun_{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 1000}";
                AppendLog($"[Kagemusha] Пересоздание TUN-интерфейса: {_activeTunInterfaceName}...");
                string retryJson = SingBoxConfigBuilder.BuildJson(
                    _settings,
                    node,
                    _settingsService.CacheDbPath,
                    apiSecret,
                    _allNodes,
                    tagMap,
                    localRuleSets,
                    _activeTunInterfaceName,
                    nodeNameToTag);
                await File.WriteAllTextAsync(_settingsService.GeneratedConfigPath, retryJson);
                await _coreRunner.StartAsync(_settingsService.GeneratedConfigPath, _activeTunInterfaceName);
                await Task.Delay(350);
            }

            if (!_coreRunner.IsRunning)
            {
                UpdateConnectionUi(false, null);
                return;
            }
        }

        if (_settings.ConnectionMode == ConnectionMode.SystemProxy)
        {
            SystemProxyService.Enable(_settings.SystemProxyPort);
            AppendLog($"[Kagemusha] Системный прокси включён (127.0.0.1:{_settings.SystemProxyPort}).");
        }
        else
        {
            SystemProxyService.Disable();
        }

        _sessionDlBytes = 0;
        _sessionUlBytes = 0;
        _connectedSinceUtc = DateTime.UtcNow;
        _clashApi.Start(_settings.ClashApiPort, apiSecret);

        UpdateConnectionUi(true, node.DisplayName);
        string? desiredTag = _settings.AutoSelectBest && _nodeNameToTag.Count >= 2
            ? "auto-urltest"
            : (_nodeNameToTag.TryGetValue(node.Name, out string? mappedTag) ? mappedTag : null);
        if (!string.IsNullOrWhiteSpace(desiredTag))
        {
            _ = SyncSelectorAfterStartAsync(_activeSelectorGroupTag, desiredTag);
        }

        _ = RefreshExitIpAsync();
        if (_settings.AutoSelectBest)
        {
            _ = RefreshUrlTestActiveNodeAsync();
        }
    }

    private async Task SyncSelectorAfterStartAsync(string selectorTag, string targetTag)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(attempt == 0 ? 250 : 400);
            if (!_coreRunner.IsRunning)
            {
                return;
            }

            if (await _clashApi.SelectOutboundAsync(selectorTag, targetTag))
            {
                return;
            }
        }
    }

    private async Task SwitchActiveNodeOrRestartAsync()
    {
        _watchdogFailures = 0;
        if (!_coreRunner.IsRunning || _isTransitioning)
        {
            return;
        }

        string? targetTag = null;
        if (_settings.AutoSelectBest && _nodeNameToTag.Count >= 2)
        {
            targetTag = "auto-urltest";
        }
        else
        {
            VlessNode? selected = GetSelectedNode();
            if (selected != null)
            {
                _nodeNameToTag.TryGetValue(selected.Name, out targetTag);
            }
        }

        if (!string.IsNullOrWhiteSpace(targetTag) &&
            await _clashApi.SelectOutboundAsync(_activeSelectorGroupTag, targetTag))
        {
            _activeUrlTestNodeName = null;
            VlessNode? current = GetSelectedNode();
            UpdateConnectionUi(true, _settings.AutoSelectBest ? null : current?.DisplayName);
            AppendLog($"[Kagemusha] Горячее переключение узла -> {(_settings.AutoSelectBest ? "Автовыбор (urltest)" : current?.DisplayName)}");
            _ = RefreshExitIpAsync();
            if (_settings.AutoSelectBest)
            {
                _ = RefreshUrlTestActiveNodeAsync();
            }
            return;
        }

        await RestartTunnelIfRunningAsync();
    }

    private async Task RestartTunnelDebouncedAsync(int delayMs = 400)
    {
        if (!_coreRunner.IsRunning)
        {
            return;
        }

        _restartDebounceCts?.Cancel();
        _restartDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _restartDebounceCts = cts;

        try
        {
            await Task.Delay(delayMs, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!cts.IsCancellationRequested)
        {
            await RestartTunnelIfRunningAsync();
        }
    }

    private async Task RestartTunnelIfRunningAsync()
    {
        if (!_coreRunner.IsRunning || _isTransitioning)
        {
            return;
        }

        _isTransitioning = true;
        HeroConnectButton.IsEnabled = false;
        try
        {
            SystemProxyService.Disable();
            _clashApi.Stop();
            await _coreRunner.StopAsync(_activeTunInterfaceName);
            await StartTunnelAsync(restartZapret: false);
        }
        catch (Exception ex)
        {
            SystemProxyService.Disable();
            AppendLog($"[ERROR] {ex.Message}");
            MessageBox.Show(ex.Message, "Kagemusha — ошибка перезапуска", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateConnectionUi(false);
        }
        finally
        {
            _isTransitioning = false;
            HeroConnectButton.IsEnabled = true;
        }
    }

    private async void RefreshSubButton_Click(object sender, RoutedEventArgs e) =>
        await FetchSubscriptionInternalAsync(silent: false);

    private async Task FetchSubscriptionInternalAsync(bool silent)
    {
        string url = SubscriptionUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            if (!silent)
            {
                MessageBox.Show("Введите URL подписки.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        SubscriptionProvider activeProv = GetActiveProvider();
        _settings.SubscriptionUrl = url;
        activeProv.Url = url;
        RefreshSubButton.IsEnabled = false;
        RefreshSubButton.Content = LocalizationService.Pick("Загрузка...", "Loading...");
        SubWarningBanner.Visibility = Visibility.Collapsed;

        try
        {
            SubscriptionFetchResult result = await _subscriptionService.FetchAsync(_settings);

            var favoriteKeys = new HashSet<string>(
                _allNodes.Where(n => n.IsFavorite).Select(BuildNodeKey),
                StringComparer.OrdinalIgnoreCase);

            foreach (VlessNode incoming in result.Nodes)
            {
                incoming.ProviderId = activeProv.Id;
                if (favoriteKeys.Contains(BuildNodeKey(incoming)))
                {
                    incoming.IsFavorite = true;
                }
            }

            List<VlessNode> preserved = _allNodes
                .Where(n => n.IsManual ||
                            (!string.IsNullOrWhiteSpace(n.ProviderId) &&
                             !string.Equals(n.ProviderId, activeProv.Id, StringComparison.Ordinal)))
                .ToList();

            _allNodes = new List<VlessNode>(result.Nodes);
            foreach (VlessNode keep in preserved)
            {
                if (!_allNodes.Any(n => string.Equals(BuildNodeKey(n), BuildNodeKey(keep), StringComparison.OrdinalIgnoreCase)))
                {
                    _allNodes.Add(keep);
                }
            }

            if (!string.IsNullOrWhiteSpace(result.Info.ProfileTitle))
            {
                activeProv.Name = result.Info.ProfileTitle;
            }
            else if (Uri.TryCreate(url, UriKind.Absolute, out Uri? u) &&
                     (activeProv.Name.StartsWith("Провайдер", StringComparison.OrdinalIgnoreCase) ||
                      activeProv.Name.StartsWith("Provider", StringComparison.OrdinalIgnoreCase) ||
                      activeProv.Name == "Основной" ||
                      string.IsNullOrWhiteSpace(activeProv.Name)))
            {
                activeProv.Name = u.Host;
            }

            activeProv.Info = result.Info;
            _settings.Nodes = _allNodes;
            _settings.SubscriptionInfo = result.Info;

            if (_allNodes.Count > 0 && !_allNodes.Any(n => string.Equals(n.Name, _settings.SelectedNodeName, StringComparison.Ordinal)))
            {
                _settings.SelectedNodeName = _allNodes[0].Name;
            }

            RefreshProvidersCombo();
            RefreshNodesView();
            UpdateSubscriptionCard();
            PersistSettings();
            UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);

            if (!string.IsNullOrWhiteSpace(result.WarningMessage))
            {
                SubWarningText.Text = result.WarningMessage;
                SubWarningBanner.Visibility = Visibility.Visible;
                AppendLog($"[WARN] {result.WarningMessage}");
            }
            else
            {
                AppendLog($"[Kagemusha] Подписка обновлена: загружено {result.Nodes.Count} VLESS-серверов.");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {ex.Message}");
            if (!silent)
            {
                MessageBox.Show(ex.Message, "Kagemusha — ошибка подписки", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            RefreshSubButton.Content = LocalizationService.Pick("Обновить подписку", "Update Subscription");
            RefreshSubButton.IsEnabled = true;
        }
    }

    private void ViewServers_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (Keyboard.FocusedElement is TextBox)
            {
                return;
            }

            PasteVlessFromClipboard();
            e.Handled = true;
        }
    }

    private void PasteVlessButton_Click(object sender, RoutedEventArgs e) => PasteVlessFromClipboard();

    private void PasteVlessFromClipboard()
    {
        if (!Clipboard.ContainsText())
        {
            MessageBox.Show("В буфере обмена нет текста со ссылкой vless://.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string text = Clipboard.GetText();
        List<VlessNode> parsed = SubscriptionService.ParseSubscriptionContent(text);
        if (parsed.Count == 0)
        {
            MessageBox.Show("В буфере обмена не найдено корректных ссылок vless://.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int added = 0;
        foreach (VlessNode node in parsed)
        {
            node.IsManual = true;
            if (!_allNodes.Any(n => string.Equals(BuildNodeKey(n), BuildNodeKey(node), StringComparison.OrdinalIgnoreCase)))
            {
                _allNodes.Insert(0, node);
                added++;
            }
        }

        if (parsed.Count > 0)
        {
            _settings.SelectedNodeName = parsed[0].Name;
        }

        RefreshNodesView();
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        AppendLog($"[Kagemusha] Вставлено из буфера: {added} новых серверов (всего найдено {parsed.Count}).");
    }

    private async void ImportFromClients_Click(object sender, RoutedEventArgs e)
    {
        ClientImportResult result = await Task.Run(ClientImportService.ScanInstalledClients);
        if (result.DetectedClients.Count == 0 && result.Nodes.Count == 0 && result.SubscriptionUrls.Count == 0)
        {
            MessageBox.Show(
                "Установленные клиенты (v2rayN, Nekoray, Hiddify, Clash Verge, AmneziaVPN) с доступными профилями не найдены.",
                "Импорт из ПК",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        int added = MergeImportedNodes(result.Nodes);
        if (string.IsNullOrWhiteSpace(_settings.SubscriptionUrl) && result.SubscriptionUrls.Count > 0)
        {
            _settings.SubscriptionUrl = result.SubscriptionUrls[0];
            SubscriptionUrlBox.Text = _settings.SubscriptionUrl;
        }

        PersistSettings();
        RefreshNodesView();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);

        string clientsStr = result.DetectedClients.Count > 0 ? string.Join(", ", result.DetectedClients) : "локальные файлы";
        string msg = $"Найдены клиенты: {clientsStr}\nДобавлено новых серверов: {added} (всего найдено: {result.Nodes.Count})\nНайдено URL подписок: {result.SubscriptionUrls.Count}";
        AppendLog($"[Import] {msg.Replace("\n", " | ")}");
        MessageBox.Show(msg, "Импорт из VPN-клиентов", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ImportFromFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Импорт профилей VPN",
            Filter = "Конфиги и ссылки (*.json;*.yaml;*.yml;*.conf;*.txt)|*.json;*.yaml;*.yml;*.conf;*.txt|Все файлы (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        (List<VlessNode> nodes, List<string> subs) = ClientImportService.ImportFromFile(dlg.FileName);
        int added = MergeImportedNodes(nodes);
        if (string.IsNullOrWhiteSpace(_settings.SubscriptionUrl) && subs.Count > 0)
        {
            _settings.SubscriptionUrl = subs[0];
            SubscriptionUrlBox.Text = _settings.SubscriptionUrl;
        }

        PersistSettings();
        RefreshNodesView();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        AppendLog($"[Import] Файл {Path.GetFileName(dlg.FileName)}: добавлено {added} новых серверов (всего найдено {nodes.Count}).");
        MessageBox.Show($"Добавлено новых серверов: {added} (всего распознано: {nodes.Count}).", "Импорт из файла", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private int MergeImportedNodes(IEnumerable<VlessNode> imported)
    {
        int added = 0;
        bool warnedAwg = false;
        foreach (VlessNode node in imported)
        {
            if (node.HasAmneziaWgParams && !warnedAwg)
            {
                warnedAwg = true;
                AppendLog("[Import WARNING] Обнаружены параметры обфускации AmneziaWG (Jc/S1/H1-H4). Официальное ядро sing-box запустит узел как стандартный WireGuard без AWG-обфускации.");
            }

            node.IsManual = true;
            if (!_allNodes.Any(n => string.Equals(BuildNodeKey(n), BuildNodeKey(node), StringComparison.OrdinalIgnoreCase)))
            {
                _allNodes.Insert(0, node);
                added++;
            }
        }
        return added;
    }

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not VlessNode node)
        {
            return;
        }

        node.IsFavorite = !node.IsFavorite;
        RefreshNodesView();
        PersistSettings();
    }

    private async void AutoSelectCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.AutoSelectBest = AutoSelectCheck.IsChecked == true;
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await SwitchActiveNodeOrRestartAsync();
    }

    private void SubscriptionUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing)
        {
            SubscriptionProvider active = GetActiveProvider();
            active.Url = SubscriptionUrlBox.Text.Trim();
            _settings.SubscriptionUrl = active.Url;
            PersistSettings();
        }
    }

    private void EnsureProvidersInitialized()
    {
        if (_settings.Providers.Count == 0)
        {
            string name = !string.IsNullOrWhiteSpace(_settings.SubscriptionInfo?.ProfileTitle)
                ? _settings.SubscriptionInfo.ProfileTitle
                : (Uri.TryCreate(_settings.SubscriptionUrl, UriKind.Absolute, out Uri? u)
                    ? u.Host
                    : LocalizationService.Pick("Основной", "Default"));

            var def = new SubscriptionProvider
            {
                Id = "default",
                Name = name,
                Url = _settings.SubscriptionUrl,
                Info = _settings.SubscriptionInfo ?? new SubscriptionInfo()
            };
            _settings.Providers.Add(def);
            _settings.ActiveProviderId = def.Id;
        }

        SubscriptionProvider active = GetActiveProvider();
        foreach (VlessNode n in _allNodes)
        {
            if (!n.IsManual && string.IsNullOrWhiteSpace(n.ProviderId))
            {
                n.ProviderId = active.Id;
            }
        }
    }

    private SubscriptionProvider GetActiveProvider()
    {
        SubscriptionProvider? found = _settings.Providers.FirstOrDefault(p =>
            string.Equals(p.Id, _settings.ActiveProviderId, StringComparison.Ordinal));
        if (found != null)
        {
            return found;
        }

        if (_settings.Providers.Count == 0)
        {
            EnsureProvidersInitialized();
        }

        _settings.ActiveProviderId = _settings.Providers[0].Id;
        return _settings.Providers[0];
    }

    private void RefreshProvidersCombo()
    {
        bool prev = _isInitializing;
        _isInitializing = true;
        ProviderCombo.ItemsSource = null;
        ProviderCombo.ItemsSource = _settings.Providers;
        SubscriptionProvider active = GetActiveProvider();
        ProviderCombo.SelectedItem = active;
        SubscriptionUrlBox.Text = active.Url;
        DeleteProviderBtn.IsEnabled = _settings.Providers.Count > 1;
        _isInitializing = prev;
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ProviderCombo.SelectedItem is not SubscriptionProvider prov)
        {
            return;
        }

        _settings.ActiveProviderId = prov.Id;
        _settings.SubscriptionUrl = prov.Url;
        _settings.SubscriptionInfo = prov.Info ?? new SubscriptionInfo();
        SubscriptionUrlBox.Text = prov.Url;
        RefreshNodesView();
        UpdateSubscriptionCard();
        PersistSettings();
    }

    private void AddProvider_Click(object sender, RoutedEventArgs e)
    {
        int idx = _settings.Providers.Count + 1;
        var prov = new SubscriptionProvider
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = LocalizationService.Pick($"Провайдер {idx}", $"Provider {idx}"),
            Url = string.Empty
        };
        _settings.Providers.Add(prov);
        _settings.ActiveProviderId = prov.Id;
        _settings.SubscriptionUrl = string.Empty;
        _settings.SubscriptionInfo = new SubscriptionInfo();
        RefreshProvidersCombo();
        RefreshNodesView();
        UpdateSubscriptionCard();
        PersistSettings();
        SubscriptionUrlBox.Focus();
    }

    private void DeleteProvider_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Providers.Count <= 1)
        {
            return;
        }

        SubscriptionProvider active = GetActiveProvider();
        _settings.Providers.Remove(active);
        _allNodes.RemoveAll(n => !n.IsManual && string.Equals(n.ProviderId, active.Id, StringComparison.Ordinal));
        _settings.Nodes = _allNodes;

        SubscriptionProvider next = _settings.Providers[0];
        _settings.ActiveProviderId = next.Id;
        _settings.SubscriptionUrl = next.Url;
        _settings.SubscriptionInfo = next.Info ?? new SubscriptionInfo();
        RefreshProvidersCombo();
        RefreshNodesView();
        UpdateSubscriptionCard();
        PersistSettings();
    }

    private async void RefreshAllProviders_Click(object sender, RoutedEventArgs e)
    {
        RefreshAllProvidersBtn.IsEnabled = false;
        string savedActiveId = _settings.ActiveProviderId;
        try
        {
            foreach (SubscriptionProvider prov in _settings.Providers.ToList())
            {
                if (string.IsNullOrWhiteSpace(prov.Url))
                {
                    continue;
                }
                _settings.ActiveProviderId = prov.Id;
                _settings.SubscriptionUrl = prov.Url;
                SubscriptionUrlBox.Text = prov.Url;
                await FetchSubscriptionInternalAsync(silent: true);
            }
        }
        finally
        {
            _settings.ActiveProviderId = savedActiveId;
            SubscriptionProvider restored = GetActiveProvider();
            _settings.SubscriptionUrl = restored.Url;
            _settings.SubscriptionInfo = restored.Info ?? new SubscriptionInfo();
            RefreshProvidersCombo();
            RefreshNodesView();
            UpdateSubscriptionCard();
            PersistSettings();
            RefreshAllProvidersBtn.IsEnabled = true;
        }
    }

    private void ServerSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitializing)
        {
            RefreshNodesView();
        }
    }

    private async void PingAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_allNodes.Count == 0)
        {
            return;
        }

        PingAllButton.IsEnabled = false;
        PingAllButton.Content = "Пингую...";
        try
        {
            if (_settings.PingMode == PingMode.UrlTest)
            {
                string coreExe = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
                await PingService.UrlTestAllAsync(_allNodes, coreExe);
            }
            else
            {
                await PingService.PingAllAsync(_allNodes);
            }

            UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        }
        finally
        {
            PingAllButton.Content = "Пинг всех";
            PingAllButton.IsEnabled = true;
        }
    }

    private async void TestProxyPingButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_coreRunner.IsRunning)
        {
            return;
        }

        TestProxyPingButton.IsEnabled = false;
        TestProxyPingButton.Content = "Проверка...";
        try
        {
            int delay = await _clashApi.MeasureProxyDelayAsync("proxy");
            VlessNode? active = GetSelectedNode();
            if (active != null && !_settings.AutoSelectBest)
            {
                active.PingMs = delay;
            }

            AppendLog(delay >= 0
                ? $"[Kagemusha] Реальная задержка VLESS до Google 204: {delay} мс"
                : "[WARN] Реальный VLESS-пинг не прошёл (таймаут).");

            if (delay >= 0)
            {
                TestProxyPingButton.Content = $"VLESS: {delay} мс";
            }
            else
            {
                TestProxyPingButton.Content = "VLESS: таймаут";
            }

            UpdateConnectionUi(true, active?.DisplayName);
        }
        finally
        {
            TestProxyPingButton.IsEnabled = true;
        }
    }

    private async void BestServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_allNodes.Count == 0)
        {
            return;
        }

        BestServerButton.IsEnabled = false;
        BestServerButton.Content = "Поиск...";
        try
        {
            if (_settings.PingMode == PingMode.UrlTest)
            {
                string coreExe = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
                await PingService.UrlTestAllAsync(_allNodes, coreExe);
            }
            else
            {
                await PingService.PingAllAsync(_allNodes);
            }
            VlessNode? best = PingService.SelectBestNode(_allNodes);
            if (best == null)
            {
                MessageBox.Show("Ни один сервер не ответил на TCP-пинг.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _settings.AutoSelectBest = false;
            AutoSelectCheck.IsChecked = false;
            _settings.SelectedNodeName = best.Name;
            RefreshNodesView();
            PersistSettings();
            AppendLog($"[Kagemusha] Выбран лучший сервер: {best.DisplayName} ({best.PingLabel})");
            await SwitchActiveNodeOrRestartAsync();
        }
        finally
        {
            BestServerButton.Content = "Лучший сервер";
            BestServerButton.IsEnabled = true;
        }
    }

    private async void NodesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || NodesList.SelectedItem is not VlessNode node)
        {
            return;
        }

        _settings.SelectedNodeName = node.Name;
        if (_settings.AutoSelectBest)
        {
            _settings.AutoSelectBest = false;
            AutoSelectCheck.IsChecked = false;
        }

        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, node.DisplayName);
        await SwitchActiveNodeOrRestartAsync();
    }

    private async void ConnModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.ConnectionMode = ConnModeSysProxyRadio.IsChecked == true
            ? ConnectionMode.SystemProxy
            : ConnectionMode.Tun;

        PersistSettings();
        RefreshCompatibilityStatus();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await RestartTunnelIfRunningAsync();
    }

    private async void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.Mode = ModeWhitelistRadio.IsChecked == true
            ? RoutingMode.Whitelist
            : ModeBlacklistRadio.IsChecked == true
                ? RoutingMode.Blacklist
                : RoutingMode.Global;

        _isInitializing = true;
        RulesModeGlobalCard.IsChecked = _settings.Mode == RoutingMode.Global;
        RulesModeAppsCard.IsChecked = _settings.Mode != RoutingMode.Global;
        _isInitializing = false;
        UpdateRulesModeHint();

        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await RestartTunnelDebouncedAsync();
    }

    private async void RulesTopMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isInitializing)
        {
            return;
        }

        RoutingMode target = RulesModeGlobalCard.IsChecked == true
            ? RoutingMode.Global
            : (_settings.Mode == RoutingMode.Blacklist ? RoutingMode.Blacklist : RoutingMode.Whitelist);

        _settings.Mode = target;
        _isInitializing = true;
        ModeWhitelistRadio.IsChecked = target == RoutingMode.Whitelist;
        ModeBlacklistRadio.IsChecked = target == RoutingMode.Blacklist;
        ModeGlobalRadio.IsChecked = target == RoutingMode.Global;
        _isInitializing = false;
        UpdateRulesModeHint();

        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await RestartTunnelDebouncedAsync();
    }

    private async Task ApplyTrayConnectionModeAsync(ConnectionMode mode)
    {
        _settings.ConnectionMode = mode;
        _isInitializing = true;
        ConnModeTunRadio.IsChecked = mode == ConnectionMode.Tun;
        ConnModeSysProxyRadio.IsChecked = mode == ConnectionMode.SystemProxy;
        _isInitializing = false;
        PersistSettings();
        RefreshCompatibilityStatus();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await RestartTunnelIfRunningAsync();
    }

    private async Task ApplyTrayRoutingModeAsync(RoutingMode mode)
    {
        _settings.Mode = mode;
        _isInitializing = true;
        ModeWhitelistRadio.IsChecked = mode == RoutingMode.Whitelist;
        ModeBlacklistRadio.IsChecked = mode == RoutingMode.Blacklist;
        ModeGlobalRadio.IsChecked = mode == RoutingMode.Global;
        _isInitializing = false;
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await RestartTunnelIfRunningAsync();
    }

    private async Task ApplyTrayServerAsync(VlessNode node)
    {
        _settings.AutoSelectBest = false;
        _settings.SelectedNodeName = node.Name;
        _isInitializing = true;
        AutoSelectCheck.IsChecked = false;
        RefreshNodesView();
        _isInitializing = false;
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, node.DisplayName);
        await SwitchActiveNodeOrRestartAsync();
    }

    private async Task ApplyTrayAutoSelectAsync(bool enabled)
    {
        _settings.AutoSelectBest = enabled;
        _isInitializing = true;
        AutoSelectCheck.IsChecked = enabled;
        _isInitializing = false;
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await SwitchActiveNodeOrRestartAsync();
    }

    private void RuleSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitializing)
        {
            RefreshRulesView();
        }
    }

    private async void OpenAppsRouting_Click(object sender, RoutedEventArgs e)
    {
        var listCopy = _rules.ToList();
        var win = new AppsRoutingWindow(listCopy) { Owner = this };
        win.ShowDialog();

        if (win.HasChanges)
        {
            _rules.Clear();
            foreach (RoutingRule item in listCopy)
            {
                PopulateRuleIcon(item);
                _rules.Add(item);
            }

            RefreshRulesView();
            PersistSettings();
            await RestartTunnelIfRunningAsync();
        }
    }

    private async void OpenPresets_Click(object sender, RoutedEventArgs e)
    {
        var win = new PresetsWindow { Owner = this };
        if (win.ShowDialog() == true && win.RulesToAdd.Count > 0)
        {
            MergeAndRefreshRules(win.RulesToAdd, "Готовые правила");
            await RestartTunnelIfRunningAsync();
        }
    }

    private async void OpenNewRule_Click(object sender, RoutedEventArgs e)
    {
        var win = new RuleEditorWindow { Owner = this };
        if (win.ShowDialog() == true && win.ResultRule != null)
        {
            PopulateRuleIcon(win.ResultRule);
            _rules.Insert(0, win.ResultRule);
            RefreshRulesView();
            PersistSettings();
            await RestartTunnelIfRunningAsync();
        }
    }

    private async void EditRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not RoutingRule rule)
        {
            return;
        }

        var win = new RuleEditorWindow(rule) { Owner = this };
        if (win.ShowDialog() == true && win.ResultRule != null)
        {
            rule.Type = win.ResultRule.Type;
            rule.Value = win.ResultRule.Value;
            rule.DisplayName = win.ResultRule.DisplayName;
            rule.Action = win.ResultRule.Action;
            PopulateRuleIcon(rule);
            RefreshRulesView();
            PersistSettings();
            await RestartTunnelIfRunningAsync();
        }
    }

    private async void RuSitesToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.RussianSitesThroughVpn = RuSitesToggle.IsChecked == true;
        UpdateRuSitesUi();
        PersistSettings();
        await RestartTunnelIfRunningAsync();
    }

    private void RuleFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            RefreshRulesView();
        }
    }

    private async void RulesAdBlockToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        bool enabled = RulesAdBlockToggle.IsChecked == true;
        _settings.EnableAdBlock = enabled;
        _isInitializing = true;
        AdBlockCheck.IsChecked = enabled;
        _isInitializing = false;

        PersistSettings();
        await RestartTunnelIfRunningAsync();
    }

    private async void ImportRules_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "JSON / Text Rules (*.json;*.txt;*.yaml)|*.json;*.txt;*.yaml|All files (*.*)|*.*",
            Title = "Импорт правил маршрутизации"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        List<RoutingRule> imported = RuleImportService.ImportFromFile(dialog.FileName);
        MergeAndRefreshRules(imported, "Импортировано");
        await RestartTunnelIfRunningAsync();
    }

    private void ExportRules_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "JSON Rules (*.json)|*.json",
            FileName = "Kagemusha-rules.json",
            Title = "Экспорт правил маршрутизации"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        RuleImportService.ExportToFile(dialog.FileName, _rules);
        AppendLog($"[Kagemusha] Правила экспортированы в {dialog.FileName}");
    }

    private void MergeAndRefreshRules(List<RoutingRule> incoming, string sourceLabel)
    {
        var list = _rules.ToList();
        int added = RuleImportService.MergeRules(list, incoming);

        _rules.Clear();
        foreach (RoutingRule item in list)
        {
            PopulateRuleIcon(item);
            _rules.Add(item);
        }

        RefreshRulesView();
        PersistSettings();
        AppendLog($"[Kagemusha] {sourceLabel}: добавлено {added} новых правил (всего {_rules.Count}).");
    }

    private async void FlipRuleAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not RoutingRule rule)
        {
            return;
        }

        rule.Action = rule.Action switch
        {
            RuleAction.Proxy => RuleAction.Direct,
            RuleAction.Direct => RuleAction.Block,
            _ => RuleAction.Proxy
        };

        PersistSettings();
        await RestartTunnelIfRunningAsync();
    }

    private async void RuleEnabled_Click(object sender, RoutedEventArgs e)
    {
        RefreshRulesView();
        PersistSettings();
        await RestartTunnelIfRunningAsync();
    }

    private async void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is RoutingRule rule)
        {
            _rules.Remove(rule);
            RefreshRulesView();
            PersistSettings();
            await RestartTunnelIfRunningAsync();
        }
    }

    private void ConnSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_coreRunner.IsRunning && !_isConnPaused)
        {
            _ = RefreshConnectionsAsync();
        }
    }

    private void ConnFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _coreRunner.IsRunning && !_isConnPaused)
        {
            _ = RefreshConnectionsAsync();
        }
    }

    private void PauseConnButton_Click(object sender, RoutedEventArgs e)
    {
        _isConnPaused = !_isConnPaused;
        PauseConnButton.Content = _isConnPaused ? "Продолжить" : "Пауза";
    }

    private async void ConnRouteProxy_Click(object sender, RoutedEventArgs e) =>
        await QuickRouteFromConnectionAsync(sender, RuleAction.Proxy);

    private async void ConnRouteDirect_Click(object sender, RoutedEventArgs e) =>
        await QuickRouteFromConnectionAsync(sender, RuleAction.Direct);

    private async void ConnRouteBlock_Click(object sender, RoutedEventArgs e) =>
        await QuickRouteFromConnectionAsync(sender, RuleAction.Block);

    private async Task QuickRouteFromConnectionAsync(object sender, RuleAction action)
    {
        if (sender is not Button btn || btn.DataContext is not ActiveConnection conn)
        {
            return;
        }

        RuleType type;
        string value;
        if (!string.IsNullOrWhiteSpace(conn.ProcessName))
        {
            type = RuleType.ProcessName;
            value = conn.ProcessName;
        }
        else
        {
            string hostOnly = conn.Host.Split(':')[0];
            if (string.IsNullOrWhiteSpace(hostOnly))
            {
                return;
            }
            type = RuleType.DomainSuffix;
            value = hostOnly;
        }

        RoutingRule? existing = _rules.FirstOrDefault(r =>
            r.Type == type && string.Equals(r.Value, value, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Enabled = true;
            existing.Action = action;
        }
        else
        {
            var newRule = new RoutingRule
            {
                Enabled = true,
                Type = type,
                Value = value,
                Action = action
            };
            PopulateRuleIcon(newRule);
            _rules.Insert(0, newRule);
        }

        RefreshRulesView();
        PersistSettings();
        AppendLog($"[Kagemusha] Правило из мониторинга: {value} -> {action}");
        await RestartTunnelIfRunningAsync();
    }

    private async void ConnCloseSocket_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ActiveConnection conn)
        {
            await _clashApi.CloseConnectionAsync(conn.Id);
            await RefreshConnectionsAsync();
        }
    }

    private async void RefreshIpButton_Click(object sender, RoutedEventArgs e) => await RefreshExitIpAsync();

    private async Task RefreshExitIpAsync()
    {
        if (!_coreRunner.IsRunning)
        {
            ExitIpText.Text = "—";
            ExitLocationText.Text = "Не подключено";
            return;
        }

        ExitIpText.Text = "...";
        ExitLocationText.Text = "Проверка через туннель";
        RefreshIpButton.IsEnabled = false;

        try
        {
            await Task.Delay(600);
            if (!_coreRunner.IsRunning)
            {
                return;
            }

            (string ip, string location) = await _clashApi.FetchExitIpAsync(_settings.ProxyCheckPort);
            ExitIpText.Text = ip;
            ExitLocationText.Text = location;
        }
        finally
        {
            RefreshIpButton.IsEnabled = true;
        }
    }

    private async void TunStackRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.TunStack = TunStackSystemRadio.IsChecked == true
            ? TunStack.System
            : TunStackMixedRadio.IsChecked == true
                ? TunStack.Mixed
                : TunStack.Gvisor;

        PersistSettings();
        await RestartTunnelDebouncedAsync();
    }

    private async void DnsRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.DnsProvider = DnsGoogleRadio.IsChecked == true
            ? DnsProvider.Google
            : DnsAdGuardRadio.IsChecked == true
                ? DnsProvider.AdGuard
                : DnsProvider.Cloudflare;

        PersistSettings();
        await RestartTunnelDebouncedAsync();
    }

    private async void CompatSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.CompatRadminVpn = CompatRadminCheck.IsChecked == true;
        _settings.CompatZapret = CompatZapretCheck.IsChecked == true;
        _settings.AutoPauseZapretService = AutoPauseZapretCheck.IsChecked == true;
        _settings.EnableAdBlock = AdBlockCheck.IsChecked == true;

        _isInitializing = true;
        RulesAdBlockToggle.IsChecked = _settings.EnableAdBlock;
        _isInitializing = false;

        PersistSettings();
        RefreshCompatibilityStatus();
        await RestartTunnelDebouncedAsync();
    }

    private void RefreshCompatStatus_Click(object sender, RoutedEventArgs e) => RefreshCompatibilityStatus();

    private async void FlushDnsButton_Click(object sender, RoutedEventArgs e)
    {
        FlushDnsButton.IsEnabled = false;
        try
        {
            (bool ok, string msg) = await CompatibilityService.FlushDnsAsync();
            AppendLog($"[DNS Flush] {(ok ? "OK" : "ERR")}: {msg}");
            MessageBox.Show(msg, "Kagemusha — кэш DNS", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            FlushDnsButton.IsEnabled = true;
        }
    }

    private void GlobalHotkeyCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        bool vpnEnabled = GlobalHotkeyCheck.IsChecked == true;
        bool zapretEnabled = ZapretHotkeyCheck.IsChecked == true;
        bool ok = _hotkeyService.SetEnabled(vpnEnabled, zapretEnabled);
        if (!ok && (vpnEnabled || zapretEnabled))
        {
            MessageBox.Show("Не удалось зарегистрировать одну из горячих клавиш (Ctrl+Alt+V / Ctrl+Alt+Z возможно занята другой программой).",
                "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        _settings.EnableGlobalHotkey = vpnEnabled;
        _settings.EnableZapretHotkey = zapretEnabled;
        PersistSettings();
    }

    private void SettingToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.SendHwid = SendHwidCheck.IsChecked == true;
        _settings.AutoConnectOnStart = AutoConnectCheck.IsChecked == true;
        _settings.AutoUpdateSubscriptionOnStart = AutoUpdateSubCheck.IsChecked == true;
        _settings.AutoCheckAppUpdates = AutoCheckAppUpdatesCheck.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.EnableTrayNotifications = TrayNotificationsCheck.IsChecked == true;
        PersistSettings();
    }

    private void AutostartCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        bool desired = AutostartCheck.IsChecked == true;
        (bool ok, string msg) = AutostartService.SetEnabled(desired);
        if (!ok)
        {
            AutostartCheck.IsChecked = !desired;
            MessageBox.Show($"Не удалось изменить автозапуск:\n{msg}", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        AppendLog($"[Kagemusha] {msg}");
    }

    private void CopyHwid_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(HwidTextBox.Text))
        {
            Clipboard.SetText(HwidTextBox.Text);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_settingsService.DataDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = _settingsService.DataDirectory,
            UseShellExecute = true
        });
    }

    private void CopyLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(LogBox.Text))
        {
            Clipboard.SetText(LogBox.Text);
        }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        while (_pendingLogLines.TryDequeue(out _))
        {
        }
        _logLines.Clear();
        LogBox.Clear();
    }

    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            VlessNode? node = GetSelectedNode();
            if (node != null)
            {
                PersistSettings();
                string json = SingBoxConfigBuilder.BuildJson(_settings, node, _settingsService.CacheDbPath, "preview", _allNodes);
                File.WriteAllText(_settingsService.GeneratedConfigPath, json);
            }

            if (File.Exists(_settingsService.GeneratedConfigPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _settingsService.GeneratedConfigPath,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCoreLogReceived(string line) => AppendLog(line);

    private void OnCoreFatalError(string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (line.Contains("configure tun interface", StringComparison.OrdinalIgnoreCase))
            {
                CoreErrorText.Text =
                    $"Драйвер Wintun в Windows заблокирован (перезагрузите ПК или переключитесь на «Системный прокси»).\n{line}";
            }
            else
            {
                CoreErrorText.Text = line;
            }

            CoreErrorBanner.Visibility = Visibility.Visible;
        });
    }

    private void CloseCoreError_Click(object sender, RoutedEventArgs e) =>
        CoreErrorBanner.Visibility = Visibility.Collapsed;

    private void OnCoreStateChanged(bool running)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isExplicitExit)
            {
                return;
            }

            if (!running)
            {
                SystemProxyService.Disable();
                _clashApi.Stop();
                _connectedSinceUtc = null;
                _activeUrlTestNodeName = null;

                if (!_isExplicitDisconnect && !_isTransitioning)
                {
                    if (_settings.KillSwitch)
                    {
                        string coreExe = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
                        KillSwitchService.Enable(coreExe);
                        AppendLog("[KillSwitch] Туннель оборвался — исходящий трафик заблокирован до восстановления VPN.");
                        NotifyTray("Kagemusha — Kill Switch", "Туннель оборвался. Исходящий трафик заблокирован.", isWarning: true);
                    }

                    if (_settings.AutoReconnect && _autoReconnectAttempts < 3)
                    {
                        _autoReconnectAttempts++;
                        AppendLog($"[AutoReconnect] Попытка переподключения {_autoReconnectAttempts}/3 через 2.5 сек...");
                        NotifyTray("Kagemusha", $"Переподключение ({_autoReconnectAttempts}/3)...");
                        _ = TriggerAutoReconnectAsync();
                    }
                }
            }

            UpdateConnectionUi(running, GetSelectedNode()?.DisplayName);
        });
    }

    private async Task TriggerAutoReconnectAsync()
    {
        await Task.Delay(2500);
        if (_isExplicitExit || _isExplicitDisconnect || _isTransitioning || _coreRunner.IsRunning)
        {
            return;
        }

        await ToggleConnectionAsync();
    }

    private void OnTrafficTick(long upBytesPerSec, long downBytesPerSec)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _sessionUlBytes += upBytesPerSec;
            _sessionDlBytes += downBytesPerSec;

            _dlHistory.Enqueue(downBytesPerSec);
            if (_dlHistory.Count > SparklineHistorySize)
            {
                _dlHistory.Dequeue();
            }

            _ulHistory.Enqueue(upBytesPerSec);
            if (_ulHistory.Count > SparklineHistorySize)
            {
                _ulHistory.Dequeue();
            }

            if (!IsVisible || WindowState == WindowState.Minimized || ViewDashboard.Visibility != Visibility.Visible)
            {
                return;
            }

            string perSec = LocalizationService.Pick("/с", "/s");
            string sess = LocalizationService.Pick("Сессия:", "Session:");
            DlSpeedText.Text = $"{SubscriptionInfo.FormatBytes(downBytesPerSec)}{perSec}";
            UlSpeedText.Text = $"{SubscriptionInfo.FormatBytes(upBytesPerSec)}{perSec}";
            DlSessionText.Text = $"{sess} {SubscriptionInfo.FormatBytes(_sessionDlBytes)}";
            UlSessionText.Text = $"{sess} {SubscriptionInfo.FormatBytes(_sessionUlBytes)}";

            RenderSparkline();
        });
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        bool windowActive = IsVisible && WindowState != WindowState.Minimized;
        if (windowActive && ViewLogs.Visibility == Visibility.Visible)
        {
            FlushPendingLogs();
        }

        if (windowActive)
        {
            if (_coreRunner.IsRunning && _connectedSinceUtc.HasValue)
            {
                TimeSpan elapsed = DateTime.UtcNow - _connectedSinceUtc.Value;
                string formatted = elapsed.ToString(@"hh\:mm\:ss");
                SessionTimerText.Text = formatted;
                SidebarTimerText.Text = formatted;
            }
            else
            {
                SessionTimerText.Text = "00:00:00";
                SidebarTimerText.Text = "00:00:00";
            }
        }

        _uiPollTick++;
        if (windowActive &&
            _coreRunner.IsRunning &&
            NavConnections.IsChecked == true &&
            !_isConnPaused &&
            _uiPollTick % 2 == 0)
        {
            _ = RefreshConnectionsAsync();
        }

        if (_coreRunner.IsRunning && _settings.AutoSelectBest && _uiPollTick % 5 == 0)
        {
            _ = RefreshUrlTestActiveNodeAsync();
        }

        if (_coreRunner.IsRunning && _settings.EnableWatchdogFailover && !_isWatchdogChecking && _uiPollTick % 15 == 0)
        {
            _ = RunWatchdogCheckAsync();
        }
    }

    private async Task RefreshUrlTestActiveNodeAsync()
    {
        string? tag = await _clashApi.GetActiveUrlTestNodeTagAsync();
        if (string.IsNullOrWhiteSpace(tag))
        {
            return;
        }

        if (_tagToNodeName.TryGetValue(tag, out string? name) &&
            !string.Equals(_activeUrlTestNodeName, name, StringComparison.Ordinal))
        {
            _activeUrlTestNodeName = name;
            UpdateConnectionUi(true, name);
        }
    }

    private async Task RefreshConnectionsAsync()
    {
        if (_isFetchingConnections)
        {
            return;
        }

        _isFetchingConnections = true;
        try
        {
            List<ActiveConnection> all = await _clashApi.GetConnectionsAsync();
            await Task.Run(() =>
            {
                foreach (ActiveConnection c in all)
                {
                    if (!string.IsNullOrWhiteSpace(c.ProcessName) || !string.IsNullOrWhiteSpace(c.ProcessPath))
                    {
                        c.Icon = ProcessIconService.GetIconForProcess(c.ProcessName, c.ProcessPath);
                    }
                }
            });

            string query = ConnSearchBox.Text.Trim();
            IEnumerable<ActiveConnection> filtered = all;

            if (ConnFilterProxy.IsChecked == true)
            {
                filtered = filtered.Where(c => c.IsProxy);
            }
            else if (ConnFilterDirect.IsChecked == true)
            {
                filtered = filtered.Where(c => !c.IsProxy);
            }

            if (!string.IsNullOrEmpty(query))
            {
                filtered = filtered.Where(c =>
                    c.ProcessDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    c.TargetDisplay.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            List<ActiveConnection> list = filtered
                .OrderByDescending(c => c.DownloadBytes + c.UploadBytes)
                .Take(120)
                .ToList();

            ConnectionsListBox.ItemsSource = list;
            ConnCountText.Text = LocalizationService.Pick($"{list.Count} из {all.Count} активных", $"{list.Count} of {all.Count} active");
        }
        catch
        {
            // Ignore transient API polling failures while core restarts.
        }
        finally
        {
            _isFetchingConnections = false;
        }
    }

    private void TrafficCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderSparkline();

    private void RenderSparkline()
    {
        double w = TrafficCanvas.ActualWidth;
        double h = TrafficCanvas.ActualHeight;
        if (w <= 4 || h <= 4)
        {
            return;
        }

        long maxVal = Math.Max(1024, Math.Max(_dlHistory.Max(), _ulHistory.Max()));
        DownloadSparkline.Points = BuildPolylinePoints(_dlHistory, w, h, maxVal);
        UploadSparkline.Points = BuildPolylinePoints(_ulHistory, w, h, maxVal);
    }

    private static PointCollection BuildPolylinePoints(Queue<long> data, double w, double h, long maxVal)
    {
        var pts = new PointCollection();
        int count = data.Count;
        if (count < 2)
        {
            return pts;
        }

        double stepX = w / (count - 1);
        int i = 0;
        foreach (long val in data)
        {
            double x = i * stepX;
            double ratio = Math.Clamp((double)val / maxVal, 0, 1);
            double y = h - 4 - ratio * (h - 8);
            pts.Add(new Point(x, y));
            i++;
        }

        return pts;
    }

    private void PopulateRuleIcon(RoutingRule rule)
    {
        if (rule.Type == RuleType.ProcessName && !string.IsNullOrWhiteSpace(rule.Value))
        {
            rule.Icon = ProcessIconService.GetIconForProcess(rule.Value);
        }
    }

    private static string BuildNodeKey(VlessNode node) =>
        $"{node.Server}:{node.Port}:{node.Uuid}";

    private void AppendLog(string line)
    {
        _pendingLogLines.Enqueue($"[{DateTime.Now:HH:mm:ss}] {line}");
        while (_pendingLogLines.Count > MaxLogLines)
        {
            _pendingLogLines.TryDequeue(out _);
        }
    }

    private void FlushPendingLogs()
    {
        if (_pendingLogLines.IsEmpty)
        {
            return;
        }

        while (_pendingLogLines.TryDequeue(out string? entry))
        {
            _logLines.Enqueue(entry);
            while (_logLines.Count > MaxLogLines)
            {
                _logLines.Dequeue();
            }
        }

        LogBox.Text = string.Join(Environment.NewLine, _logLines);
        if (NavLogs.IsChecked == true)
        {
            LogBox.ScrollToEnd();
        }
    }

    private void UpdateConnectionUi(bool connected, string? nodeName = null)
    {
        string transportLabel = _settings.ConnectionMode == ConnectionMode.Tun
            ? "TUN"
            : LocalizationService.Pick("Прокси", "Proxy");
        SidebarModeText.Text = $"{transportLabel} • {_settings.Mode}";

        VlessNode? selected = null;
        if (_settings.AutoSelectBest && !string.IsNullOrWhiteSpace(_activeUrlTestNodeName))
        {
            selected = _allNodes.FirstOrDefault(n =>
                string.Equals(n.DisplayName, _activeUrlTestNodeName, StringComparison.Ordinal))
                ?? GetSelectedNode();
        }
        else
        {
            selected = GetSelectedNode();
        }

        string effectiveName = _settings.AutoSelectBest
            ? (_activeUrlTestNodeName ?? nodeName ?? selected?.DisplayName ?? "Автовыбор")
            : (nodeName ?? selected?.DisplayName ?? "Сервер");

        _trayService.RefreshMenu(_settings, connected, effectiveName);

        string nodeSummary = selected == null
            ? LocalizationService.Pick("Сервер не выбран — добавьте подписку во вкладке «Узлы»", "No server selected — add a subscription in Nodes")
            : _settings.AutoSelectBest
                ? $"{LocalizationService.Pick("Автовыбор (urltest)", "Auto-select (urltest)")} -> {effectiveName} ({selected.EndpointLabel})"
                : $"{selected.DisplayName} ({selected.EndpointLabel} • {selected.PingLabel})";

        if (selected != null)
        {
            HeroFlagImage.Source = selected.FlagIcon;
            HeroFlagBorder.Visibility = Visibility.Visible;
        }
        else
        {
            HeroFlagImage.Source = null;
            HeroFlagBorder.Visibility = Visibility.Collapsed;
        }

        if (connected)
        {
            HeroConnectButton.Content = LocalizationService.Pick("Отключить", "Disconnect");
            var disconnectRed = new SolidColorBrush(Color.FromRgb(255, 71, 87));
            HeroConnectButton.Foreground = disconnectRed;
            HeroConnectButton.BorderBrush = disconnectRed;

            HeroStatusText.Text = _settings.ConnectionMode == ConnectionMode.Tun
                ? LocalizationService.Pick("TUN подключён", "TUN connected")
                : LocalizationService.Pick("Системный прокси активен", "System Proxy active");
            HeroStatusText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            HeroNodeText.Text = nodeSummary;
            TestProxyPingButton.Visibility = Visibility.Visible;

            SidebarStatusDot.Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            SidebarStatusText.Text = LocalizationService.Pick("Подключено", "Connected");
            SidebarStatusText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            SetHeroPulse(true);
        }
        else
        {
            HeroConnectButton.Content = LocalizationService.Pick("Подключить", "Connect");
            var accentBrush = Application.Current.Resources["AccentBrush"] as Brush
                ?? new SolidColorBrush(Color.FromRgb(239, 68, 68));
            HeroConnectButton.Foreground = accentBrush;
            HeroConnectButton.BorderBrush = accentBrush;

            HeroStatusText.Text = LocalizationService.Pick("Защита отключена", "Protection disabled");
            HeroStatusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 255, 255));
            HeroNodeText.Text = nodeSummary;
            TestProxyPingButton.Visibility = Visibility.Collapsed;
            TestProxyPingButton.Content = LocalizationService.Pick("Проверить VLESS-пинг", "Check Proxy Ping");

            SidebarStatusDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            SidebarStatusText.Text = LocalizationService.Pick("Отключено", "Disconnected");
            SidebarStatusText.Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            SetHeroPulse(false);

            DlSpeedText.Text = LocalizationService.Pick("0 Б/с", "0 B/s");
            UlSpeedText.Text = LocalizationService.Pick("0 Б/с", "0 B/s");
            ExitIpText.Text = "—";
            ExitLocationText.Text = LocalizationService.Pick("Не подключено", "Not connected");
        }
    }

    private void OnFlagLoaded(string countryCode)
    {
        Dispatcher.BeginInvoke(() =>
        {
            foreach (VlessNode node in _allNodes)
            {
                if (string.Equals(node.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase))
                {
                    node.NotifyFlagUpdated();
                }
            }

            VlessNode? selected = GetSelectedNode();
            if (selected != null && string.Equals(selected.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase))
            {
                HeroFlagImage.Source = selected.FlagIcon;
            }
        });
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Opacity = 1;
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Focus();
        RenderSparkline();
        FlushPendingLogs();
    }

    private void HeroRiskBadge_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if ((DateTime.UtcNow - _lastRiskBadgeCheckUtc).TotalSeconds >= 5)
        {
            _lastRiskBadgeCheckUtc = DateTime.UtcNow;
            RefreshHeroRiskBadge();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        CleanupResources();
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        CleanupResources();
        Application.Current.Shutdown();
    }

    private void CleanupResources()
    {
        if (Application.Current is App app)
        {
            app.IsCleanShutdown = true;
        }
        _coreRunner.LogReceived -= OnCoreLogReceived;
        _coreRunner.FatalErrorOccurred -= OnCoreFatalError;
        _coreRunner.StateChanged -= OnCoreStateChanged;
        _clashApi.TrafficTick -= OnTrafficTick;
        FlagIconService.FlagLoaded -= OnFlagLoaded;
        _uiTimer.Stop();
        KillSwitchService.Disable();
        SystemProxyService.Disable();
        _hotkeyService.Dispose();
        _clashApi.Dispose();
        _coreRunner.Dispose();
        _zapretService.Dispose();
        CompatibilityService.ResumeZapretServiceSync();
        _trayService.Dispose();
    }

    private void RefreshZapretUi()
    {
        string ver = _zapretService.InstalledVersion;
        string verLabel = string.IsNullOrWhiteSpace(ver) ? "Не скачан" : ver;
        ZapretVersionBadge.Text = verLabel;
        ZapretSettingsVersionText.Text = verLabel;

        List<string> strategies = _zapretService.GetAvailableStrategies();
        bool prevInit = _isInitializing;
        _isInitializing = true;
        ZapretStrategyCombo.ItemsSource = strategies;
        if (!string.IsNullOrWhiteSpace(_settings.ZapretStrategy) &&
            strategies.Contains(_settings.ZapretStrategy, StringComparer.OrdinalIgnoreCase))
        {
            ZapretStrategyCombo.SelectedItem = strategies.First(s =>
                string.Equals(s, _settings.ZapretStrategy, StringComparison.OrdinalIgnoreCase));
        }
        else if (strategies.Count > 0)
        {
            ZapretStrategyCombo.SelectedIndex = 0;
        }

        foreach (ComboBoxItem item in ZapretGameFilterCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), _settings.ZapretGameFilter, StringComparison.OrdinalIgnoreCase))
            {
                ZapretGameFilterCombo.SelectedItem = item;
                break;
            }
        }

        string currentIpSet = _zapretService.IsInstalled ? _zapretService.GetIpSetMode() : _settings.ZapretIpSetMode;
        foreach (ComboBoxItem item in ZapretIpSetCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), currentIpSet, StringComparison.OrdinalIgnoreCase))
            {
                ZapretIpSetCombo.SelectedItem = item;
                break;
            }
        }

        string ytWsMode = string.IsNullOrWhiteSpace(_settings.ZapretYoutubeWsMode) ? "ws-disorder" : _settings.ZapretYoutubeWsMode;
        foreach (ComboBoxItem item in ZapretYoutubeWsCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), ytWsMode, StringComparison.OrdinalIgnoreCase))
            {
                ZapretYoutubeWsCombo.SelectedItem = item;
                break;
            }
        }

        ZapretDashToggle.IsChecked = _settings.ZapretEnabled;
        _isInitializing = prevInit;

        if (_zapretService.IsRunning)
        {
            ZapretStatusDot.Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            string active = string.IsNullOrWhiteSpace(_zapretService.CurrentStrategy) ? _settings.ZapretStrategy : _zapretService.CurrentStrategy;
            ZapretDashStatusText.Text = LocalizationService.Pick(
                $"Активен · стратегия «{active}» · VPN-серверы исключены",
                $"Active · strategy «{active}» · VPN servers excluded");
        }
        else
        {
            ZapretStatusDot.Fill = new SolidColorBrush(Color.FromRgb(113, 120, 136));
            ZapretDashStatusText.Text = _zapretService.IsInstalled
                ? LocalizationService.Pick("Выключен · работает независимо от VPN с исключением серверов", "Disabled · runs independently from VPN with server exclusions")
                : LocalizationService.Pick("Не установлен · при включении скачается автоматически", "Not installed · will download automatically when enabled");
        }
    }

    private async Task UpdateZapretInBackgroundAsync()
    {
        try
        {
            (bool updated, string version) = await _zapretService.EnsureUpdatedAsync(
                msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));
            if (updated)
            {
                AppendLog($"[Zapret] Обновлён до {version}.");
            }
            RefreshZapretUi();
            if (_settings.ZapretEnabled && !_zapretService.IsRunning)
            {
                await EnableZapretAsync(autoPickIfEmpty: true, verifyWorking: true);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Zapret] Ошибка автообновления: {ex.Message}");
            if (_settings.ZapretEnabled && _zapretService.IsInstalled && !_zapretService.IsRunning)
            {
                await EnableZapretAsync(autoPickIfEmpty: true, verifyWorking: true);
            }
        }
    }

    private async Task EnableZapretAsync(bool autoPickIfEmpty, bool verifyWorking = false)
    {
        try
        {
            if (!_zapretService.IsInstalled)
            {
                ZapretDashStatusText.Text = "Скачивание zapret-discord-youtube...";
                await _zapretService.EnsureUpdatedAsync(msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));
                RefreshZapretUi();
            }

            if (autoPickIfEmpty && string.IsNullOrWhiteSpace(_settings.ZapretStrategy))
            {
                ZapretDashStatusText.Text = "Автоподбор оптимальной стратегии...";
                string best = await _zapretService.FindOptimalStrategyAsync(
                    _allNodes,
                    _settings.ZapretGameFilter,
                    msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                    youtubeWsMode: _settings.ZapretYoutubeWsMode);
                _settings.ZapretStrategy = best;
                PersistSettings();
                verifyWorking = false;
            }

            await _zapretService.StartAsync(
                _settings.ZapretStrategy,
                _allNodes,
                _settings.ZapretGameFilter,
                msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                youtubeWsMode: _settings.ZapretYoutubeWsMode);

            if (verifyWorking && !_coreRunner.IsRunning)
            {
                await Task.Delay(500);
                bool ok = await _zapretService.ProbeCurrentStrategyAsync();
                if (!ok)
                {
                    AppendLog($"[Zapret] Стратегия «{_settings.ZapretStrategy}» не отвечает — запускаю автоподбор...");
                    ZapretDashStatusText.Text = "Текущая стратегия не отвечает, автоподбор...";
                    string best = await _zapretService.FindOptimalStrategyAsync(
                        _allNodes,
                        _settings.ZapretGameFilter,
                        msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                        youtubeWsMode: _settings.ZapretYoutubeWsMode);
                    _settings.ZapretStrategy = best;
                    PersistSettings();
                    await _zapretService.StartAsync(
                        best,
                        _allNodes,
                        _settings.ZapretGameFilter,
                        msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                        youtubeWsMode: _settings.ZapretYoutubeWsMode);
                }
            }

            RefreshZapretUi();
        }
        catch (Exception ex)
        {
            _settings.ZapretEnabled = false;
            PersistSettings();
            RefreshZapretUi();
            AppendLog($"[Zapret] Ошибка запуска: {ex.Message}");
        }
    }

    private async void ZapretToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        bool enable = ZapretDashToggle.IsChecked == true;
        _settings.ZapretEnabled = enable;
        PersistSettings();

        if (enable)
        {
            ZapretDashToggle.IsEnabled = false;
            try
            {
                await EnableZapretAsync(autoPickIfEmpty: true);
            }
            finally
            {
                ZapretDashToggle.IsEnabled = true;
            }
        }
        else
        {
            _zapretService.Stop();
            RefreshZapretUi();
        }
    }

    private async void ZapretAutoPick_Click(object sender, RoutedEventArgs e)
    {
        ZapretDashAutoPickBtn.IsEnabled = false;
        ZapretSettingsAutoPickBtn.IsEnabled = false;
        try
        {
            if (!_zapretService.IsInstalled)
            {
                ZapretDashStatusText.Text = "Скачивание zapret-discord-youtube...";
                await _zapretService.EnsureUpdatedAsync(msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));
            }

            ZapretDashStatusText.Text = "Тестирование стратегий (YouTube + Discord)...";
            string best = await _zapretService.FindOptimalStrategyAsync(
                _allNodes,
                _settings.ZapretGameFilter,
                msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                youtubeWsMode: _settings.ZapretYoutubeWsMode);
            _settings.ZapretStrategy = best;
            _settings.ZapretEnabled = true;
            PersistSettings();
            await _zapretService.StartAsync(
                best,
                _allNodes,
                _settings.ZapretGameFilter,
                msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                youtubeWsMode: _settings.ZapretYoutubeWsMode);
            RefreshZapretUi();
            NotifyTray("Kagemusha — Zapret", $"Выбрана стратегия «{best}»");
        }
        catch (Exception ex)
        {
            AppendLog($"[Zapret] Ошибка автоподбора: {ex.Message}");
            RefreshZapretUi();
        }
        finally
        {
            ZapretDashAutoPickBtn.IsEnabled = true;
            ZapretSettingsAutoPickBtn.IsEnabled = true;
        }
    }

    private async void ZapretUpdate_Click(object sender, RoutedEventArgs e)
    {
        ZapretUpdateButton.IsEnabled = false;
        ZapretSettingsVersionText.Text = LocalizationService.Pick("Обновление...", "Updating...");
        try
        {
            (bool updated, string version) = await _zapretService.EnsureUpdatedAsync(
                msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));
            string statusMsg = updated
                ? LocalizationService.Pick($"Zapret обновлён до {version}.", $"Zapret updated to {version}.")
                : LocalizationService.Pick($"Уже установлена актуальная версия {version}.", $"Already up to date: {version}.");
            AppendLog($"[Zapret] {statusMsg}");
            RefreshZapretUi();
            if (_settings.ZapretEnabled && !_zapretService.IsRunning)
            {
                await EnableZapretAsync(autoPickIfEmpty: true);
            }
            MessageBox.Show(statusMsg, "Kagemusha — Zapret", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[Zapret] Ошибка обновления: {ex.Message}");
            RefreshZapretUi();
            MessageBox.Show(
                LocalizationService.Pick(
                    $"Ошибка обновления Zapret:\n{ex.Message}",
                    $"Zapret update failed:\n{ex.Message}"),
                "Kagemusha — Zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            ZapretUpdateButton.IsEnabled = true;
        }
    }

    private async void ZapretYoutubeWsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ZapretYoutubeWsCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _settings.ZapretYoutubeWsMode = item.Tag?.ToString() ?? "ws-disorder";
        PersistSettings();
        if (_settings.ZapretEnabled)
        {
            await EnableZapretAsync(autoPickIfEmpty: false);
        }
    }

    private async void ZapretStrategyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ZapretStrategyCombo.SelectedItem is not string chosen)
        {
            return;
        }

        _settings.ZapretStrategy = chosen;
        PersistSettings();
        if (_settings.ZapretEnabled)
        {
            await EnableZapretAsync(autoPickIfEmpty: false);
        }
        else
        {
            RefreshZapretUi();
        }
    }

    private void ZapretAutoUpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.ZapretAutoUpdate = ZapretAutoUpdateCheck.IsChecked == true;
        PersistSettings();
    }

    private async void ZapretGameFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ZapretGameFilterCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _settings.ZapretGameFilter = item.Tag?.ToString() ?? "disabled";
        PersistSettings();
        if (_settings.ZapretEnabled)
        {
            await EnableZapretAsync(autoPickIfEmpty: false);
        }
    }

    private async void ZapretIpSetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ZapretIpSetCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        string mode = item.Tag?.ToString() ?? "loaded";
        _settings.ZapretIpSetMode = mode;
        PersistSettings();
        _zapretService.SetIpSetMode(mode);
        if (_settings.ZapretEnabled)
        {
            await EnableZapretAsync(autoPickIfEmpty: false);
        }
    }

    private async void ZapretIpSetUpdate_Click(object sender, RoutedEventArgs e)
    {
        ZapretIpSetUpdateBtn.IsEnabled = false;
        try
        {
            await _zapretService.UpdateIpSetListAsync();
            AppendLog("[Zapret] Список ipset-all.txt обновлён.");
            RefreshZapretUi();
            if (_settings.ZapretEnabled)
            {
                await EnableZapretAsync(autoPickIfEmpty: false);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Zapret] Ошибка обновления ipset: {ex.Message}");
        }
        finally
        {
            ZapretIpSetUpdateBtn.IsEnabled = true;
        }
    }

    private void ZapretOpenList_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string fileName)
        {
            _zapretService.OpenUserListFile(fileName);
        }
    }

    private void ApplyAccentTheme(string? themeName)
    {
        (Color accent, Color tint) = (themeName ?? "Crimson").ToLowerInvariant() switch
        {
            "indigo" => (Color.FromRgb(124, 140, 255), Color.FromRgb(29, 34, 53)),
            "emerald" => (Color.FromRgb(52, 211, 153), Color.FromRgb(20, 42, 36)),
            "cyan" => (Color.FromRgb(56, 189, 248), Color.FromRgb(18, 38, 52)),
            _ => (Color.FromRgb(239, 68, 68), Color.FromRgb(43, 22, 27))
        };

        Application.Current.Resources["AccentBrush"] = new SolidColorBrush(accent);
        Application.Current.Resources["AccentTintBrush"] = new SolidColorBrush(tint);

        if (IsLoaded)
        {
            UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        }
    }

    private async void VpnAdvancedSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _settings.EnableWatchdogFailover = WatchdogFailoverCheck.IsChecked == true;
        _settings.KillSwitch = KillSwitchCheck.IsChecked == true;
        _settings.EnableCaptivePortalCheck = CaptivePortalCheck.IsChecked == true;
        _settings.EnableSsidProfiles = EnableSsidProfilesCheck.IsChecked == true;

        bool configChanged =
            _settings.AllowLan != (AllowLanCheck.IsChecked == true) ||
            _settings.BypassTorrentsToDirect != (BypassTorrentsCheck.IsChecked == true) ||
            _settings.EnableDnsShield != (DnsShieldCheck.IsChecked == true) ||
            _settings.EnableWarpChain != (EnableWarpChainCheck.IsChecked == true);

        _settings.AllowLan = AllowLanCheck.IsChecked == true;
        _settings.BypassTorrentsToDirect = BypassTorrentsCheck.IsChecked == true;
        _settings.EnableDnsShield = DnsShieldCheck.IsChecked == true;
        _settings.EnableWarpChain = EnableWarpChainCheck.IsChecked == true;

        if (_settings.EnableWarpChain && string.IsNullOrWhiteSpace(_settings.WarpPrivateKey))
        {
            AppendLog("[WARP] Укажите Private Key и нажмите «Сохранить WARP», чтобы цепочка активировалась.");
        }

        if (!_settings.KillSwitch)
        {
            KillSwitchService.Disable();
        }

        PersistSettings();
        RefreshHeroRiskBadge();
        if (configChanged)
        {
            await RestartTunnelIfRunningAsync();
        }
    }

    private async void NetworkDoctorButton_Click(object sender, RoutedEventArgs e)
    {
        NetworkDoctorButton.IsEnabled = false;
        try
        {
            if (_coreRunner.IsRunning)
            {
                _isExplicitDisconnect = true;
                _clashApi.Stop();
                await _coreRunner.StopAsync(_activeTunInterfaceName);
                UpdateConnectionUi(false);
            }

            if (_zapretService.IsRunning)
            {
                _zapretService.Stop();
            }

            string report = await NetworkDoctorService.RepairNetworkAsync();
            AppendLog($"[Network Doctor]\n{report}");
            RefreshCompatibilityStatus();
            RefreshHeroRiskBadge();
            MessageBox.Show(report, "Network Doctor — диагностика завершена", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            NetworkDoctorButton.IsEnabled = true;
        }
    }

    private async void CheckAppUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        CheckAppUpdateButton.IsEnabled = false;
        try
        {
            AppUpdateInfo info = await AppUpdateService.CheckForUpdateAsync();
            if (!info.HasUpdate)
            {
                MessageBox.Show(
                    LocalizationService.Pick(
                        $"У вас установлена актуальная версия Kagemusha {info.CurrentVersion}.",
                        $"You already have the latest version of Kagemusha {info.CurrentVersion}."),
                    "Kagemusha",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            await PromptAndRunAppUpdateAsync(info);
        }
        catch (Exception ex)
        {
            AppendLog($"[AppUpdate] {ex.Message}");
            MessageBox.Show(
                LocalizationService.Pick(
                    $"Не удалось проверить обновления на GitHub:\n{ex.Message}",
                    $"Failed to check GitHub updates:\n{ex.Message}"),
                "Kagemusha",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            CheckAppUpdateButton.IsEnabled = true;
        }
    }

    private async Task CheckAppUpdateInBackgroundAsync()
    {
        try
        {
            AppUpdateInfo info = await AppUpdateService.CheckForUpdateAsync();
            if (!info.HasUpdate)
            {
                return;
            }

            AppendLog($"[AppUpdate] Доступно обновление Kagemusha v{info.LatestVersion} (текущая: {info.CurrentVersion}): {info.ReleaseUrl}");
            NotifyTray("Kagemusha", LocalizationService.Pick(
                $"Доступна новая версия {info.LatestVersion}",
                $"New version {info.LatestVersion} is available"));
            await Dispatcher.InvokeAsync(async () => await PromptAndRunAppUpdateAsync(info));
        }
        catch
        {
        }
    }

    private async Task PromptAndRunAppUpdateAsync(AppUpdateInfo info)
    {
        string prompt = LocalizationService.Pick(
            $"Доступна новая версия Kagemusha {info.LatestVersion} (у вас {info.CurrentVersion}).\n\nСкачать установщик и обновить сейчас?",
            $"A new version of Kagemusha {info.LatestVersion} is available (current: {info.CurrentVersion}).\n\nDownload installer and update now?");

        if (MessageBox.Show(prompt, "Kagemusha Update", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        CheckAppUpdateButton.IsEnabled = false;
        try
        {
            bool launched = await AppUpdateService.DownloadAndRunInstallerAsync(
                info,
                status => Dispatcher.BeginInvoke(() => AppendLog($"[AppUpdate] {status}")));
            if (launched)
            {
                if (_coreRunner.IsRunning)
                {
                    _isExplicitDisconnect = true;
                    KillSwitchService.Disable();
                    SystemProxyService.Disable();
                    _clashApi.Stop();
                    await _coreRunner.StopAsync(_activeTunInterfaceName);
                }
                if (_zapretService.IsRunning)
                {
                    _zapretService.Stop();
                }
                ExitApplication();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[AppUpdate ERROR] {ex.Message}");
            MessageBox.Show(ex.Message, "Kagemusha Update", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            CheckAppUpdateButton.IsEnabled = true;
        }
    }

    private async void UpdateCoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_coreRunner.IsRunning)
        {
            MessageBox.Show("Сначала отключите VPN, чтобы заменить файл sing-box.exe.", "Обновление ядра", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        UpdateCoreButton.IsEnabled = false;
        try
        {
            string coreExe = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
            (bool updated, string msg) = await CoreUpdateService.UpdateSingBoxAsync(
                coreExe,
                s => Dispatcher.BeginInvoke(() => CoreVersionText.Text = s));
            AppendLog($"[CoreUpdate] {msg}");
            await RefreshCoreVersionAsync();
            MessageBox.Show(msg, "Обновление sing-box", MessageBoxButton.OK, updated ? MessageBoxImage.Information : MessageBoxImage.None);
        }
        catch (Exception ex)
        {
            AppendLog($"[CoreUpdate ERROR] {ex.Message}");
            MessageBox.Show($"Ошибка обновления ядра: {ex.Message}", "Обновление sing-box", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            UpdateCoreButton.IsEnabled = true;
        }
    }

    private async void WarpApplyButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.WarpServer = string.IsNullOrWhiteSpace(WarpServerBox.Text) ? "engage.cloudflareclient.com" : WarpServerBox.Text.Trim();
        _settings.WarpPort = int.TryParse(WarpPortBox.Text.Trim(), out int wp) && wp > 0 && wp <= 65535 ? wp : 2408;
        _settings.WarpLocalAddress = string.IsNullOrWhiteSpace(WarpLocalAddrBox.Text) ? "172.16.0.2/32" : WarpLocalAddrBox.Text.Trim();
        _settings.WarpPrivateKey = WarpPrivateKeyBox.Text.Trim();
        _settings.WarpPeerPublicKey = string.IsNullOrWhiteSpace(WarpPeerKeyBox.Text) ? "bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=" : WarpPeerKeyBox.Text.Trim();
        _settings.WarpReserved = WarpReservedBox.Text.Trim();
        PersistSettings();
        AppendLog("[WARP] Параметры цепочки сохранены.");
        if (_settings.EnableWarpChain)
        {
            await RestartTunnelIfRunningAsync();
        }
    }

    private void BindSsidButton_Click(object sender, RoutedEventArgs e)
    {
        string? ssid = NetworkEnvironmentService.GetCurrentWifiSsid();
        if (string.IsNullOrWhiteSpace(ssid))
        {
            MessageBox.Show("Не обнаружено активное Wi-Fi подключение.", "Профили Wi-Fi (SSID)", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SsidProfileRule? existing = _settings.SsidProfiles.FirstOrDefault(p =>
            string.Equals(p.Ssid, ssid, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            existing = new SsidProfileRule { Ssid = ssid };
            _settings.SsidProfiles.Add(existing);
        }

        existing.ConnectionMode = _settings.ConnectionMode;
        existing.EnableKillSwitch = _settings.KillSwitch;
        existing.EnableZapret = _settings.ZapretEnabled;
        PersistSettings();
        RefreshSsidUi();
        AppendLog($"[SSID] Сеть «{ssid}» привязана: режим {existing.ConnectionMode}, KillSwitch={existing.EnableKillSwitch}, Zapret={existing.EnableZapret}.");
    }

    private async Task ApplyMatchingSsidProfileAsync()
    {
        string? ssid = await Task.Run(NetworkEnvironmentService.GetCurrentWifiSsid);
        if (string.IsNullOrWhiteSpace(ssid))
        {
            return;
        }

        SsidProfileRule? profile = _settings.SsidProfiles.FirstOrDefault(p =>
            string.Equals(p.Ssid, ssid, StringComparison.OrdinalIgnoreCase));
        if (profile == null)
        {
            return;
        }

        _settings.ConnectionMode = profile.ConnectionMode;
        _settings.KillSwitch = profile.EnableKillSwitch;
        ConnModeTunRadio.IsChecked = _settings.ConnectionMode == ConnectionMode.Tun;
        ConnModeSysProxyRadio.IsChecked = _settings.ConnectionMode == ConnectionMode.SystemProxy;
        KillSwitchCheck.IsChecked = _settings.KillSwitch;
        AppendLog($"[SSID] Применён профиль для Wi-Fi «{ssid}»: {profile.ConnectionMode}.");
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || LanguageCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _settings.Language = item.Tag?.ToString() ?? string.Empty;
        LocalizationService.ApplyLanguage(_settings.Language);
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        RefreshCompatibilityStatus();
        RefreshRulesView();
        UpdateRulesModeHint();
        UpdateRuSitesUi();
        UpdateSubscriptionCard();
        RefreshZapretUi();
        RefreshSsidUi();
        _ = RefreshCoreVersionAsync();
        RefreshHeroRiskBadge();
    }

    private void RefreshSsidUi()
    {
        _ = Task.Run(NetworkEnvironmentService.GetCurrentWifiSsid).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                string? ssid = t.Result;
                CurrentSsidText.Text = string.IsNullOrWhiteSpace(ssid)
                    ? "Текущая Wi-Fi сеть: не подключена (Ethernet или отключён Wi-Fi)"
                    : $"Текущая Wi-Fi сеть: {ssid}";
                SsidProfilesText.Text = _settings.SsidProfiles.Count == 0
                    ? "Привязок сетей пока нет"
                    : "Привязаны: " + string.Join(", ", _settings.SsidProfiles.Select(p => $"{p.Ssid} ({p.ConnectionMode})"));
            });
        });
    }

    private async Task RefreshCoreVersionAsync()
    {
        string coreExe = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
        string? ver = await CoreUpdateService.GetLocalVersionAsync(coreExe);
        CoreVersionText.Text = string.IsNullOrWhiteSpace(ver)
            ? LocalizationService.Pick("Ядро sing-box: не найдено", "sing-box core: not found")
            : LocalizationService.Pick($"Ядро sing-box: версия {ver}", $"sing-box core: version {ver}");
    }

    private void RefreshHeroRiskBadge()
    {
        _ = Task.Run(() =>
        {
            bool extWinws = false;
            string ownBaseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (string procName in new[] { "winws", "winws2" })
            {
                foreach (Process p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        string? path = p.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(path) ||
                            !path.StartsWith(ownBaseDir, StringComparison.OrdinalIgnoreCase))
                        {
                            extWinws = true;
                            break;
                        }
                    }
                    catch
                    {
                        if (!_zapretService.IsRunning)
                        {
                            extWinws = true;
                            break;
                        }
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }

                if (extWinws)
                {
                    break;
                }
            }

            List<string> antiCheats = NetworkEnvironmentService.DetectRunningAntiCheats();
            string? ssid = NetworkEnvironmentService.GetCurrentWifiSsid();
            return NetworkEnvironmentService.BuildRiskSummary(_settings, extWinws, false, antiCheats, ssid);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                return;
            }

            (bool hasWarnings, string tooltip) = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                HeroRiskBadge.ToolTip = tooltip;
                if (hasWarnings)
                {
                    HeroRiskBadge.Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x1D, 0x12));
                    HeroRiskBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    HeroRiskBadgeText.Text = "!";
                    HeroRiskBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                }
                else
                {
                    HeroRiskBadge.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x21, 0x29));
                    HeroRiskBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
                    HeroRiskBadgeText.Text = "i";
                    HeroRiskBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
                }
            });
        });
    }

    private async Task RunWatchdogCheckAsync()
    {
        if (_isWatchdogChecking || !_coreRunner.IsRunning || _isTransitioning)
        {
            return;
        }

        if (_settings.AutoSelectBest)
        {
            _watchdogFailures = 0;
            return;
        }

        _isWatchdogChecking = true;
        try
        {
            int checkPort = _settings.ProxyCheckPort > 0 ? _settings.ProxyCheckPort : 10808;
            bool ok = await NetworkEnvironmentService.VerifyProxyConnectivityAsync(checkPort, 4000);
            if (ok)
            {
                _watchdogFailures = 0;
                return;
            }

            _watchdogFailures++;
        }
        catch
        {
            _watchdogFailures++;
        }
        finally
        {
            _isWatchdogChecking = false;
        }

        if (_watchdogFailures >= 3 && _coreRunner.IsRunning && !_isTransitioning)
        {
            _watchdogFailures = 0;
            AppendLog("[Watchdog] 3 сбоя проверки трафика подряд — выполняю Auto-Failover...");
            List<VlessNode> candidates = _allNodes
                .Where(n => !SubscriptionService.IsPlaceholderNode(n))
                .ToList();
            if (candidates.Count > 1)
            {
                VlessNode? current = GetSelectedNode();
                int idx = current == null ? -1 : candidates.FindIndex(n => string.Equals(n.Name, current.Name, StringComparison.Ordinal));
                VlessNode next = candidates[(idx + 1) % candidates.Count];
                _settings.SelectedNodeName = next.Name;
                bool prevInit = _isInitializing;
                _isInitializing = true;
                RefreshNodesView();
                _isInitializing = prevInit;
                PersistSettings();
                AppendLog($"[Watchdog] Переключение на резервный узел: {next.DisplayName}");
            }
            await SwitchActiveNodeOrRestartAsync();
        }
    }

    private void ResetKillSwitch_Click(object sender, RoutedEventArgs e)
    {
        KillSwitchService.Disable();
        AppendLog("[KillSwitch] Правила блокировки Firewall сброшены.");
    }

    private async void LocalProxyApply_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LocalProxyPortBox.Text.Trim(), out int port) || port < 1024 || port > 65535)
        {
            MessageBox.Show("Укажите порт от 1024 до 65535.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.SystemProxyPort = port;
        LocalProxyCopyBtn.Content = $"127.0.0.1:{port}";
        PersistSettings();
        await RestartTunnelIfRunningAsync();
    }

    private void CopyLocalProxy_Click(object sender, RoutedEventArgs e)
    {
        string addr = $"127.0.0.1:{_settings.SystemProxyPort}";
        Clipboard.SetText(addr);
        AppendLog($"[Kagemusha] Скопирован адрес локального прокси: {addr}");
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isInitializing || sender is not RadioButton rb || rb.Tag is not string theme)
        {
            return;
        }

        _settings.AccentTheme = theme;
        ApplyAccentTheme(theme);
        PersistSettings();
    }

    private void StartPageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || StartPageCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _settings.StartPage = item.Tag?.ToString() ?? "Dashboard";
        PersistSettings();
    }

    private void ShowZapretDashCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.ShowZapretOnDashboard = ShowZapretDashCheck.IsChecked == true;
        ZapretDashboardCard.Visibility = _settings.ShowZapretOnDashboard ? Visibility.Visible : Visibility.Collapsed;
        PersistSettings();
    }

    private void NotifyTray(string title, string message, bool isWarning = false)
    {
        if (_settings.EnableTrayNotifications)
        {
            _trayService.ShowNotification(title, message, isWarning);
        }
    }

    private void PingModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isInitializing || sender is not RadioButton rb || rb.Tag is not string tag)
        {
            return;
        }

        _settings.PingMode = string.Equals(tag, "UrlTest", StringComparison.OrdinalIgnoreCase)
            ? PingMode.UrlTest
            : PingMode.Tcp;
        PersistSettings();
    }

    private void EnsureRuleProfilesInitialized()
    {
        if (_settings.RuleProfiles.Count == 0)
        {
            _settings.RuleProfiles.Add(new RuleProfile
            {
                Name = string.IsNullOrWhiteSpace(_settings.ActiveRuleProfile) ? "Основной" : _settings.ActiveRuleProfile,
                Mode = _settings.Mode,
                RussianSitesThroughVpn = _settings.RussianSitesThroughVpn,
                Rules = _rules.ToList()
            });
        }

        if (string.IsNullOrWhiteSpace(_settings.ActiveRuleProfile) ||
            !_settings.RuleProfiles.Any(p => string.Equals(p.Name, _settings.ActiveRuleProfile, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.ActiveRuleProfile = _settings.RuleProfiles[0].Name;
        }
    }

    private void RefreshRuleProfilesCombo()
    {
        bool prevInit = _isInitializing;
        _isInitializing = true;
        RuleProfileCombo.ItemsSource = _settings.RuleProfiles.Select(p => p.Name).ToList();
        RuleProfileCombo.SelectedItem = _settings.RuleProfiles
            .FirstOrDefault(p => string.Equals(p.Name, _settings.ActiveRuleProfile, StringComparison.OrdinalIgnoreCase))?.Name;
        DeleteRuleProfileBtn.IsEnabled = _settings.RuleProfiles.Count > 1;
        _isInitializing = prevInit;
    }

    private async void RuleProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || RuleProfileCombo.SelectedItem is not string profileName)
        {
            return;
        }

        RuleProfile? target = _settings.RuleProfiles.FirstOrDefault(p =>
            string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            return;
        }

        _settings.ActiveRuleProfile = target.Name;
        _settings.Mode = target.Mode;
        _settings.RussianSitesThroughVpn = target.RussianSitesThroughVpn;

        _rules.Clear();
        foreach (RoutingRule r in target.Rules)
        {
            _rules.Add(new RoutingRule
            {
                Enabled = r.Enabled,
                Type = r.Type,
                Value = r.Value,
                DisplayName = r.DisplayName,
                Action = r.Action
            });
        }

        _isInitializing = true;
        ModeWhitelistRadio.IsChecked = target.Mode == RoutingMode.Whitelist;
        ModeBlacklistRadio.IsChecked = target.Mode == RoutingMode.Blacklist;
        ModeGlobalRadio.IsChecked = target.Mode == RoutingMode.Global;
        RulesModeGlobalCard.IsChecked = target.Mode == RoutingMode.Global;
        RulesModeAppsCard.IsChecked = target.Mode != RoutingMode.Global;
        RuSitesToggle.IsChecked = target.RussianSitesThroughVpn;
        _isInitializing = false;

        UpdateRulesModeHint();
        UpdateRuSitesUi();
        RefreshRulesView();
        PersistSettings();
        UpdateConnectionUi(_coreRunner.IsRunning, GetSelectedNode()?.DisplayName);
        await RestartTunnelIfRunningAsync();
    }

    private void CreateRuleProfile_Click(object sender, RoutedEventArgs e)
    {
        string baseName = $"Профиль {_settings.RuleProfiles.Count + 1}";
        string name = ShowSimpleInputDialog("Новый профиль правил", "Название профиля:", baseName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (_settings.RuleProfiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("Профиль с таким именем уже существует.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.RuleProfiles.Add(new RuleProfile
        {
            Name = name,
            Mode = _settings.Mode,
            RussianSitesThroughVpn = _settings.RussianSitesThroughVpn,
            Rules = _rules.Select(r => new RoutingRule
            {
                Enabled = r.Enabled,
                Type = r.Type,
                Value = r.Value,
                DisplayName = r.DisplayName,
                Action = r.Action
            }).ToList()
        });
        _settings.ActiveRuleProfile = name;
        RefreshRuleProfilesCombo();
        PersistSettings();
    }

    private async void DeleteRuleProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.RuleProfiles.Count <= 1)
        {
            return;
        }

        RuleProfile? current = _settings.RuleProfiles.FirstOrDefault(p =>
            string.Equals(p.Name, _settings.ActiveRuleProfile, StringComparison.OrdinalIgnoreCase));
        if (current != null)
        {
            _settings.RuleProfiles.Remove(current);
        }

        _settings.ActiveRuleProfile = _settings.RuleProfiles[0].Name;
        RefreshRuleProfilesCombo();
        RuleProfileCombo_SelectionChanged(RuleProfileCombo, null!);
        await Task.CompletedTask;
    }

    private string ShowSimpleInputDialog(string title, string label, string defaultText)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 175,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(0x11, 0x13, 0x18)),
            Foreground = Brushes.White
        };
        WindowThemeHelper.EnableDarkTitleBar(win);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8), Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)) });
        var box = new TextBox { Text = defaultText, Margin = new Thickness(0, 0, 0, 14) };
        root.Children.Add(box);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Отмена", Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => win.DialogResult = false;
        var ok = new Button { Content = "Создать", Style = (Style)FindResource("PrimaryButton") };
        ok.Click += (_, _) => win.DialogResult = true;
        btns.Children.Add(cancel);
        btns.Children.Add(ok);
        root.Children.Add(btns);
        win.Content = root;
        box.SelectAll();
        box.Focus();

        return win.ShowDialog() == true ? box.Text.Trim() : string.Empty;
    }
}
