using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gauge.Localization;
using Gauge.Models;
using Gauge.Services;

namespace Gauge.ViewModels;

/// <summary>
/// UI-facing view model for the popover. The coordinator pushes a
/// <see cref="UsageState"/> via <see cref="Apply"/> (on the UI thread). Each tool gets
/// one card showing all of its currently reported windows at once. The tray
/// tooltip is built from <see cref="TrayTooltipSummary"/>.
/// </summary>
public sealed partial class UsageViewModel : ObservableObject
{
    /// <summary>Source of the display order, shared with the settings screen so a reorder on
    /// either surface shows on the other. Optional so tests can construct the VM standalone
    /// (cards then keep the order the coordinator supplies).</summary>
    private readonly ToolRegistry? _registry;
    private readonly IUsageHistorySource? _history;
    public static readonly TimeSpan RefreshIndicatorLimit = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _time;
    private readonly Dictionary<string, long> _refreshStarts = new();
    private IReadOnlyList<ProviderStatus> _serviceStatuses = Array.Empty<ProviderStatus>();

    public string TrayStatusSummary => string.Join(" · ", _serviceStatuses
        .Where(s => (_registry is null || _registry.IsActive(s.Tool)) && ProviderStatusText.IsVisible(s))
        .Select(s => (Status: s, Descriptor: ToolCatalog.For(s.Tool)))
        .Select(item => $"{item.Descriptor.StatusProviderName ?? item.Descriptor.DisplayName} {ProviderStatusText.Label(item.Status)}"));

    public void ApplyServiceStatuses(IReadOnlyList<ProviderStatus> statuses)
    {
        if (_serviceStatuses.SequenceEqual(statuses)) return;
        _serviceStatuses = statuses;
        Apply(_lastState);
    }
    /// <summary>Returns true when every registered tool's credential state is known-Missing
    /// (nobody signed in). Optional so tests and older call sites can omit it; without it
    /// the empty state never claims "no tools are signed in".</summary>
    private readonly Func<bool>? _allToolsSignedOut;

    /// <summary>Finds the settings sign-in for a card's tool name or account key.</summary>
    private readonly Func<string, AuthenticationCardViewModel?>? _signInFor;

