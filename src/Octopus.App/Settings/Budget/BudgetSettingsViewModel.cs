using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Budget;

public sealed partial class AgentBudgetLimitRow : ObservableObject
{
    private readonly Action<string, double?> _onChanged;
    private readonly bool _ready;

    public AgentBudgetLimitRow(string agentId, string displayName, double? dailyLimitUsd, Action<string, double?> onChanged)
    {
        AgentId = agentId;
        DisplayName = displayName;
        _onChanged = onChanged;
        LimitText = dailyLimitUsd is > 0 ? dailyLimitUsd.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";
        _ready = true;
    }

    public string AgentId { get; }
    public string DisplayName { get; }

    [ObservableProperty]
    public partial string LimitText { get; set; } = "";

    partial void OnLimitTextChanged(string value)
    {
        if (!_ready) return;
        if (string.IsNullOrWhiteSpace(value))
        {
            _onChanged(AgentId, null);
            return;
        }
        if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            _onChanged(AgentId, parsed);
        }
    }
}

/// <summary>A per-project daily cap row: a local project, or any extra key already stored in the settings.</summary>
public sealed partial class ProjectBudgetLimitRow : ObservableObject
{
    private readonly Action<string, double?> _onChanged;
    private readonly bool _ready;

    public ProjectBudgetLimitRow(string projectKey, string displayName, string? detail, double? dailyLimitUsd, Action<string, double?> onChanged)
    {
        ProjectKey = projectKey;
        DisplayName = displayName;
        Detail = detail;
        _onChanged = onChanged;
        LimitText = dailyLimitUsd is > 0 ? dailyLimitUsd.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";
        _ready = true;
    }

    /// <summary>The settings key: a project root path, another recorded directory, or the <c>"?"</c> bucket.</summary>
    public string ProjectKey { get; }
    public string DisplayName { get; }
    /// <summary>Shown under the name: the project's path (null for extra keys, which name themselves).</summary>
    public string? Detail { get; }

    [ObservableProperty]
    public partial string LimitText { get; set; } = "";

    /// <summary>Today's estimated spend under this key, as the guard reported it; null while nothing is recorded.</summary>
    [ObservableProperty]
    public partial string? TodayText { get; set; }

    partial void OnLimitTextChanged(string value)
    {
        if (!_ready) return;
        if (string.IsNullOrWhiteSpace(value))
        {
            _onChanged(ProjectKey, null);
            return;
        }
        if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            _onChanged(ProjectKey, parsed);
        }
    }
}

