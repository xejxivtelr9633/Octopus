using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Providers;

/// <summary>One selectable protocol/provider row inside <see cref="ProviderImportDialogViewModel"/>.</summary>
public sealed partial class ProviderImportRowViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public ProviderImportRowViewModel(
        ProviderImportPlanItem plan,
        IReadOnlyList<string> compatibleAgents,
        Action onChanged)
    {
        Plan = plan;
        _onChanged = onChanged;
        ProtocolLabel = ProviderProtocolNames.DisplayLabel(plan.Source.Protocol);
        CompatibleAgentsSummary = compatibleAgents.Count > 0 ? string.Join(" · ", compatibleAgents.Take(4)) : "—";
        ModelsCount = plan.Models.Count;
        HasModelsCount = ModelsCount > 0;
        ModelsCountBadge = IsZh() ? $"{ModelsCount} 个预设模型" : $"{ModelsCount} preset models";
        HasConflict = plan.MatchedExisting is not null;
        MatchedExistingName = plan.MatchedExisting?.Name;
        MatchedExistingBaseUrl = plan.MatchedExisting?.BaseUrl;
        ConflictHintText = plan.MatchedExisting is { } existing
            ? (IsZh()
                ? $"检测到已有同协议提供商「{existing.Name}」（{existing.BaseUrl}）"
                : $"Matches existing \"{existing.Name}\" ({existing.BaseUrl})")
            : "";

        _isSelected = plan.Selected;
        _name = plan.Name;
        _baseUrl = plan.BaseUrl;
        _updateExisting = plan.ConflictAction == ProviderImportConflictAction.UpdateExisting;
    }

    public ProviderImportPlanItem Plan { get; }
    public ProviderProtocol Protocol => Plan.Source.Protocol;
    public string ProtocolLabel { get; }
    public string CompatibleAgentsSummary { get; }
    public int ModelsCount { get; }
    public bool HasModelsCount { get; }
    public string ModelsCountBadge { get; }
    public bool HasConflict { get; }
    public string? MatchedExistingName { get; }
    public string? MatchedExistingBaseUrl { get; }
    public string ConflictHintText { get; }
    public bool IsBaseUrlEditable => Protocol != ProviderProtocol.GeminiOfficialKey;

    public string UpdateExistingLabel => MatchedExistingName is null
        ? ""
        : (IsZh()
            ? $"更新已有「{MatchedExistingName}」（替换密钥与配置）"
            : $"Update existing \"{MatchedExistingName}\" (replace key & config)");

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _name;
    [ObservableProperty] private string _baseUrl;
    [ObservableProperty] private bool _updateExisting;

    partial void OnIsSelectedChanged(bool value)
    {
        Plan.Selected = value;
        _onChanged();
    }

    partial void OnNameChanged(string value)
    {
        Plan.Name = value;
        _onChanged();
    }

    partial void OnBaseUrlChanged(string value)
    {
        Plan.BaseUrl = value;
        _onChanged();
    }

    partial void OnUpdateExistingChanged(bool value)
    {
        Plan.ConflictAction = value ? ProviderImportConflictAction.UpdateExisting : ProviderImportConflictAction.CreateNew;
        _onChanged();
    }

    private static bool IsZh() =>
        ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Headless-testable ViewModel for the OPIP v1 provider import confirmation dialog.
/// Security invariant: never sends network requests on construction; only tests or fetches models after explicit user action.
/// </summary>
public sealed partial class ProviderImportDialogViewModel : ObservableObject
{
    private readonly ProviderImportPayload _payload;
    private readonly IModelProviderService _providers;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner? _scanner;
    private readonly bool _syncSharedFieldsToRows;
    private bool _updatingRowsFromShared;