    public UsageViewModel(
        ToolRegistry? registry = null,
        IUsageHistorySource? history = null,
        Func<bool>? allToolsSignedOut = null,
        TimeProvider? time = null,
        Func<string, AuthenticationCardViewModel?>? signInFor = null)
    {
        _time = time ?? TimeProvider.System;
        _registry = registry;
        _history = history;
        _allToolsSignedOut = allToolsSignedOut;
        _signInFor = signInFor;
        // A reorder elsewhere (the settings screen) re-sorts the cards in place — no re-fetch.
        if (_registry is not null)
        {
            _registry.OrderChanged += (_, _) => ResortCards();
        }
        LastUpdatedText = Loc.Get("LastUpdated_Never");
        TrayTooltipSummary = "AgentGauge";
        EmptyMessage = Loc.Get("Loading");
        IsEmpty = true;
        RefreshCommand = new RelayCommand(() => RefreshRequested?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>
    /// Persists a new card order after a drag on the main screen. Maps each card's tool name
    /// back to its <see cref="ToolKind"/> and hands it to the registry, so accounts for
    /// the same tool move together and the settings screen follows the shared order.
    /// </summary>
    public void MoveTool(int from, int to)
    {
        if (_registry is null)
        {
            return;
        }
        _registry.MoveVisibleTool(Cards.Select(card => StatusTargetMatcher.Descriptor(card.ToolName)?.Kind), from, to);
    }

    /// <summary>Reorders the existing cards in place to match the registry's display order,
    /// without rebuilding containers or re-fetching usage. Called when the order changes on
    /// another screen.</summary>
    public void ResortCards()
    {
        if (_registry is null)
        {
            return;
        }
        var ordered = Cards.OrderBy(card => OrderOf(card.ToolName))
            .ThenBy(card => card.ToolName.Contains(ToolAccount.KeySeparator)).ToList();
        for (var target = 0; target < ordered.Count; target++)
        {
            var current = Cards.IndexOf(ordered[target]);
            if (current != target) Cards.Move(current, target);
        }
    }

    /// <summary>The display-order position of a tool name, or <see cref="int.MaxValue"/> when
    /// it has no registry slot (no registry, or not registered) so it sorts to the end while
    /// preserving the coordinator's relative order via a stable sort.</summary>
    private int OrderOf(string toolName)
    {
        if (_registry is null)
        {
            return int.MaxValue;
        }
        var kind = StatusTargetMatcher.Descriptor(toolName)?.Kind;
        var enabled = _registry.Enabled;
        for (var i = 0; i < enabled.Count; i++)
        {
            if (enabled[i] == kind)
            {
                return i;
            }
        }
        return int.MaxValue;
    }

    /// <summary>One card per account, grouped by tool.</summary>
    public ObservableCollection<ToolCardViewModel> Cards { get; } = new();

    /// <summary>
    /// App-wide card layout (bar vs gauge). Owned here so newly added cards inherit it and
    /// <see cref="SetViewMode"/> can flip every card at once. Not bound directly by the UI —
    /// each card exposes its own bar/gauge visibility off this.
    /// </summary>
    public UsageViewMode ViewMode { get; private set; }

    /// <summary>Switches every card to the given layout (called from the settings dropdown).</summary>
    public void SetViewMode(UsageViewMode mode)
    {
        ViewMode = mode;
        foreach (var card in Cards)
        {
            card.ViewMode = mode;
        }
        OnPropertyChanged(nameof(CanShowDailyUsage));
    }

    [ObservableProperty]
    public partial bool ShowDailyUsage { get; set; }

    public bool CanShowDailyUsage => ViewMode == UsageViewMode.Bar
        && Cards.Any(card => card.Windows.Any(row => row.IsWeekly));

    partial void OnShowDailyUsageChanged(bool value)
    {
        foreach (var card in Cards) card.ShowDailyUsage = value;
    }

    /// <summary>
    /// App-wide percent basis (used vs remaining). Owned here for the same reason as
    /// <see cref="ViewMode"/>: new cards inherit it and <see cref="SetDisplayBasis"/> flips
    /// every card at once.
    /// </summary>
    public UsageDisplayBasis DisplayBasis { get; private set; }

    /// <summary>Switches every card's rows to the given basis (called from the settings dropdown).</summary>
    public void SetDisplayBasis(UsageDisplayBasis basis)
    {
        DisplayBasis = basis;
        foreach (var card in Cards)
        {
            card.DisplayBasis = basis;
        }
    }

    /// <summary>
    /// App-wide sparkline visibility for bar rows. Owned here like <see cref="DisplayBasis"/>:
    /// new cards inherit it and <see cref="SetShowSparkline"/> flips every card at once.
    /// </summary>
    public bool ShowSparkline { get; private set; } = true;

    /// <summary>Shows or hides the sparkline on every card's rows (called from the settings toggle).</summary>
    public void SetShowSparkline(bool show)
    {
        ShowSparkline = show;
        foreach (var card in Cards)
        {
            card.ShowSparkline = show;
        }
    }

    /// <summary>
    /// App-wide weekly pace model for the pace captions. Owned here like
    /// <see cref="DisplayBasis"/>: new cards inherit it and <see cref="SetPaceModel"/>
    /// re-derives every card's captions at once.
    /// </summary>
    public WeeklyPaceModel PaceModel { get; private set; } = WeeklyPaceModel.Uniform;

    /// <summary>Applies the pace model to every card's rows (called from the settings dropdown).</summary>
    public void SetPaceModel(WeeklyPaceModel model)
    {
        PaceModel = model;
        foreach (var card in Cards)
        {
            card.PaceModel = model;
        }
    }

    // Latest API-cost estimates by tool, kept so a card created after the scan (a tool
    // shown again, a first snapshot arriving) still gets its chip without a rescan.
    private readonly Dictionary<string, ApiCostEstimate> _apiCosts = new(StringComparer.Ordinal);

    /// <summary>
    /// Publishes a scan's estimates to the cards, or clears every chip when given none
    /// (the option was switched off).
    /// </summary>
    public void SetApiCosts(IReadOnlyList<ApiCostEstimate> estimates)
    {
        _apiCosts.Clear();
        foreach (var estimate in estimates)
        {
            _apiCosts[estimate.ToolName] = estimate;
        }
        foreach (var card in Cards)
        {
            card.ApplyApiCost(_apiCosts.GetValueOrDefault(card.ToolName));
        }
    }

    /// <summary>Re-runs the level-to-brush bindings on every card after a live theme
    /// change — the resolved brush is theme-dependent, which bindings can't observe.</summary>
    public void RefreshLevelBrushes()
    {
        foreach (var card in Cards)
        {
            card.RefreshLevelBrushes();
        }
    }

    /// <summary>Manual refresh button; the app routes this through the debounced coordinator.</summary>
    public IRelayCommand RefreshCommand { get; }

    /// <summary>Raised when the user clicks manual refresh.</summary>
    public event EventHandler? RefreshRequested;

    [ObservableProperty]
    public partial DateTimeOffset? LastUpdatedAt { get; set; }

    [ObservableProperty]
    public partial string LastUpdatedText { get; set; }

    [ObservableProperty]
    public partial string TrayTooltipSummary { get; set; }

    /// <summary>True when no tool has any window data (shows a guidance message).</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>User-facing message shown when <see cref="IsEmpty"/> is true.</summary>
    [ObservableProperty]
    public partial string EmptyMessage { get; set; }

    /// <summary>True when the empty state should offer an inline "Open Settings" button —
    /// any empty cause the user can act on from settings (sign-in missing or failed fetch).
    /// Never true while loading.</summary>
    [ObservableProperty]
    public partial bool IsSettingsCtaVisible { get; set; }

    /// <summary>
    /// Highest usage ratio (0–1) across every tool/window, used to pick the tray
    /// icon variant. 0 when there is no data. Not bound by the UI, so a plain property.
    /// </summary>
    public double HighestUsageRatio { get; private set; }

    /// <summary>Tool the status bar / tray icon follows, or empty for overall.</summary>
    public string StatusTarget { get; private set; } = string.Empty;

    /// <summary>
    /// Usage ratio (0–1) used to drive the classic tray gauge. Always the overall highest:
    /// a chosen tool is shown by <see cref="StatusRing"/> instead.
    /// </summary>
    public double StatusUsageRatio { get; private set; }

    /// <summary>
    /// The chosen tool's ring for the tray icon, or null when the target is overall or the
    /// tool has no record right now (the tray then shows the classic overall gauge).
    /// </summary>
    public StatusRingState? StatusRing { get; private set; }

    private IReadOnlyList<CachedUsage> _lastRecorded = [];
    private UsageState _lastState = UsageState.Empty;

    /// <summary>
    /// Sets the status bar / tray icon target and recalculates <see cref="StatusUsageRatio"/>.
    /// </summary>
    public void SetStatusTarget(string? target)
    {
        StatusTarget = StatusTargetMatcher.ToolPart(target);
        StatusUsageRatio = HighestUsageRatio;
        StatusRing = BuildStatusRing(_lastRecorded, StatusTarget);
        TrayTooltipSummary = BuildTrayTooltipSummary(_lastRecorded);
    }

    /// <summary>
    /// Marks the named tools' cards as having a refresh in flight (coordinator
    /// RefreshStarted). Cleared only by <see cref="ClearRefreshing"/> from the matching
    /// RefreshCompleted — NOT by <see cref="Apply"/>, because a debounced or
    /// gate-bypassed request re-emits the cached state mid-fetch and would hide the
    /// indicator while its fetch is still running. Names without a card (a tool that has
    /// never succeeded) are simply ignored.
    /// </summary>
    public void SetRefreshing(IReadOnlyCollection<string> toolNames)
        => MarkRefreshing(toolNames, refreshing: true);

    /// <summary>Concludes the in-flight indicator for the named tools' cards.</summary>
    public void ClearRefreshing(IReadOnlyCollection<string> toolNames)
        => MarkRefreshing(toolNames, refreshing: false);

    private void MarkRefreshing(IReadOnlyCollection<string> toolNames, bool refreshing)
    {
        foreach (var name in toolNames)
        {
            if (refreshing) _refreshStarts.TryAdd(name, _time.GetTimestamp());
            else _refreshStarts.Remove(name);
        }
        ExpireRefreshIndicators();
    }

    /// <summary>Updates card indicators and returns whether any in-flight refresh is still
    /// under the limit — counted from the starts, not the visible cards, so a hidden (or not
    /// yet recorded) tool keeps the expiry timer alive until its card could reappear.</summary>
    public bool ExpireRefreshIndicators()
    {
        foreach (var card in Cards)
            card.IsRefreshing = _refreshStarts.TryGetValue(card.ToolName, out var start) && IsUnexpired(start);
        return _refreshStarts.Values.Any(IsUnexpired);
    }

    private bool IsUnexpired(long start) => _time.GetElapsedTime(start) < RefreshIndicatorLimit;

    private bool IsVisible(string name) => _registry is null || _registry.IsActive(name);

    public void ReapplyCachedUsage() => Apply(_lastState);

    public void Apply(UsageState state)
    {
        _lastState = state;
        // The usage surface shows every tool Gauge has a record for — i.e. one that has
        // succeeded at least once (HasData), even if its snapshot is now stale or has no
        // windows (those render as a "no data" card). Tools that have never succeeded
        // appear only when a public incident gives their card something to show.
        // Order by the shared registry display order so the cards match the settings screen
        // (and reflect a drag-to-reorder done on either surface). OrderBy is stable, so tools
        // without a registry slot keep the coordinator's relative order at the end.
        var visible = state.Tools.Where(t => IsVisible(t.ToolName)).ToList();
        var recorded = visible.Where(t => t.HasData)
            .OrderBy(t => OrderOf(t.ToolName)).ThenBy(t => t.ToolName.Contains(ToolAccount.KeySeparator)).ToList();
        _lastRecorded = recorded;

        HighestUsageRatio = recorded
            .SelectMany(t => t.Snapshot!.Windows)
            .Select(w => w.UsedRatio)
            .DefaultIfEmpty(0)
            .Max();

        StatusUsageRatio = HighestUsageRatio;
        StatusRing = BuildStatusRing(recorded, StatusTarget);

        LastUpdatedAt = recorded.Where(t => t.Snapshot is { IsSignedOut: false } snapshot
            && (!t.IsRehydrated || snapshot.HasUsage || snapshot.Plan is not null
                || snapshot.ResetCredits is not null || snapshot.ResetCreditDeadlines is { Count: > 0 }))
            .Select(t => t.LastUpdatedAt).Max();
        LastUpdatedText = LastUpdatedAt is { } updated
            ? Loc.Format("LastUpdated_At", updated.ToLocalTime().ToString("HH:mm"))
            : Loc.Get("LastUpdated_Never");
        TrayTooltipSummary = BuildTrayTooltipSummary(recorded);
        // A fresh install with nothing signed in doesn't produce "no record" tools: the
        // providers report success with an empty snapshot, which would render one dead
        // "no data" card per default tool and no hint that signing in is the fix. When no
        // window exists anywhere and every registered tool's credentials are known-missing,
        // fold that into the empty state with an explicit sign-in call to action instead.
        var hasUsage = recorded.Any(t => t.Snapshot is { HasUsage: true });
        var signedOutEmpty = state.Tools.Count > 0 && !hasUsage
            && _allToolsSignedOut?.Invoke() == true;

        var incidentTools = _serviceStatuses.Where(s => s.CheckedAt is not null
            && s.Level is ProviderStatusLevel.Minor or ProviderStatusLevel.Major
                or ProviderStatusLevel.Critical or ProviderStatusLevel.Maintenance)
            .Select(s => s.Tool).ToHashSet();
        var displayed = signedOutEmpty
            ? recorded.Where(t => StatusTargetMatcher.Descriptor(t.ToolName) is { } descriptor
                && incidentTools.Contains(descriptor.Kind)).ToList()
            : recorded.ToList();
        foreach (var tool in incidentTools)
        {
            if (displayed.Any(t => StatusTargetMatcher.Descriptor(t.ToolName)?.Kind == tool)) continue;
            var key = (_registry?.AccountKeysFor(tool) ?? [ToolCatalog.For(tool).DisplayName]).FirstOrDefault(IsVisible);
            if (key is not null)
                displayed.Add(visible.FirstOrDefault(t => t.ToolName == key) ?? new CachedUsage { ToolName = key });
        }
        RefreshCards(displayed.OrderBy(t => OrderOf(t.ToolName))
            .ThenBy(t => t.ToolName.Contains(ToolAccount.KeySeparator)).ToList());
        foreach (var card in Cards)
            card.ApplyServiceStatus(_serviceStatuses.FirstOrDefault(s => StatusTargetMatcher.Descriptor(card.ToolName)?.Kind == s.Tool));
        OnPropertyChanged(nameof(CanShowDailyUsage));
        ExpireRefreshIndicators();

        IsEmpty = displayed.Count == 0;
        if (IsEmpty)
        {
            (EmptyMessage, IsSettingsCtaVisible) = _registry is not null && _registry.Enabled.Count > 0 && !_registry.Enabled.Any(_registry.IsActive)
                ? (Loc.Get("Empty_AllHidden"), true) : BuildEmptyState(state, signedOutEmpty);
        }
        else
        {
            IsSettingsCtaVisible = false;
        }
    }

    private static (string Message, bool ShowSettingsCta) BuildEmptyState(UsageState state, bool signedOutEmpty)
    {
        if (signedOutEmpty)
        {
            return (Loc.Get("Empty_NotSignedIn"), true);
        }

        if (state.Tools.Count == 0)
        {
            return (Loc.Get("Loading"), false);
        }

        // All providers errored with no cached value (network or expired login).
        if (state.Tools.All(t => t.LastRefreshFailed && t.Snapshot is null))
        {
            return (Loc.Get("Empty_FetchFailed"), true);
        }

        // Providers ran but returned nothing (e.g. tools not used yet).
        return (Loc.Get("Empty_NoHistory"), true);
    }

    private void RefreshCards(IReadOnlyList<CachedUsage> tools)
    {
        for (var i = Cards.Count - 1; i >= 0; i--)
        {
            if (!tools.Any(t => t.ToolName == Cards[i].ToolName))
            {
                Cards[i].SignIn = null;
                Cards.RemoveAt(i);
            }
        }

        // Add new tools / update existing in place (avoids container churn).
        foreach (var tool in tools)
        {
            var existing = Cards.FirstOrDefault(c => c.ToolName == tool.ToolName);
            if (existing is null)
            {
                var card = new ToolCardViewModel(tool, _history, _registry?.FindAccount(tool.ToolName)?.Label)
                {
                    ViewMode = ViewMode, DisplayBasis = DisplayBasis, ShowSparkline = ShowSparkline,
                    PaceModel = PaceModel,
                    ShowDailyUsage = ShowDailyUsage,
                };
                card.ApplyApiCost(_apiCosts.GetValueOrDefault(card.ToolName));
                existing = card;
                Cards.Add(card);
            }
            else
            {
                existing.Update(tool);
            }
            // Looked up on every pass: settings rebuilds its sign-in when an account is
            // re-registered, and a held reference would keep reporting the old one.
            existing.SignIn = _signInFor?.Invoke(tool.ToolName);
        }

        // Reorder cards in place to match the incoming (registry-ordered) sequence, so a
        // reorder done elsewhere is reflected here without rebuilding the containers.
        for (var target = 0; target < tools.Count; target++)
        {
            var name = tools[target].ToolName;
            var current = -1;
            for (var i = target; i < Cards.Count; i++)
            {
                if (Cards[i].ToolName == name)
                {
                    current = i;
                    break;
                }
            }
            if (current > target)
            {
                Cards.Move(current, target);
            }
        }
    }

    /// <summary>
    /// Characters the summary may use. The shell tooltip is length-limited (~127), and
    /// <see cref="TrayIconService.UpdateToolTip"/> adds the update time and any incident line
    /// around it, so the summary keeps to what is left.
    /// </summary>
    private const int TooltipSummaryBudget = 84;

    private string BuildTrayTooltipSummary(IReadOnlyList<CachedUsage> tools)
    {
        if (tools.Count == 0)
        {
            return "AgentGauge";
        }

        // One line per tool with the same two windows the ring shows ("Claude  5시간 32% ·
        // 주간 15%"); scoped extras stay out, as in the ring. A recorded tool with no windows
        // (stale/empty snapshot) reads "no data". With many tools the lines would not fit the
        // shell's limit, so they fall back to one highest percent per tool on a single line.
        var lines = new List<string>();
        var compact = new List<string>();
        foreach (var tool in tools)
        {
            var name = _registry?.DisplayName(tool.ToolName) ?? tool.ToolName;
            if (tool.Snapshot is { Windows.Count: > 0 } snapshot)
            {
                var (shortWindow, longWindow) = StatusRingSelection.Select(snapshot.Windows);
                var shown = new[] { shortWindow, longWindow }.OfType<UsageWindow>().ToList();
                if (shown.Count == 0) shown.Add(snapshot.Windows.MaxBy(w => w.UsedRatio)!);
                lines.Add($"{name}  {string.Join(" · ", shown.Select(w => $"{w.Label} {w.UsedRatio * 100:0}%"))}");
                compact.Add($"{name} {snapshot.Windows.Max(w => w.UsedRatio) * 100:0}%");
            }
            else if (tool.Snapshot?.AiCreditsUsed is { } credits)
            {
                var summary = $"{name}  {Loc.Format("Usage_AiCreditsUsed", credits)}";
                lines.Add(summary);
                compact.Add(summary);
            }
            else
            {
                lines.Add(Loc.Format("Tray_NoData", name));
                compact.Add(Loc.Format("Tray_NoData", name));
            }
        }

        var detailed = string.Join("\n", lines);
        return detailed.Length <= TooltipSummaryBudget ? detailed : string.Join(" · ", compact);
    }

    private static StatusRingState? BuildStatusRing(IReadOnlyList<CachedUsage> recorded, string target)
    {
        if (StatusTargetMatcher.IsOverall(target)) return MostUsedRing(recorded);
        // A tool that has never produced a snapshot is treated as unavailable by the
        // dropdown, so the icon follows the most-used tool instead.
        var tool = recorded.FirstOrDefault(t => t.Snapshot is not null && StatusTargetMatcher.ToolsMatch(t.ToolName, target));
        return (tool is null ? null : RingFor(tool)) ?? MostUsedRing(recorded);
    }

    private static StatusRingState? RingFor(CachedUsage tool)
    {
        if (tool.Snapshot is null || StatusTargetMatcher.Descriptor(tool.ToolName) is not { } descriptor) return null;
        var (shortWindow, longWindow) = StatusRingSelection.Select(tool.Snapshot.Windows);
        return new StatusRingState(descriptor.Kind, tool.ToolName, shortWindow, longWindow);
    }

    /// <summary>
    /// "Overall" follows whichever tool has used the most of its quota right now, judged by the
    /// same windows its ring draws. The first such tool wins a tie, so the icon does not flip
    /// between equal tools on every refresh. Null when no tool has a usable window, which is
    /// when the classic gauge is shown instead.
    /// </summary>
    private static StatusRingState? MostUsedRing(IReadOnlyList<CachedUsage> recorded) => recorded
        .Select(RingFor)
        .OfType<StatusRingState>()
        .Where(r => r.HighestUsedRatio is not null)
        .MaxBy(r => r.HighestUsedRatio);
}
