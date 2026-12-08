using System.Net.Http;
using Gauge.Localization;
using Gauge.Models;
using Gauge.Providers;
using Gauge.Providers.Internal;
using Gauge.Services;
using Gauge.Services.ApiCost;
using Gauge.ViewModels;
using Gauge.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace Gauge;

/// <summary>
/// Application root. Gauge is a tray-only background app, so the main window is
/// created but never activated at startup — nothing is shown to the user yet.
/// The tray icon owns all user interaction for now.
/// </summary>
public partial class App : Application
{
    // Held so they are not garbage-collected while the app runs.
    private PopoverWindow? _popover;
    private TrayIconService? _trayIcon;
    private UsageCoordinator? _coordinator;
    private ProviderStatusService? _statusService;
    private HttpClient? _statusHttpClient;
    private UsageNotificationService? _notificationService;
    private readonly DispatcherTimer _refreshIndicatorTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private UsageViewModel? _viewModel;
    private SettingsViewModel? _settingsViewModel;
    private IReadOnlyDictionary<ToolKind, IAuthenticationProvider>? _authentication;
    private readonly Dictionary<string, AccountConnection> _accountConnections = new();
    private ToolRegistry? _toolRegistry;
    private StartupService? _startupService;
    private NotificationSettingsStore? _notificationSettingsStore;
    private ViewModeSettingsStore? _viewModeSettingsStore;
    private DisplayBasisSettingsStore? _displayBasisSettingsStore;
    private StatusTargetSettingsStore? _statusTargetSettingsStore;
    private string _statusTarget = string.Empty;
    private SparklineSettingsStore? _sparklineSettingsStore;
    private WeeklyPaceModelSettingsStore? _paceModelSettingsStore;
    private ApiCostSettingsStore? _apiCostSettingsStore;
    private AutoUpdateSettingsStore? _autoUpdateSettingsStore;
    private ApiCostService? _apiCostService;
    // The last values known to have reached settings.json. A save that the file refuses
    // reverts its surface to the value here, never to a fresh read: an unreadable
    // settings.json is indistinguishable from an absent one and reads as this build's
    // defaults, so a read error would masquerade as the user's choice — and for the
    // notification kinds, whose default is on, would un-mute someone who muted.
    private NotificationPreferences _notificationPreferences = NotificationPreferences.Default;
    // Whether the preferences above came from a read that actually succeeded. Only the
    // notification kinds need this: their toggle MERGES onto the value (`With` keeps the
    // other kind), so an unread file's all-on default would be written back over a kind the
    // user muted. The three below are written whole, so the value they revert to is always
    // the same one their surface is already showing and cannot disagree with it.
    private bool _notificationPreferencesRead;
    private UsageViewMode _viewMode;
    private UsageDisplayBasis _displayBasis;
    private bool _showSparkline = true;
    private WeeklyPaceModel _paceModel = WeeklyPaceModel.Uniform;
    private bool _showApiCost;
    private bool _autoUpdate = true;
    private UpdateService? _updateService;
    private HttpClient? _httpClient;
    private AntigravityProvider? _antigravityProvider;
    private UsageHistoryStore? _historyStore;
    private volatile bool _sessionLocked;