    public ProviderImportDialogViewModel(
        ProviderImportPayload payload,
        IModelProviderService providers,
        IAgentCatalog catalog,
        IAgentScanner? scanner = null)
    {
        _payload = payload;
        _providers = providers;
        _catalog = catalog;
        _scanner = scanner;

        var plan = ProviderImportPlanner.BuildPlan(payload, providers.ListProviders());
        foreach (var item in plan)
        {
            var compat = catalog.Definitions
                .Where(d => d.ProviderSupport?.SupportsProtocol(item.Source.Protocol) == true)
                .Select(d => d.Name)
                .ToList();
            Rows.Add(new ProviderImportRowViewModel(item, compat, RefreshDerived));
        }

        // Shared name/baseUrl inputs apply when all rows originate from one gateway (single item or multi-protocol fan-out).
        var distinctHosts = plan
            .Select(p => p.Source.TargetHost ?? "")
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _syncSharedFieldsToRows = payload.IsAutoProtocolFanOut || plan.Count == 1 || distinctHosts.Count <= 1;

        var first = plan.FirstOrDefault();
        _sharedName = ExtractBaseDisplayName(first?.Name ?? "", plan.Count > 1);
        _sharedBaseUrl = first?.BaseUrl ?? "";
        _apiKeyInput = first?.ApiKey ?? "";
        _fetchRemoteModels = true;
        _pinToLauncher = true;

        SourceBadge = string.IsNullOrWhiteSpace(payload.Source) ? null : payload.Source;
        HasSourceBadge = !string.IsNullOrWhiteSpace(SourceBadge);
        HomepageUrl = payload.HomepageUrl;
        HasHomepageUrl = !string.IsNullOrWhiteSpace(HomepageUrl);

        IsMultiProtocolMode = Rows.Count > 1;
        ShowSharedBaseUrl = !IsMultiProtocolMode && (first?.Source.Protocol != ProviderProtocol.GeminiOfficialKey);
        ShowSharedName = _syncSharedFieldsToRows;

        RefreshDerived();
    }

    public ObservableCollection<ProviderImportRowViewModel> Rows { get; } = [];
    public ProviderImportPayload Payload => _payload;
    public string? SourceBadge { get; }
    public bool HasSourceBadge { get; }
    public string? HomepageUrl { get; }
    public bool HasHomepageUrl { get; }
    public bool IsMultiProtocolMode { get; }
    public bool ShowSharedName { get; }
    public bool ShowSharedBaseUrl { get; }
    public bool IsSingleRowMode => Rows.Count == 1;

    [ObservableProperty] private string _sharedName;
    [ObservableProperty] private string _sharedBaseUrl;
    [ObservableProperty] private string _apiKeyInput;
    [ObservableProperty] private bool _isApiKeyVisible;
    [ObservableProperty] private bool _fetchRemoteModels;
    [ObservableProperty] private bool _pinToLauncher;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private bool _statusIsSuccess;
    [ObservableProperty] private string _targetHostSummary = "";
    [ObservableProperty] private bool _hasInsecureHttp;
    [ObservableProperty] private string _securityBadgeText = "";
    [ObservableProperty] private BadgeTone _securityBadgeTone = BadgeTone.Success;
    [ObservableProperty] private int _selectedCount;

    public ProviderImportCommitResult? CommitResult { get; private set; }

    public char ApiKeyPasswordChar => IsApiKeyVisible ? '\0' : '•';
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public AlertTone StatusTone => StatusIsError ? AlertTone.Danger : StatusIsSuccess ? AlertTone.Success : AlertTone.Info;
    public bool CanImport => !IsBusy && !IsCompleted && SelectedCount > 0;
    public bool CanTest => !IsBusy && SelectedCount > 0;
    public bool CanOpenInSettings => !IsBusy && !IsCompleted && SelectedCount > 0;
    public bool HasAnyConflict => Rows.Any(r => r.IsSelected && r.HasConflict);

    public string TitleText => IsZh() ? "导入模型提供商" : "Import Model Provider";
    public string HostLabel => IsZh() ? "目标域名" : "Target Host";
    public string NameLabel => IsZh() ? "提供商名称" : "Provider Name";
    public string BaseUrlLabel => IsZh() ? "站点地址 (Base URL)" : "Base URL";
    public string ApiKeyLabel => IsZh() ? "API Key" : "API Key";
    public string ApiKeyPlaceholder => IsZh() ? "sk-...（留空可在导入后再填）" : "sk-... (optional, can add later)";
    public string ApiKeySecretHint => IsZh()
        ? "密钥仅加密存入系统密钥库，不会写入配置文件或日志。"
        : "API key is stored exclusively in the OS keychain and never written to JSON or logs.";
    public string ProtocolsHeading => IsZh()
        ? "选择要创建的协议端点（共用同一 API Key，可分别调整路径）"
        : "Protocol endpoints to create (sharing this API key; paths are editable)";
    public string FetchModelsLabel => IsZh()
        ? "导入后自动拉取可用模型（/models）并智能填充 Claude 槽位"
        : "Auto-fetch available models (/models) and map Claude tier slots after import";
    public string PinLauncherLabel => IsZh()
        ? "置顶到工作区「+」快捷启动菜单"
        : "Pin to the workspace \"+\" quick-launch menu";
    public string InsecureHttpWarning => IsZh()
        ? "检测到非加密 HTTP 地址：API Key 和对话内容将以明文传输，请确认处于可信内网。"
        : "Unencrypted HTTP endpoint detected: your API key and prompts will be sent in plaintext. Verify this is a trusted private network.";
    public string ToggleKeyVisibilityLabel => IsApiKeyVisible
        ? (IsZh() ? "隐藏" : "Hide")
        : (IsZh() ? "显示" : "Show");
    public string ImportButtonLabel => SelectedCount > 1
        ? (IsZh() ? $"确认导入 ({SelectedCount} 项)" : $"Import ({SelectedCount})")
        : (IsZh() ? "确认导入" : "Confirm Import");
    public string TestButtonLabel => IsZh() ? "测试连接" : "Test Connection";
    public string AdvancedEditButtonLabel => IsZh() ? "在设置页高级编辑…" : "Edit in Settings…";
    public string CancelButtonLabel => IsCompleted ? (IsZh() ? "关闭" : "Close") : (IsZh() ? "取消" : "Cancel");
    public string OpenProvidersSettingsLabel => IsZh() ? "打开提供商设置" : "Open Provider Settings";