/// <summary>Settings → Usage Budget: configure hard daily/weekly/monthly spend limits, action, and temporary bypass.</summary>
public sealed partial class BudgetSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IUsageBudgetGuard _guard;
    private readonly IAgentCatalog _catalog;
    private readonly IProjectService? _projects;
    private readonly UiContext _ui = new();
    private readonly bool _ready;

    public BudgetSettingsViewModel(ISettingsStore settings, IUsageBudgetGuard guard, IAgentCatalog catalog, IProjectService? projects = null)
    {
        _settings = settings;
        _guard = guard;
        _catalog = catalog;
        _projects = projects;

        var cfg = settings.Current.UsageBudget;
        DailyLimitText = FormatLimit(cfg.DailyLimitUsd);
        WeeklyLimitText = FormatLimit(cfg.WeeklyLimitUsd);
        MonthlyLimitText = FormatLimit(cfg.MonthlyLimitUsd);
        FallbackModelId = cfg.FallbackModelId ?? "";
        SpikeMultiplierText = cfg.SingleTurnSpikeMultiplier > 0
            ? cfg.SingleTurnSpikeMultiplier.ToString("0.#", CultureInfo.InvariantCulture)
            : "0";
        _ready = true;

        Actions =
        [
            new(UsageBudgetActions.PauseAllAgents, PluginText.Get("暂停所有智能体", "Pause all agents")),
            new(UsageBudgetActions.PauseBackgroundOnly, PluginText.Get("仅暂停后台/委派智能体", "Pause background & delegated agents only")),
            new(UsageBudgetActions.FallbackModel, PluginText.Get("降级到指定便宜模型", "Downgrade to fallback model")),
            new(UsageBudgetActions.WarnOnly, PluginText.Get("仅显示熔断提醒（不阻止）", "Warn only (do not block)")),
        ];

        BuildAgentRows();
        BuildProjectRows();
        RefreshStatus(_guard.CurrentStatus);
        _guard.Changed += OnGuardChanged;
        _projects?.Changed += OnProjectsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    public IReadOnlyList<SelectOption> Actions { get; }
    public ObservableCollection<AgentBudgetLimitRow> AgentLimits { get; } = [];
    public ObservableCollection<ProjectBudgetLimitRow> ProjectLimits { get; } = [];

    public string PageTitle => PluginText.Get("用量预算与熔断", "Usage Budget & Circuit Breaker");
    public string PageSubtitle => PluginText.Get(
        "设定日 / 周 / 月硬预算上限，超限时自动暂停智能体或降级模型，防止无人值守循环失控。",
        "Set hard daily, weekly, or monthly spend caps to pause agents or downgrade models before runaway loops burn quota.");
    public string DisclaimerTitle => PluginText.Get("费用为公开价格估算", "Estimated spend, not an invoice");
    public string DisclaimerBody => PluginText.Get(
        "以下费用基于公开 API 定价和本地会话日志估算，仅用于防止用量失控，与实际订阅/账单可能存在差异。",
        "Spend figures are estimated from public API pricing and local session logs to prevent runaway usage, not official billing.");
    public string EnableHeader => PluginText.Get("启用硬预算熔断", "Enable hard budget guard");
    public string EnableHint => PluginText.Get("开启后，估算费用达到任一上限即触发设定动作。", "Enforces the configured action once estimated spend crosses any limit.");
    public string DailyHeader => PluginText.Get("每日预算上限 (USD)", "Daily limit (USD)");
    public string WeeklyHeader => PluginText.Get("每周预算上限 (USD)", "Weekly limit (USD)");
    public string MonthlyHeader => PluginText.Get("每月预算上限 (USD)", "Monthly limit (USD)");
    public string ActionHeader => PluginText.Get("到达上限时的动作", "Action when limit reached");
    public string FallbackModelHeader => PluginText.Get("降级目标模型", "Fallback model ID");
    public string FallbackModelPlaceholder => PluginText.Get("例如 claude-haiku-4-5 或 gpt-4.1-mini", "e.g. claude-haiku-4-5 or gpt-4.1-mini");
    public string SpikeHeader => PluginText.Get("单轮异常波动倍数", "Single-turn spike multiplier");
    public string SpikeHint => PluginText.Get("单轮 token 超过历史均值该倍数时发出上下文爆炸预警（0 关闭）。", "Warn when one turn exceeds this multiple of average tokens (0 disables).");
    public string PerAgentHeading => PluginText.Get("按智能体独立每日上限 (USD)", "Per-agent daily limits (USD)");
    public string PerProjectHeading => PluginText.Get("按项目独立每日上限 (USD)", "Per-project daily limits (USD)");
    public string BypassOnceLabel => PluginText.Get("本次放行 (1 次)", "Allow once");
    public string Bypass30MinLabel => PluginText.Get("临时解除 30 分钟", "Bypass for 30 min");
    public string ResetBypassLabel => PluginText.Get("恢复严格拦截", "Re-enable strict guard");
    public string ClearSpikeLabel => PluginText.Get("忽略预警", "Dismiss alert");

    [ObservableProperty] public partial string StatusBadgeText { get; private set; } = "";
    [ObservableProperty] public partial BadgeTone StatusBadgeTone { get; private set; } = BadgeTone.Success;
    [ObservableProperty] public partial string SpendSummaryText { get; private set; } = "";
    [ObservableProperty] public partial string ForecastText { get; private set; } = "";
    [ObservableProperty] public partial string TrippedReason { get; private set; } = "";
    [ObservableProperty] public partial bool IsTripped { get; private set; }
    [ObservableProperty] public partial bool IsBypassActive { get; private set; }
    [ObservableProperty] public partial string BypassDetailText { get; private set; } = "";
    [ObservableProperty] public partial string SpikeAlertText { get; private set; } = "";
    public bool HasSpikeAlert => SpikeAlertText.Length > 0;
    public bool HasBypassDetail => BypassDetailText.Length > 0;
    public bool ShowFallbackModel => SelectedActionKey == UsageBudgetActions.FallbackModel;

    public bool Enabled
    {
        get => _settings.Current.UsageBudget.Enabled;
        set
        {
            if (value == _settings.Current.UsageBudget.Enabled) return;
            _settings.Update(s => s.UsageBudget.Enabled = value);
            OnPropertyChanged();
        }
    }

    public string SelectedActionKey
    {
        get => _settings.Current.UsageBudget.EffectiveAction();
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _settings.Current.UsageBudget.EffectiveAction()) return;
            _settings.Update(s => s.UsageBudget.Action = value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowFallbackModel));
        }
    }

    [ObservableProperty] public partial string DailyLimitText { get; set; } = "";
    [ObservableProperty] public partial string WeeklyLimitText { get; set; } = "";
    [ObservableProperty] public partial string MonthlyLimitText { get; set; } = "";
    [ObservableProperty] public partial string FallbackModelId { get; set; } = "";
    [ObservableProperty] public partial string SpikeMultiplierText { get; set; } = "10";

    partial void OnDailyLimitTextChanged(string value)
    {
        if (_ready) _settings.Update(s => s.UsageBudget.DailyLimitUsd = ParsePositiveOrNull(value));
    }

    partial void OnWeeklyLimitTextChanged(string value)
    {
        if (_ready) _settings.Update(s => s.UsageBudget.WeeklyLimitUsd = ParsePositiveOrNull(value));
    }

    partial void OnMonthlyLimitTextChanged(string value)
    {
        if (_ready) _settings.Update(s => s.UsageBudget.MonthlyLimitUsd = ParsePositiveOrNull(value));
    }

    partial void OnFallbackModelIdChanged(string value)
    {
        if (_ready) _settings.Update(s => s.UsageBudget.FallbackModelId = string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    partial void OnSpikeMultiplierTextChanged(string value)
    {
        if (!_ready) return;
        if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mult) && mult >= 0)
        {
            _settings.Update(s => s.UsageBudget.SingleTurnSpikeMultiplier = mult);
        }
    }

    [RelayCommand]
    private void GrantBypassOnce() => _guard.GrantOneTimeBypass(1);

    [RelayCommand]
    private void GrantBypass30Min() => _guard.GrantTemporaryBypass(TimeSpan.FromMinutes(30));

    [RelayCommand]
    private void ResetBypass() => _guard.ResetBypass();

    [RelayCommand]
    private void ClearSpikeAlert() => _guard.ClearSpikeAlert();

    private void BuildAgentRows()
    {
        AgentLimits.Clear();
        var configured = _settings.Current.UsageBudget.PerAgentDailyLimits;
        var primaryIds = new[] { "claude", "codex", "agy", "copilot", "cursor", "opencode", "gemini" };
        foreach (var id in primaryIds)
        {
            var def = _catalog.Find(id);
            var label = def?.Name ?? id;
            configured.TryGetValue(id, out var existing);
            AgentLimits.Add(new AgentBudgetLimitRow(id, label, existing > 0 ? existing : null, SaveAgentLimit));
        }
    }

    private void SaveAgentLimit(string agentId, double? limit)
    {
        _settings.Update(s =>
        {
            if (limit is > 0) s.UsageBudget.PerAgentDailyLimits[agentId] = limit.Value;
            else s.UsageBudget.PerAgentDailyLimits.Remove(agentId);
        });
    }

    /// <summary>Rows for every local project plus any extra key already stored in the limits (a directory, "?").</summary>
    private void BuildProjectRows()
    {
        ProjectLimits.Clear();
        var configured = _settings.Current.UsageBudget.PerProjectDailyLimits;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_projects is not null)
        {
            foreach (var project in _projects.Projects)
            {
                // Spend recorded on a remote or SSH project's machine can never match a local directory here.
                if (!DeviceKeys.Matches(project, DeviceKeys.Local) || string.IsNullOrWhiteSpace(project.Path)) continue;
                var key = project.Path;
                if (!seen.Add(key)) continue;
                configured.TryGetValue(key, out var existing);
                var name = string.IsNullOrWhiteSpace(project.Name) ? key : project.Name;
                ProjectLimits.Add(new ProjectBudgetLimitRow(key, name, key, existing > 0 ? existing : null, SaveProjectLimit));
            }
        }
        foreach (var (key, existing) in configured)
        {
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) continue;
            var label = key == "?" ? PluginText.Get("（未归属项目）", "(unattributed)") : key;
            ProjectLimits.Add(new ProjectBudgetLimitRow(key, label, key == "?" ? null : key, existing > 0 ? existing : null, SaveProjectLimit));
        }
    }

    private void SaveProjectLimit(string projectKey, double? limit)
    {
        _settings.Update(s =>
        {
            if (limit is > 0) s.UsageBudget.PerProjectDailyLimits[projectKey] = limit.Value;
            else s.UsageBudget.PerProjectDailyLimits.Remove(projectKey);
        });
    }

    private void OnGuardChanged(object? sender, UsageBudgetStatus status) =>
        _ui.Post(() => RefreshStatus(status));

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind != ProjectChangeKind.Projects) return;
        _ui.Post(() =>
        {
            BuildProjectRows();
            RefreshStatus(_guard.CurrentStatus);
        });
    }

    private void RefreshStatus(UsageBudgetStatus status)
    {
        IsTripped = status.IsTripped;
        IsBypassActive = status.IsBypassActive;
        TrippedReason = status.SummaryReason;
        SpikeAlertText = status.SpikeAlert ?? "";
        BypassDetailText = !status.IsBypassActive
            ? ""
            : status.BypassUntilUtc is { } until
                ? PluginText.Get(
                    $"临时解除生效至 {until.ToLocalTime():HH:mm}，之后自动恢复拦截。",
                    $"Temporary bypass until {until.ToLocalTime():HH:mm}; strict blocking resumes afterwards.")
                : PluginText.Get(
                    $"一次性放行剩余 {status.BypassRemainingRuns} 次，仅当前预算周期内有效。",
                    $"One-time bypass: {status.BypassRemainingRuns} run(s) left, valid for the current budget period only.");
        OnPropertyChanged(nameof(HasSpikeAlert));
        OnPropertyChanged(nameof(HasBypassDetail));

        if (!status.Enabled)
        {
            StatusBadgeText = PluginText.Get("未启用", "Disabled");
            StatusBadgeTone = BadgeTone.Neutral;
        }
        else if (status.IsTripped && status.IsBypassActive)
        {
            StatusBadgeText = PluginText.Get("临时放行中", "Bypass active");
            StatusBadgeTone = BadgeTone.Warning;
        }
        else if (status.IsTripped)
        {
            StatusBadgeText = PluginText.Get("已熔断", "Tripped");
            StatusBadgeTone = BadgeTone.Danger;
        }
        else
        {
            StatusBadgeText = PluginText.Get("正常监控中", "Active");
            StatusBadgeTone = BadgeTone.Success;
        }

        SpendSummaryText = PluginText.Get(
            $"今日估算 ${status.TodayUsd:F2} · 近 7 日 ${status.WeekUsd:F2} · 近 30 日 ${status.MonthUsd:F2}",
            $"Today ${status.TodayUsd:F2} · 7-day ${status.WeekUsd:F2} · 30-day ${status.MonthUsd:F2}");
        ForecastText = status.ForecastTodayUsd > 0
            ? PluginText.Get($"按当前速率预测今日合计约 ${status.ForecastTodayUsd:F2}", $"Projected today at current pace: ~${status.ForecastTodayUsd:F2}")
            : PluginText.Get("尚无今日估算消费记录", "No estimated spend recorded today");

        var projectSpend = _guard.CurrentSpend.PerProjectTodayUsd;
        foreach (var row in ProjectLimits)
        {
            row.TodayText = projectSpend is not null && projectSpend.TryGetValue(row.ProjectKey, out var today) && today > 0
                ? PluginText.Get($"今日已用 ${today:F2}", $"Today ${today:F2}")
                : null;
        }
    }

    private static string FormatLimit(double? value) =>
        value is > 0 ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";

    private static double? ParsePositiveOrNull(string value) =>
        double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(string.Empty);
        RefreshStatus(_guard.CurrentStatus);
    }

    public void Dispose()
    {
        _guard.Changed -= OnGuardChanged;
        _projects?.Changed -= OnProjectsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