    public App()
    {
        InitializeComponent();
        // Last-chance diagnostics for crashes a tray-only app would otherwise swallow
        // invisibly. Types and messages only — never tokens or CLI output.
        UnhandledException += (_, e) =>
            DiagnosticsLog.Write("app", $"Unhandled: {e.Exception?.GetType().Name}: {e.Message}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            DiagnosticsLog.Write("app", $"Unhandled (domain): {(e.ExceptionObject as Exception)?.GetType().Name}: {(e.ExceptionObject as Exception)?.Message}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
            DiagnosticsLog.Write("app", $"Unobserved task: {e.Exception.GetBaseException().GetType().Name}: {e.Exception.GetBaseException().Message}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Resolve the UI language before any window or the tray menu is built, so every
        // surface is created in the right language. First run detects it from the OS
        // display language and persists the choice to settings.json.
        Loc.Initialize(LanguageService.InitializeFromSettings());

        // Create the window but deliberately do NOT call Activate(): a WinUI
        // window stays hidden until activated, which is exactly the tray-only
        // background behavior we want at startup.
        _popover = new PopoverWindow();
        _popover.SettingsOpened += OnSettingsOpened;

        // A demo instance (--notification-demo / --popover-demo) runs beside the real tray
        // instance and must not own the per-user foreground-lock timeout: its exit would
        // restore the user's value underneath the main instance, which had zeroed it.
        var isDemoInstance = Environment.GetCommandLineArgs().Any(arg =>
            arg.Equals("--notification-demo", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("--popover-demo", StringComparison.OrdinalIgnoreCase));
        _trayIcon = new TrayIconService(manageForegroundLock: !isDemoInstance);
        _trayIcon.LeftClicked += OnTrayLeftClicked;
        _trayIcon.StartOnBootToggled += OnTrayStartOnBootToggled;
        _trayIcon.NotificationKindToggled += OnNotificationKindToggled;
        _trayIcon.ExitRequested += OnTrayExitRequested;

        // Reflect the real run-on-startup state in the tray menu checkmark.
        _startupService = new StartupService();
        _trayIcon.SetStartOnBootChecked(_startupService.IsEnabled());

        // Data pipeline: providers → UsageService (parallel + isolated) → coordinator
        // (one-minute scheduler with provider-specific cadences + cache + debounced forced
        // refresh) → view model → UI/tray.
        // Providers read each tool's real usage from its official OAuth usage API,
        // using the token the CLI already stores locally (read-only).
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // Which tools the user has registered ("+"/remove in settings). First run
        // defaults to Claude Code + Codex; persisted to %APPDATA%\Gauge\settings.json.
        _toolRegistry = new ToolRegistry(new ToolRegistryStore());
        var cliCredentials = new CliCredentialSource();
        // GitHub Copilot's token isn't a single fixed file: it reads from the gh CLI
        // (`gh auth token`) or a github-copilot apps.json/hosts.json file, whichever the
        // machine has — so the same build works across Windows setups, not just one.
        var githubCopilotCredentials = new GitHubCopilotCredentialSource();
        var credentials = new CredentialSourceChain(
            new ICredentialSource[] { cliCredentials, githubCopilotCredentials });
        var locator = new CliLocator();
        var processRunner = new CliProcessRunner();
        // Let the providers recover an expired local token after boot by nudging the official
        // CLI to refresh its own token, instead of failing until the tool is opened. Each uses
        // a command verified to go through the CLI's authenticated bootstrap (which performs
        // the refresh) WITHOUT spending model usage — a status command would only print cached
        // auth and never refresh:
        //   • Claude: `claude mcp list` (~5s). `claude auth status` is a no-op refresh.
        //   • Codex:  `codex doctor` (~3s, runs local health checks + a reachability probe).
        //     `codex login status` / `codex mcp list` never touch the ChatGPT token. The Codex
        //     token is a ~10-day JWT, so this rarely fires; the 30s timeout is generous for
        //     slow networks / low-spec PCs (the refresh completes early, so even a timeout
        //     leaves the freshened token on disk).
        var claudeTokenRefresher = new DelegatedTokenRefresher(
            "claude", "mcp list", TimeSpan.FromSeconds(15), locator, processRunner);
        var codexTokenRefresher = new DelegatedTokenRefresher(
            "codex", "doctor", TimeSpan.FromSeconds(30), locator, processRunner);
        // Read auth state through the full credential chain (not just the CLI source)
        // so non-CLI tools like GitHub Copilot report their real logged-in state on the card.
        // Antigravity's sign-in is owned by the IDE's OAuth with no Gauge-readable credential,
        // so its card state can't come from the credential chain like the CLI tools' do.
        var authentication = ToolCatalog.All
            .Select(descriptor => descriptor.Kind == ToolKind.Antigravity
                ? (IAuthenticationProvider)new AntigravityAuthenticationProvider()
                : new CliAuthenticationProvider(descriptor.Kind, credentials, locator, processRunner))
            .ToArray();
        _authentication = authentication.ToDictionary(provider => provider.Tool);

        // Providers are built for the whole catalog but only queried for registered
        // tools (the registry filter). Adding/removing a tool needs no pipeline rebuild.
        // Antigravity has no usage endpoint or Gauge-owned credential: it reads quota from the
        // IDE's local language server, or an engine Gauge launches itself when the IDE is closed.
        // Held for disposal so that delegate engine (and its sidecars) is torn down on exit.
        _antigravityProvider = new AntigravityProvider();
        var usageService = new UsageService(
            new IUsageProvider[]
            {
                new ClaudeProvider(_httpClient, new ClaudePlanSource(credentials, _httpClient), claudeTokenRefresher),
                new CodexProvider(_httpClient, credentials, codexTokenRefresher, appServerLocator: locator),
                _antigravityProvider,
                new GitHubCopilotProvider(_httpClient, credentials),
            },
            _toolRegistry.IsEnabled, _toolRegistry.IsActive, isRegisteredAccount: _toolRegistry.IsRegistered);

        void SyncAccountConnections()
        {
            var accounts = _toolRegistry.Accounts;
            foreach (var key in _accountConnections.Keys.Where(key => !accounts.Any(account => account.Key == key)).ToList())
            {
                _accountConnections.Remove(key);
                _notificationService?.SetToolHidden(key, false);
            }
            foreach (var account in accounts)
            {
                if (!_accountConnections.ContainsKey(account.Key))
                    _accountConnections.Add(account.Key, AccountConnection.Create(account, _httpClient, locator));
                _notificationService?.SetToolHidden(account.Key, _toolRegistry.IsHidden(account.Tool));
            }
            usageService.SetAdditionalProviders(accounts.Select(account => _accountConnections[account.Key].Usage));
        }

        SyncAccountConnections();
        _toolRegistry.AccountsChanged += (_, key) =>
        {
            SyncAccountConnections();
            _coordinator?.ReemitState();
            var refreshKey = StatusTargetMatcher.Descriptor(key)?.Kind == ToolKind.GitHubCopilot
                && !_toolRegistry.TracksNamedCopilotAccounts ? ToolCatalog.GitHubCopilot.DisplayName : key;
            if (_coordinator is { } coordinator) _ = coordinator.RefreshAsync(RefreshReason.ToolsChanged, refreshKey);
        };

        // Global settings toggles (notifications, run-on-startup) shown at the top of the
        // settings panel. The view model only emits intent; App owns the services and
        // applies/reconciles the change (see OnGlobal* handlers below). The initial state
        // comes from the persisted notifications flag and the real Run-key startup state.
        _notificationSettingsStore = new NotificationSettingsStore();
        // The surfaces need something to show even when the file cannot be read, and the
        // all-on default is that something — but remember that it is a guess, so no later
        // toggle merges a muted kind away against it.
        _notificationPreferencesRead = _notificationSettingsStore.TryLoad(out _notificationPreferences);
        _trayIcon.SetNotificationPreferences(_notificationPreferences);
        _viewModeSettingsStore = new ViewModeSettingsStore();
        _viewMode = _viewModeSettingsStore.Load();
        _displayBasisSettingsStore = new DisplayBasisSettingsStore();
        _displayBasis = _displayBasisSettingsStore.Load();
        _statusTargetSettingsStore = new StatusTargetSettingsStore();
        // An older build stored one window ("Codex:weekly"); the tray now follows a whole tool.
        _statusTarget = StatusTargetMatcher.ToolPart(_statusTargetSettingsStore.Load());
        _sparklineSettingsStore = new SparklineSettingsStore();
        _showSparkline = _sparklineSettingsStore.Load();
        _paceModelSettingsStore = new WeeklyPaceModelSettingsStore();
        _paceModel = _paceModelSettingsStore.Load();
        _apiCostSettingsStore = new ApiCostSettingsStore();
        _showApiCost = _apiCostSettingsStore.Load();
        _autoUpdateSettingsStore = new AutoUpdateSettingsStore();
        _autoUpdate = _autoUpdateSettingsStore.Load();
        var globalSettings = new GlobalSettingsViewModel(
            _notificationPreferences, _startupService.IsEnabled(), _viewMode, _displayBasis, _showSparkline,
            _paceModel, _showApiCost, _statusTarget, _autoUpdate, _toolRegistry.DisplayName);
        globalSettings.NotificationKindToggleRequested += OnNotificationKindToggled;
        globalSettings.StartOnBootToggleRequested += OnGlobalStartOnBootToggled;
        globalSettings.ViewModeChangeRequested += OnGlobalViewModeChanged;
        globalSettings.DisplayBasisChangeRequested += OnGlobalDisplayBasisChanged;
        globalSettings.StatusTargetChangeRequested += OnGlobalStatusTargetChanged;
        globalSettings.SparklineToggleRequested += OnGlobalSparklineToggled;
        globalSettings.PaceModelChangeRequested += OnGlobalPaceModelChanged;
        globalSettings.ApiCostToggleRequested += OnGlobalApiCostToggled;
        globalSettings.AutoUpdateToggleRequested += OnGlobalAutoUpdateToggled;
        globalSettings.LanguageChangeRequested += OnGlobalLanguageChanged;

        _updateService = new UpdateService();
        _settingsViewModel = new SettingsViewModel(_toolRegistry, _authentication, _updateService,
            globalSettings, _autoUpdateSettingsStore, key => _accountConnections.GetValueOrDefault(key)?.Authentication);
        _settingsViewModel.AuthenticationSucceeded += OnAuthenticationSucceeded;
        _settingsViewModel.SettingsWriteCompleted += (_, saved) => ReportSettingsWrite(saved);
        _settingsViewModel.Update.ExitRequested += OnUpdateExitRequested;
        _popover.BindSettingsViewModel(_settingsViewModel);
        _ = _settingsViewModel.RefreshAsync();
        // Check GitHub Releases once per launch and install a newer release on the spot. The
        // relaunches that follow an update or a language switch (and the demo switches) only
        // check: the installer relaunches with --updated, so skipping there keeps a release
        // that fails to bump its version from reinstalling itself in a loop.
        _ = Task.Run(_updateService.CleanDownloads);
        var launchArgs = Environment.GetCommandLineArgs();
        var autoUpdate = _autoUpdate && !launchArgs.Any(arg => AutoUpdateSkipFlags.Contains(arg, StringComparer.OrdinalIgnoreCase));
        _ = _settingsViewModel.Update.CheckInBackgroundAsync(installIfAvailable: autoUpdate);

        // History is additive analytics beside the last-known cache: live readings are
        // appended so trend/ETA features have data; a broken history DB never blocks startup.
        _historyStore = new UsageHistoryStore();
        _viewModel = new UsageViewModel(_toolRegistry, _historyStore, AllEnabledToolsSignedOut,
            signInFor: key => _settingsViewModel?.Authentication.FirstOrDefault(card => card.Key == key));
        var historyStore = _historyStore;
        var historyDispatcher = DispatcherQueue.GetForCurrentThread();
        historyStore.Ready += (_, _) => historyDispatcher.TryEnqueue(() =>
        {
            if (_historyStore != historyStore) return;
            _viewModel?.ReapplyCachedUsage();
            _popover?.RefreshUsageLayout();
        });
        _ = Task.Run(historyStore.Warm);
        _viewModel.SetViewMode(_viewMode);
        _viewModel.SetDisplayBasis(_displayBasis);
        _viewModel.SetStatusTarget(_statusTarget);
        _viewModel.SetShowSparkline(_showSparkline);
        _viewModel.SetPaceModel(_paceModel);
        _viewModel.RefreshRequested += OnManualRefreshRequested;

        // API-equivalent cost from the CLIs' local session logs. Scanned only while the
        // option is on, and only for tools that are registered and shown; results land on
        // the cards through the view model, never in the usage cache or history.
        _apiCostService = new ApiCostService(
            new ApiCostScanner(
                Path.Combine(AppSettingsFile.DefaultDirectory, "api-cost-ledger.json"),
                ApiCostScanner.DefaultSources(ToolCatalog.ClaudeCode.DisplayName, ToolCatalog.Codex.DisplayName, ToolCatalog.Antigravity.DisplayName)),
            DispatcherQueue.GetForCurrentThread(),
            () => ToolCatalog.All.Where(d => _toolRegistry.IsActive(d.Kind)).Select(d => d.DisplayName).ToHashSet(StringComparer.Ordinal));
        _apiCostService.Updated += (_, estimates) => _viewModel?.SetApiCosts(estimates);
        _apiCostService.SetEnabled(_showApiCost);
        // The scanned set follows registration and visibility; a change rescans at once.
        _toolRegistry.Changed += (_, _) => _apiCostService?.RequestScan(force: true);
        _toolRegistry.VisibilityChanged += (_, _) => _apiCostService?.RequestScan(force: true);
        _popover.BindViewModel(_viewModel);

        _coordinator = new UsageCoordinator(
            usageService, DispatcherQueue.GetForCurrentThread(), new UsageCacheStore(), _historyStore,
            readAdaptiveSignals: () => new AdaptiveRefreshSignals(
                Windows.System.Power.PowerManager.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On,
                _sessionLocked));
        _notificationService = new UsageNotificationService(_toolRegistry.DisplayName);
        _notificationService.SetPreferences(_notificationPreferences);
        foreach (var kind in _toolRegistry.Enabled)
            foreach (var key in _toolRegistry.AccountKeysFor(kind))
                _notificationService.SetToolHidden(key, _toolRegistry.IsHidden(kind));
        _toolRegistry.VisibilityChanged += OnToolVisibilityChanged;
        _coordinator.Updated += OnUsageUpdated;
        // These arrive on the UI thread; the started/completed pair drives the small
        // per-card refresh-in-progress bar in the popover header.
        _refreshIndicatorTimer.Tick += (_, _) =>
        {
            if (_viewModel?.ExpireRefreshIndicators() != true) _refreshIndicatorTimer.Stop();
        };
        _coordinator.RefreshStarted += OnRefreshStarted;
        _coordinator.RefreshCompleted += OnRefreshCompleted;
        _coordinator.AuthenticationRequired += OnAuthenticationRequired;
        _coordinator.AuthenticationRecovered += OnAuthenticationRecovered;
        _coordinator.AccountAuthenticationChanged += (_, outcome) =>
        {
            if (!_toolRegistry.IsRegistered(outcome.Key) || !_accountConnections.TryGetValue(outcome.Key, out var account))
                return;
            if (outcome.Accepted) account.Authentication.ReportCredentialsAccepted();
            else account.Authentication.ReportInvalidCredentials();
        };
        // Adding/removing a service re-fetches immediately so its card appears/disappears.
        _toolRegistry.Changed += OnToolRegistryChanged;

        // A confirmed popover open triggers a (debounced) forced refresh. Routing it
        // through Opened — not the click — keeps the toggle guard and the refresh
        // debounce from interfering: a click that closes the popover never refreshes.
        _popover.Opened += OnPopoverOpened;

        _coordinator.Start();
        _statusHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _statusService = new ProviderStatusService(_statusHttpClient, _toolRegistry.IsActive);
        var statusDispatcher = DispatcherQueue.GetForCurrentThread();
        _statusService.Updated += (_, statuses) => statusDispatcher.TryEnqueue(() =>
        {
            if (_statusService is null) return;
            _viewModel?.ApplyServiceStatuses(statuses);
            UpdateTrayTooltip();
            _popover?.RefreshUsageLayout();
        });
        _statusService.Start();
        // Waking from sleep or unlocking the session can land anywhere in the providers'
        // cadences, so the popover would otherwise show data as stale as the longest
        // interval. One forced (debounced) refresh brings every card current on wake.
        SystemEventsSubscription.RunWithoutSynchronizationContext(() =>
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
        });
        // Unpackaged WinUI launches do not reliably copy ordinary EXE arguments into
        // LaunchActivatedEventArgs.Arguments. Read the actual process command line so
        // the developer visual-QA switches work when launched from PowerShell/Explorer.
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Contains("--notification-demo", StringComparer.OrdinalIgnoreCase))
        {
            _notificationService.ShowDemoSequence();
        }

        // Post-update relaunch (--updated, passed by the silent installer) and the
        // language-switch relaunch (--language-changed) both open the window once.
        // Otherwise the app would relaunch straight to the tray and the user couldn't
        // tell the update/new language had applied.
        // --popover-demo is the visual-QA counterpart of --notification-demo: it opens the
        // popover immediately (beside the normal tray instance) so a build can be eyeballed
        // or screenshotted without clicking the tray icon.
        var popoverDemo = commandLine.Contains("--popover-demo", StringComparer.OrdinalIgnoreCase);
        _popover.SuppressLightDismiss = popoverDemo;
        if (commandLine.Contains("--updated", StringComparer.OrdinalIgnoreCase)
            || commandLine.Contains("--language-changed", StringComparer.OrdinalIgnoreCase)
            || popoverDemo)
        {
            _popover.Show();
        }
    }

    /// <summary>
    /// True only when every registered tool's credential state is known-Missing — the
    /// usage view uses this to show a "sign in from Settings" call to action instead of
    /// dead "no data" cards. Any other state (signed in, invalid/expired, login running)
    /// suppresses the claim, so the CTA never shows over an account that is actually
    /// signed in. Antigravity has no Gauge-readable credential at all — its auth provider
    /// idles in Missing even when the IDE is fully signed in — so its presence suppresses
    /// the claim too rather than counting as signed out.
    /// </summary>
    private bool AllEnabledToolsSignedOut()
    {
        if (_toolRegistry is null || _authentication is null)
        {
            return false;
        }
        var enabled = _toolRegistry.Enabled.Where(_toolRegistry.IsActive).ToList();
        return enabled.Count > 0 && enabled.All(kind =>
            (kind == ToolKind.GitHubCopilot && _toolRegistry.TracksNamedCopilotAccounts)
            || (kind != ToolKind.Antigravity
            && _authentication.TryGetValue(kind, out var provider)
            && provider.State.Status == AuthenticationStatus.Missing))
            && _accountConnections.Where(pair => _toolRegistry.IsActive(pair.Key))
                .All(pair => pair.Value.Authentication.State.Status == AuthenticationStatus.Missing);
    }

    private void OnRefreshStarted(object? sender, IReadOnlyList<string> toolNames)
    {
        _viewModel?.SetRefreshing(toolNames);
        _refreshIndicatorTimer.Start();
    }

    private void OnRefreshCompleted(object? sender, IReadOnlyList<string> toolNames)
        => _viewModel?.ClearRefreshing(toolNames);

    private void OnUsageUpdated(object? sender, UsageState state)
    {
        // Coordinator marshals this to the UI thread.
        if (_toolRegistry is { } registry)
            state = state with { Tools = state.Tools.Where(tool => registry.IsRegistered(tool.ToolName)).ToList() };
        _notificationService?.Process(state);
        _viewModel?.Apply(state);
        // Feed the same snapshots to the settings cards so each shows its plan label.
        _settingsViewModel?.ApplyUsage(state);
        _popover?.RefreshUsageLayout();
        if (_viewModel is not null)
        {
            UpdateTrayTooltip();
            // Recolor the classic gauge by the highest usage ratio, or draw the chosen tool's ring.
            _trayIcon?.UpdateUsageLevel(_viewModel.StatusUsageRatio);
            _trayIcon?.UpdateStatusRing(_viewModel.StatusRing, _displayBasis);
        }
        var visibleTools = state.Tools
            .Where(t => t.HasData && (_toolRegistry is null || _toolRegistry.IsActive(t.ToolName)))
            .ToList();
        _settingsViewModel?.Global.UpdateStatusTargetOptions(visibleTools, _statusTarget);
    }

    private async void OnPopoverOpened(object? sender, EventArgs e)
    {
        // Debounced inside the service, and a no-op while the option is off.
        _apiCostService?.RequestScan();
        if (_coordinator is not null)
        {
            await _coordinator.RefreshAsync(RefreshReason.PopoverOpened);
        }
    }

    private void UpdateTrayTooltip()
    {
        if (_viewModel is { } vm)
            _trayIcon?.UpdateToolTip(vm.TrayTooltipSummary, vm.LastUpdatedAt, vm.TrayStatusSummary);
    }

    private async void OnToolVisibilityChanged(object? sender, ToolKind kind)
    {
        if (_toolRegistry is null) return;
        var hidden = _toolRegistry.IsHidden(kind);
        foreach (var key in _toolRegistry.AccountKeysFor(kind))
            _notificationService?.SetToolHidden(key, hidden);
        _coordinator?.ReemitState();
        // A removal clears the hidden flag too; Changed drives that re-fetch, not this path.
        if (!hidden && _toolRegistry.IsEnabled(kind) && _coordinator is { } coordinator)
            await coordinator.RefreshAsync(RefreshReason.ToolsChanged);
    }

    private async void OnToolRegistryChanged(object? sender, EventArgs e)
    {
        if (_statusService is { } statusService) _ = statusService.RefreshAsync();
        if (_coordinator is not null)
        {
            await _coordinator.RefreshAsync(RefreshReason.ToolsChanged);
        }
    }

    private async void OnManualRefreshRequested(object? sender, EventArgs e)
    {
        if (_coordinator is not null)
        {
            await _coordinator.RefreshAsync(RefreshReason.Manual);
        }
    }

    private async void OnAuthenticationSucceeded(object? sender, string key)
    {
        if (_coordinator is not null)
        {
            await _coordinator.RefreshAsync(RefreshReason.AuthenticationChanged, key);
        }
    }

    private void OnSettingsOpened(object? sender, EventArgs e)
    {
        if (_settingsViewModel is null) return;

        // The notice speaks for one specific thing that just happened, so a fresh visit
        // starts without it; whatever is true this time puts it straight back.
        _settingsViewModel.Global.SettingsNotice = null;

        RecoverSettingsFileIfNeeded();

        // Reflect any state changed while the panel was closed — the tray menu can flip both
        // start-on-boot and the notification kinds — before showing the toggles.
        var startOnBoot = _startupService?.IsEnabled() ?? false;
        if (_notificationSettingsStore is { } store && store.TryLoad(out var notifications))
        {
            // The kind switches ARE the notification gate now, so the live service is armed
            // from the same values they display; neither can claim what the other isn't doing.
            _notificationPreferences = notifications;
            _notificationPreferencesRead = true;
            _notificationService?.SetPreferences(notifications);
            _settingsViewModel.Global.SyncFromSystem(notifications, startOnBoot);
        }
        else
        {
            // Preferences unreadable: adopting the all-enabled default here would show two
            // "on" switches and un-mute the service for a user who muted it. Leave both as
            // they are and only re-sync the setting we could actually read.
            _settingsViewModel.Global.SetStartOnBoot(startOnBoot);
        }
        _ = _settingsViewModel.RefreshAsync();
    }

    /// <summary>
    /// The settings card and the tray menu show the same two notification-kind switches, so
    /// both raise this one intent event. Preferences live in settings.json; the change is a
    /// read-modify-write through the store (so a toggle flipped on one surface never
    /// clobbers the other's key), and the persisted result is then pushed back to BOTH
    /// surfaces — the originating one included, since it only flipped itself optimistically.
    /// </summary>
    private void OnNotificationKindToggled(object? sender, (UsageNotificationKind Kind, bool Enabled) change)
    {
        if (_notificationSettingsStore is null)
        {
            return;
        }
        // This toggle merges: flipping one kind keeps whatever the other kind is, so it
        // needs a base that is genuinely the user's. If startup could not read the file the
        // base is only the all-on default, and merging onto it would persist the OTHER kind
        // as on — un-muting someone who muted. Retry the read once here (the failure may
        // have been transient) and, failing that, change nothing: put both surfaces back to
        // what they were showing. Only the settings panel otherwise repairs this, and the
        // tray menu carries the same two switches without going through it.
        if (!_notificationPreferencesRead)
        {
            _notificationPreferencesRead = _notificationSettingsStore.TryLoad(out _notificationPreferences);
        }
        if (!_notificationPreferencesRead)
        {
            ReportSettingsWrite(false);
            _trayIcon?.SetNotificationPreferences(_notificationPreferences);
            _settingsViewModel?.Global.SyncNotifications(_notificationPreferences);
            return;
        }

        // A toggle that never reached disk must revert on both surfaces rather than lying,
        // so the write's own result decides. The value it reverts to is the one we already
        // know is persisted, NOT a fresh read: an unreadable settings.json is
        // indistinguishable from an absent one, and absent means "every alert on", so a
        // read error would look like a user who wants toasts and un-mute the service. A
        // missing registry Run value genuinely means "off", which is why start-on-boot can
        // confirm by re-reading and this cannot.
        var desired = _notificationPreferences.With(change.Kind, change.Enabled);
        var applied = ReportSettingsWrite(_notificationSettingsStore.TrySave(desired))
            ? desired
            : _notificationPreferences;
        _notificationPreferences = applied;
        _notificationService?.SetPreferences(applied);
        _trayIcon?.SetNotificationPreferences(applied);
        _settingsViewModel?.Global.SyncNotifications(applied);
    }

    /// <summary>
    /// Replaces settings.json when it has stopped being readable, which is otherwise a dead
    /// end: every write is refused and goes on being refused, so nothing the user changes
    /// would survive a restart. Done here rather than from inside the write path because
    /// this is where the user is looking at their settings — the one moment the app can both
    /// replace the file and say that it did.
    ///
    /// The replacement is seeded with what this process still holds so the reset costs as
    /// little as possible, and the parts App does not own are written back by the services
    /// that do. That is not housekeeping: a blank document reads as every default, and the
    /// notification kinds default to ON, so leaving it blank would un-mute a user who muted.
    /// The one preference deliberately left out is any that was never read successfully —
    /// there is nothing to carry over, only a guess.
    /// </summary>
    private void RecoverSettingsFileIfNeeded()
    {
        if (_settingsViewModel is null) return;

        var recovered = AppSettingsFile.TryRecoverCorrupt(
            AppSettingsFile.DefaultDirectory,
            dto =>
            {
                dto.Language = Loc.Current.ToCode();
                dto.ViewMode = _viewMode == UsageViewMode.Gauge ? "gauge" : "bar";
                dto.DisplayBasis = _displayBasis == UsageDisplayBasis.Remaining ? "remaining" : "used";
                dto.StatusTarget = _statusTarget;
                dto.ShowSparkline = _showSparkline;
                dto.WeeklyPaceModel = WeeklyPaceModelSettingsStore.Serialize(_paceModel);
                dto.ShowApiCost = _showApiCost;
                dto.AutoUpdate = _autoUpdate;
                if (_notificationPreferencesRead)
                {
                    dto.NotificationsEnabled = _notificationPreferences.Enabled;
                    dto.NotifyThresholds = _notificationPreferences.Thresholds;
                    dto.NotifyResets = _notificationPreferences.Resets;
                }
            },
            out var sidecar);
        if (!recovered)
        {
            return;
        }

        // Owned elsewhere, so written by their owners rather than duplicated above: the
        // registry knows the tools and their visibility, and the tray guard is the only
        // holder of the foreground-lock baseline once it has been captured.
        _toolRegistry?.Repersist();
        _trayIcon?.RepersistForegroundLockBaseline();
        _settingsViewModel.Global.SettingsNotice = Loc.Format("Settings_FileReset", sidecar);
    }

    /// <summary>
    /// Records whether a settings.json write reached disk and returns that same result, so
    /// every apply path can wrap its save in one call. The refusals below are otherwise
    /// mute — the switch just snaps back — and a control that moves on its own with no
    /// explanation reads as a bug rather than as the disk saying no. One shared row speaks
    /// for all of them: the cause is always the same file, and a successful write clears it.
    /// </summary>
    private bool ReportSettingsWrite(bool saved)
    {
        if (_settingsViewModel is { } settings)
        {
            settings.Global.SettingsNotice = saved ? null : Loc.Get("Settings_SaveFailed");
        }
        return saved;
    }

    private void OnGlobalDisplayBasisChanged(object? sender, UsageDisplayBasis basis)
    {
        // The dropdown already moved itself; a write that settings.json refused must move it
        // back rather than leave the screen showing a basis the next launch would not honour.
        if (!ReportSettingsWrite(_displayBasisSettingsStore?.TrySave(basis) == true))
        {
            _settingsViewModel?.Global.SetDisplayBasis(_displayBasis);
            return;
        }
        _displayBasis = basis;
        // Rows re-derive their percent in place; the card height is unchanged, so no
        // re-measure is needed.
        _viewModel?.SetDisplayBasis(basis);
        // The tray ring's arcs fill by the same basis as the bars.
        _trayIcon?.UpdateStatusRing(_viewModel?.StatusRing, basis);
    }

    private void OnGlobalStatusTargetChanged(object? sender, string target)
    {
        if (!ReportSettingsWrite(_statusTargetSettingsStore?.TrySave(target) == true))
        {
            _settingsViewModel?.Global.SetStatusTarget(_statusTarget);
            return;
        }
        _statusTarget = target ?? string.Empty;
        _viewModel?.SetStatusTarget(_statusTarget);
        if (_viewModel is not null)
        {
            UpdateTrayTooltip();
            _trayIcon?.UpdateUsageLevel(_viewModel.StatusUsageRatio);
            _trayIcon?.UpdateStatusRing(_viewModel.StatusRing, _displayBasis);
        }
    }

    private void OnGlobalSparklineToggled(object? sender, bool show)
    {
        if (!ReportSettingsWrite(_sparklineSettingsStore?.TrySave(show) == true))
        {
            _settingsViewModel?.Global.SetShowSparkline(_showSparkline);
            return;
        }
        _showSparkline = show;
        // The sparkline sits inside the existing primary row, so hiding it changes no
        // card height and no re-measure is needed.
        _viewModel?.SetShowSparkline(show);
    }

    private void OnGlobalAutoUpdateToggled(object? sender, bool enabled)
    {
        if (!ReportSettingsWrite(_autoUpdateSettingsStore?.TrySave(enabled) == true))
        {
            _settingsViewModel?.Global.SetAutoUpdate(_autoUpdate);
            return;
        }
        _autoUpdate = enabled;
        // Turning it on applies at once instead of waiting for the next launch.
        if (enabled && _settingsViewModel is not null)
        {
            _ = _settingsViewModel.Update.CheckInBackgroundAsync(installIfAvailable: true);
        }
    }

    private void OnGlobalApiCostToggled(object? sender, bool show)
    {
        if (!ReportSettingsWrite(_apiCostSettingsStore?.TrySave(show) == true))
        {
            _settingsViewModel?.Global.SetShowApiCost(_showApiCost);
            return;
        }
        _showApiCost = show;
        // Off clears the chips at once — no stale number lingers while nothing is read;
        // on scans immediately and the chips appear when the first result lands. The chip
        // shares the header line, so neither direction needs a re-measure.
        if (!show) _viewModel?.SetApiCosts([]);
        _apiCostService?.SetEnabled(show);
    }

    private void OnGlobalPaceModelChanged(object? sender, WeeklyPaceModel model)
    {
        if (!ReportSettingsWrite(_paceModelSettingsStore?.TrySave(model) == true))
        {
            _settingsViewModel?.Global.SetPaceModel(_paceModel);
            return;
        }
        _paceModel = model;
        // Rows re-derive their pace caption in place from the last reported window; the
        // caption occupies the same line either way, so no re-measure is needed.
        _viewModel?.SetPaceModel(model);
    }

    private void OnGlobalViewModeChanged(object? sender, UsageViewMode mode)
    {
        if (!ReportSettingsWrite(_viewModeSettingsStore?.TrySave(mode) == true))
        {
            _settingsViewModel?.Global.SetViewMode(_viewMode);
            return;
        }
        _viewMode = mode;
        _viewModel?.SetViewMode(mode);
        // Bar and gauge cards differ in height; re-measure so the popover resizes to fit
        // (a no-op while the settings view is up — returning to usage re-measures anyway).
        _popover?.RefreshUsageLayout();
    }

    private void OnGlobalLanguageChanged(object? sender, AppLanguage language)
    {
        if (language == Loc.Current)
        {
            return;
        }
        // The UI language is fixed per process lifetime (XAML strings resolve at parse
        // time), so applying a new language means: persist the override, then restart.
        if (!ReportSettingsWrite(LanguageService.SaveOverride(language)))
        {
            // Keep the running app intact when the preference could not reach disk;
            // otherwise it would restart into the old language for no effect.
            _settingsViewModel?.Global.SetLanguage(Loc.Current);
            return;
        }
        DisposePipeline();
        // AppInstance.Restart terminates this process and relaunches it with the given
        // arguments — after termination, so the single-instance key is free when the new
        // instance registers. It returns only on failure; the pipeline is already torn
        // down then, so exit — the persisted language applies on the next manual launch.
        var reason = Microsoft.Windows.AppLifecycle.AppInstance.Restart("--language-changed");
        DiagnosticsLog.Write("app", $"Language restart failed: {reason}");
        Exit();
    }

    private void OnGlobalStartOnBootToggled(object? sender, bool enabled)
    {
        // Apply, sync the tray checkmark, and reconcile the toggle if the write failed.
        var actual = _startupService?.SetEnabled(enabled) ?? false;
        _trayIcon?.SetStartOnBootChecked(actual);
        if (actual != enabled) _settingsViewModel?.Global.SetStartOnBoot(actual);
    }

    private void OnAuthenticationRequired(object? sender, ToolKind tool)
    {
        if (_authentication?.TryGetValue(tool, out var provider) == true)
        {
            provider.ReportInvalidCredentials();
        }
    }

    private void OnAuthenticationRecovered(object? sender, ToolKind tool)
    {
        if (_authentication?.TryGetValue(tool, out var provider) == true)
        {
            provider.ReportCredentialsAccepted();
        }
    }

    private void OnTrayLeftClicked(object? sender, EventArgs e)
    {
        // The toggle guard inside PopoverWindow turns a click-while-open into a close.
        _popover?.Toggle();
    }

    private void OnTrayStartOnBootToggled(object? sender, bool enabled)
    {
        // Apply, then sync the menu checkmark to the actual registry state (so a
        // failed write reverts the check instead of lying), and keep the settings
        // toggle in step with the change made from the tray.
        var actual = _startupService?.SetEnabled(enabled) ?? false;
        _trayIcon?.SetStartOnBootChecked(actual);
        _settingsViewModel?.Global.SetStartOnBoot(actual);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            RefreshAfterWake();
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) _sessionLocked = true;
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _sessionLocked = false;
            RefreshAfterWake();
        }
    }

    private async void RefreshAfterWake()
    {
        // The network stack often needs a moment after resume; refreshing instantly would
        // just fail and wait out each provider's full interval. The short delay also lets
        // a resume-then-unlock sequence collapse into one fetch via the 10s debounce.
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (_coordinator is { } coordinator)
        {
            await coordinator.RefreshAsync(RefreshReason.SystemResumed);
        }
    }

    private static readonly string[] AutoUpdateSkipFlags =
        ["--updated", "--language-changed", "--popover-demo", "--notification-demo"];

    private void OnTrayExitRequested(object? sender, EventArgs e) => ShutdownAndExit();

    // The installer has launched; exit so it can replace the locked files and
    // relaunch Gauge.
    private void OnUpdateExitRequested(object? sender, EventArgs e) => ShutdownAndExit();

    private void ShutdownAndExit()
    {
        DisposePipeline();
        Exit();
    }

    /// <summary>
    /// Tears down the data pipeline and tray surface: stop the timer and cancel any
    /// in-flight usage calls first, then remove the tray icon (which also restores the
    /// foreground-lock setting and unsubscribes the theme listener). Shared by the normal
    /// exit and the language-switch restart.
    /// </summary>
    private void DisposePipeline()
    {
        // SystemEvents handlers are static-rooted; unhooking prevents a leak-style hold
        // on this App instance during the teardown window.
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _refreshIndicatorTimer.Stop();
        _coordinator?.Dispose();
        _apiCostService?.Dispose();
        _coordinator = null;
        _statusService?.Dispose();
        _statusService = null;
        _statusHttpClient?.Dispose();
        _statusHttpClient = null;
        // The coordinator is cancelled and its loop drained, but a refresh begun from a UI
        // handler can still be unwinding (its continuations queue behind this UI thread).
        // Tear down any delegate engine Gauge launched, along with its sidecar tree; the
        // host serializes against an in-flight read with its own gate.
        _antigravityProvider?.Dispose();
        _antigravityProvider = null;
        _notificationService?.Dispose();
        _notificationService = null;
        _historyStore?.Dispose();
        _historyStore = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _httpClient?.Dispose();
        _httpClient = null;
    }
}