    partial void OnIsApiKeyVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ApiKeyPasswordChar));
        OnPropertyChanged(nameof(ToggleKeyVisibilityLabel));
    }

    partial void OnStatusMessageChanged(string? value) => OnPropertyChanged(nameof(HasStatus));
    partial void OnStatusIsErrorChanged(bool value) => OnPropertyChanged(nameof(StatusTone));
    partial void OnStatusIsSuccessChanged(bool value) => OnPropertyChanged(nameof(StatusTone));

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanTest));
        OnPropertyChanged(nameof(CanOpenInSettings));
    }

    partial void OnIsCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanOpenInSettings));
        OnPropertyChanged(nameof(CancelButtonLabel));
    }

    partial void OnSharedNameChanged(string value)
    {
        if (!_syncSharedFieldsToRows || _updatingRowsFromShared) return;
        _updatingRowsFromShared = true;
        try
        {
            var trimmed = value.Trim();
            foreach (var row in Rows)
            {
                row.Name = Rows.Count > 1
                    ? (string.IsNullOrEmpty(trimmed) ? row.ProtocolLabel : $"{trimmed} ({row.ProtocolLabel})")
                    : trimmed;
            }
        }
        finally
        {
            _updatingRowsFromShared = false;
        }
    }

    partial void OnSharedBaseUrlChanged(string value)
    {
        if (IsMultiProtocolMode || _updatingRowsFromShared) return;
        _updatingRowsFromShared = true;
        try
        {
            if (Rows.Count == 1)
            {
                Rows[0].BaseUrl = value;
            }
        }
        finally
        {
            _updatingRowsFromShared = false;
        }
        RefreshDerived();
    }

    partial void OnApiKeyInputChanged(string value)
    {
        foreach (var row in Rows)
        {
            row.Plan.ApiKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    [RelayCommand]
    private void ToggleApiKeyVisibility() => IsApiKeyVisible = !IsApiKeyVisible;

    [RelayCommand]
    public async Task TestConnectionAsync()
    {
        var first = Rows.FirstOrDefault(r => r.IsSelected);
        if (first is null || IsBusy) return;

        IsBusy = true;
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = IsZh() ? $"正在测试 {first.ProtocolLabel} 连接…" : $"Testing {first.ProtocolLabel} connection…";
        try
        {
            var draft = ProviderImportPlanner.BuildEditorDraft(first.Plan, _payload.Source);
            var key = string.IsNullOrWhiteSpace(ApiKeyInput) ? first.Plan.ApiKey : ApiKeyInput.Trim();
            var result = await _providers.TestConnectionAsync(draft, key);
            StatusIsError = !result.Succeeded;
            StatusIsSuccess = result.Succeeded;
            StatusMessage = result.Succeeded
                ? (IsZh()
                    ? $"连接成功（{result.LatencyMs} ms{(result.DiscoveredModelCount is > 0 ? $" · 发现 {result.DiscoveredModelCount} 个模型" : "")}）"
                    : $"Connected ({result.LatencyMs} ms{(result.DiscoveredModelCount is > 0 ? $" · {result.DiscoveredModelCount} models" : "")})")
                : (IsZh() ? $"连接失败：{result.ErrorMessage}" : $"Connection failed: {result.ErrorMessage}");
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task<bool> ImportAsync()
    {
        if (!CanImport) return false;

        // Validate every selected endpoint URL before writing anything.
        foreach (var row in Rows.Where(r => r.IsSelected))
        {
            if (row.Protocol != ProviderProtocol.GeminiOfficialKey
                && !ProviderImportLink.TryValidateEndpointUrl(row.BaseUrl, out _, out _, out var urlError))
            {
                StatusIsSuccess = false;
                StatusIsError = true;
                StatusMessage = $"{row.ProtocolLabel}: {urlError}";
                return false;
            }
        }

        IsBusy = true;
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = IsZh() ? "正在保存提供商配置…" : "Saving provider configuration…";
        try
        {
            var installedIds = _scanner?.Current.Installations.Select(i => i.AgentId).ToHashSet(StringComparer.Ordinal);
            var result = await ProviderImportPlanner.CommitAsync(
                Rows.Select(r => r.Plan).ToList(),
                _providers,
                _catalog,
                installedAgentIds: installedIds,
                sourceTag: _payload.Source,
                fetchRemoteModels: FetchRemoteModels,
                pinToLauncher: PinToLauncher);

            CommitResult = result;
            IsCompleted = true;
            StatusIsError = false;
            StatusIsSuccess = true;
            var totalModels = result.Imported.Sum(r => r.SavedRecord.Models.Count);
            var names = string.Join("、", result.Imported.Select(r => r.SavedRecord.Name));
            StatusMessage = IsZh()
                ? $"已导入 {result.Imported.Count} 个提供商（{names}）{(totalModels > 0 ? $"，共 {totalModels} 个模型" : "")}。"
                : $"Imported {result.Imported.Count} provider(s) ({string.Join(", ", result.Imported.Select(r => r.SavedRecord.Name))}){(totalModels > 0 ? $" · {totalModels} models" : "")}.";
            return true;
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = IsZh() ? $"导入失败：{ex.Message}" : $"Import failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public ProviderEditorDraftRequest? BuildFirstSelectedEditorDraft()
    {
        var first = Rows.FirstOrDefault(r => r.IsSelected) ?? Rows.FirstOrDefault();
        if (first is null) return null;

        var record = ProviderImportPlanner.BuildEditorDraft(first.Plan, _payload.Source);
        var key = string.IsNullOrWhiteSpace(ApiKeyInput) ? first.Plan.ApiKey : ApiKeyInput.Trim();
        var isNew = string.IsNullOrWhiteSpace(record.Id);
        return new ProviderEditorDraftRequest(record, key, isNew);
    }

    private void RefreshDerived()
    {
        var selectedRows = Rows.Where(r => r.IsSelected).ToList();
        SelectedCount = selectedRows.Count;
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanTest));
        OnPropertyChanged(nameof(CanOpenInSettings));
        OnPropertyChanged(nameof(ImportButtonLabel));
        OnPropertyChanged(nameof(HasAnyConflict));

        var hosts = new List<string>();
        var anyInsecure = false;
        var anyLoopback = false;
        var sourceRows = selectedRows.Count > 0 ? selectedRows : Rows.ToList();
        foreach (var row in sourceRows)
        {
            if (row.Protocol == ProviderProtocol.GeminiOfficialKey)
            {
                if (!hosts.Contains("generativelanguage.googleapis.com", StringComparer.OrdinalIgnoreCase))
                {
                    hosts.Add("generativelanguage.googleapis.com");
                }
                continue;
            }
            if (ProviderImportLink.TryValidateEndpointUrl(row.BaseUrl, out var uri, out var insecure, out _) && uri is not null)
            {
                if (!hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
                {
                    hosts.Add(uri.Host);
                }
                if (insecure) anyInsecure = true;
                if (uri.IsLoopback) anyLoopback = true;
            }
            else if (!string.IsNullOrWhiteSpace(row.Plan.Source.TargetHost)
                && !hosts.Contains(row.Plan.Source.TargetHost, StringComparer.OrdinalIgnoreCase))
            {
                hosts.Add(row.Plan.Source.TargetHost);
            }
        }

        TargetHostSummary = hosts.Count > 0 ? string.Join(", ", hosts) : "—";
        HasInsecureHttp = anyInsecure;
        if (anyInsecure)
        {
            SecurityBadgeText = IsZh() ? "HTTP 明文" : "HTTP Plaintext";
            SecurityBadgeTone = BadgeTone.Danger;
        }
        else if (anyLoopback && hosts.Count == 1)
        {
            SecurityBadgeText = IsZh() ? "本机回环" : "Localhost";
            SecurityBadgeTone = BadgeTone.Info;
        }
        else
        {
            SecurityBadgeText = "HTTPS ✓";
            SecurityBadgeTone = BadgeTone.Success;
        }
    }

    private static string ExtractBaseDisplayName(string name, bool stripProtocolSuffix)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        if (!stripProtocolSuffix) return name;
        var idx = name.LastIndexOf(" (", StringComparison.Ordinal);
        return idx > 0 && name.EndsWith(')') ? name[..idx] : name;
    }

    private static bool IsZh() =>
        ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
}
