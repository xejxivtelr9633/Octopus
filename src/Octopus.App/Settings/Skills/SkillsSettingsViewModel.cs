using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents.Memory;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Settings;
using Octopus.App.Services;
using Octopus.App.Settings.Agents;
using Octopus.Core.Memory;
using Octopus.Plugins.Skills;
using TKCode.Arc;

namespace Octopus.App.Settings.Skills;

public sealed record SkillStarterTemplate(
    string Id,
    string Title,
    string Summary,
    string Slug,
    string Description,
    string Body);

public sealed partial class SkillListItemViewModel : ObservableObject
{
    public SkillListItemViewModel(SkillLibraryEntry entry)
    {
        Entry = entry;
    }

    public SkillLibraryEntry Entry { get; }
    public string Slug => Entry.Slug;
    public string Name => Entry.Name;
    public string Description => string.IsNullOrWhiteSpace(Entry.Description)
        ? PluginText.Get("暂无简介", "No description")
        : Entry.Description;
    public string Version => "v" + Entry.Version;
    public string Source => Entry.Source;
    public SkillInstallScope Scope => Entry.Scope;
    public bool IsProjectScope => Entry.Scope == SkillInstallScope.ProjectLocal;
    public bool IsBuiltin => string.Equals(Entry.Source, "builtin", StringComparison.OrdinalIgnoreCase);
    public bool IsThirdParty => Entry.IsThirdParty;

    public string ScopeLabel => IsBuiltin
        ? PluginText.Get("内置", "Built-in")
        : IsProjectScope
            ? PluginText.Get("项目", "Project")
            : PluginText.Get("全局", "Global");

    public BadgeTone ScopeTone => IsProjectScope ? BadgeTone.Info : BadgeTone.Neutral;

    public string ThirdPartyBadge => PluginText.Get("第三方", "3rd-party");

    public bool HasSyncedTargets => Entry.SyncedTargetIds.Count > 0;

    public string SyncedSummary
    {
        get
        {
            if (Entry.SyncedTargetIds.Count == 0)
            {
                return PluginText.Get("未同步到智能体", "Not synced to agents");
            }

            var labels = Entry.SyncedTargetIds
                .Select(ShortTargetLabel)
                .ToList();
            return PluginText.Get(
                $"已同步：{string.Join(" · ", labels)}",
                $"Synced: {string.Join(" · ", labels)}");
        }
    }

    public string TargetsLabel => SyncedSummary;

    private static string ShortTargetLabel(string targetId) => targetId.ToLowerInvariant() switch
    {
        "agents" => ".agents",
        "claude" => "Claude",
        "cursor" => "Cursor",
        "codex" => "Codex",
        "copilot" => "Copilot",
        "gemini" => "Gemini",
        _ => targetId,
    };
}

public sealed partial class SkillsSettingsViewModel : ObservableObject
{
    private readonly ISkillLibraryService _skills;
    private readonly IProjectMemoryService _memory;
    private readonly IProjectService _projects;
    private readonly IDialogService? _dialogs;
    private readonly IPathPicker? _pathPicker;
    private readonly List<SkillListItemViewModel> _allSkills = [];
    private readonly bool _ready;

    public SkillsSettingsViewModel(
        ISkillLibraryService skills,
        IProjectMemoryService memory,
        IProjectService projects,
        IDialogService? dialogs = null,
        IPathPicker? pathPicker = null)
    {
        _skills = skills;
        _memory = memory;
        _projects = projects;
        _dialogs = dialogs;
        _pathPicker = pathPicker;

        ActiveTabKey = "skills";
        ScopeFilterKey = "all";
        ImportModeKey = "local";
        EditorScopeKey = "global";
        MemoryConflictStrategyKey = ProjectMemoryConflictStrategy.Reference;
        StarterTemplates = BuildStarterTemplates();
        _ready = true;

        RefreshSkills();
        RefreshMemory();
    }

    public ObservableCollection<SkillListItemViewModel> Skills { get; } = [];
    public ObservableCollection<SkillTargetRowViewModel> TargetRows { get; } = [];
    public IReadOnlyList<SkillStarterTemplate> StarterTemplates { get; }

    // --- Top-level navigation & feedback ---
    [ObservableProperty] public partial string ActiveTabKey { get; set; } = "skills";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? FeedbackMessage { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    // --- Skills overview (list + filter + on-demand import) ---
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty] public partial string ScopeFilterKey { get; set; } = "all";
    [ObservableProperty] public partial bool IsImportPanelOpen { get; set; }
    [ObservableProperty] public partial string ImportModeKey { get; set; } = "local";
    [ObservableProperty] public partial string ImportPathInput { get; set; } = "";
    [ObservableProperty] public partial string RemoteUrlInput { get; set; } = "";
    [ObservableProperty] public partial string RemoteSha256Input { get; set; } = "";

    // --- Focused skill editor (drill-down view) ---
    [ObservableProperty] public partial bool IsEditingSkill { get; set; }
    [ObservableProperty] public partial bool IsNewSkillDraft { get; set; }
    [ObservableProperty] public partial SkillListItemViewModel? SelectedSkill { get; set; }
    [ObservableProperty] public partial string EditorName { get; set; } = "";
    [ObservableProperty] public partial string EditorDescription { get; set; } = "";
    [ObservableProperty] public partial string EditorVersion { get; set; } = "1.0.0";
    [ObservableProperty] public partial string EditorScopeKey { get; set; } = "global";
    [ObservableProperty] public partial string EditorBody { get; set; } = "";

    // --- Project memory ---
    [ObservableProperty] public partial string GlobalMemoryContent { get; set; } = "";
    [ObservableProperty] public partial string ProjectMemoryContent { get; set; } = "";
    [ObservableProperty] public partial string MemoryConflictStrategyKey { get; set; } = ProjectMemoryConflictStrategy.Reference;
    [ObservableProperty] public partial bool HasExistingUserAgentsMd { get; set; }
    [ObservableProperty] public partial bool ExistingAgentsMdReferencesOctopus { get; set; }
    [ObservableProperty] public partial bool HasClaudeMd { get; set; }
    [ObservableProperty] public partial string MemoryStatusSummary { get; set; } = "";
    [ObservableProperty] public partial bool IsMemoryPreviewVisible { get; set; }

    // --- Computed state ---
    public string? CurrentProjectRoot => _projects.Current?.Path;
    public string? CurrentProjectName => _projects.Current?.Name;
    public bool HasCurrentProject => !string.IsNullOrWhiteSpace(CurrentProjectRoot);
    public string CurrentProjectBadge => HasCurrentProject
        ? CurrentProjectName!
        : PluginText.Get("仅全局", "Global only");
    public string CurrentProjectTooltip => HasCurrentProject
        ? CurrentProjectRoot!
        : PluginText.Get("当前未打开本地项目，仅管理全局资产。", "No active local project. Editing global assets only.");

    public bool IsSkillsTab => string.Equals(ActiveTabKey, "skills", StringComparison.Ordinal);
    public bool IsMemoryTab => string.Equals(ActiveTabKey, "memory", StringComparison.Ordinal);
    public bool ShowSkillsOverview => IsSkillsTab && !IsEditingSkill;
    public bool ShowSkillsEditor => IsSkillsTab && IsEditingSkill;

    public bool IsLocalImportMode => string.Equals(ImportModeKey, "local", StringComparison.Ordinal);
    public bool IsRemoteImportMode => string.Equals(ImportModeKey, "remote", StringComparison.Ordinal);
    public bool CanBrowseLocalPath => _pathPicker is not null;

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasAnySkills => _allSkills.Count > 0;
    public bool ShowEmptySkills => _allSkills.Count == 0;
    public bool ShowFilteredEmpty => _allSkills.Count > 0 && Skills.Count == 0;
    public bool ShowSkillsList => Skills.Count > 0;
    public bool CanDeleteCurrentSkill => !IsNewSkillDraft && SelectedSkill is not null && !SelectedSkill.IsBuiltin;

    public SkillInstallScope EditorScope =>
        string.Equals(EditorScopeKey, "project", StringComparison.Ordinal) && HasCurrentProject
            ? SkillInstallScope.ProjectLocal
            : SkillInstallScope.UserGlobal;

    public int EditorScopeIndex
    {
        get => EditorScope == SkillInstallScope.ProjectLocal ? 1 : 0;
        set => EditorScopeKey = value == 1 && HasCurrentProject ? "project" : "global";
    }

    public int SelectedTargetsCount => TargetRows.Count(r => r.IsSelected);
    public bool ShowSaveOnlyButton => SelectedTargetsCount > 0;
    public bool ShowOverviewToolbar => HasAnySkills || IsImportPanelOpen;

    public string TargetSelectionCounter => PluginText.Get(
        $"已选 {SelectedTargetsCount} / {TargetRows.Count}",
        $"{SelectedTargetsCount} / {TargetRows.Count} selected");

    public string EditorHeaderTitle => IsNewSkillDraft
        ? PluginText.Get("新建技能", "New Skill")
        : (string.IsNullOrWhiteSpace(EditorName) ? PluginText.Get("编辑技能", "Edit Skill") : EditorName);

    public string PrimarySaveButtonLabel => SelectedTargetsCount > 0
        ? PluginText.Get($"保存并同步 ({SelectedTargetsCount})", $"Save & Sync ({SelectedTargetsCount})")
        : PluginText.Get("保存技能", "Save Skill");

    public string MemoryConflictStrategy => MemoryConflictStrategyKey;
    public bool IsConflictReference => string.Equals(MemoryConflictStrategyKey, ProjectMemoryConflictStrategy.Reference, StringComparison.Ordinal);
    public bool IsConflictMerge => string.Equals(MemoryConflictStrategyKey, ProjectMemoryConflictStrategy.Merge, StringComparison.Ordinal);
    public bool IsConflictSeparate => string.Equals(MemoryConflictStrategyKey, ProjectMemoryConflictStrategy.Separate, StringComparison.Ordinal);
    public bool ShowUserAgentsMdNotice => HasCurrentProject && HasExistingUserAgentsMd && !ExistingAgentsMdReferencesOctopus;

    public string GlobalMemoryLengthLabel => FormatCharCount(GlobalMemoryContent);
    public string ProjectMemoryLengthLabel => HasCurrentProject
        ? FormatCharCount(ProjectMemoryContent)
        : PluginText.Get("未打开项目", "No project");

    public string EffectiveMemoryPreviewText
    {
        get
        {
            var sb = new StringBuilder();
            var global = (GlobalMemoryContent ?? "").Trim();
            var project = HasCurrentProject ? (ProjectMemoryContent ?? "").Trim() : "";
            if (global.Length > 0)
            {
                sb.AppendLine("## Global Memory (Octopus)");
                sb.AppendLine(global);
                sb.AppendLine();
            }
            if (project.Length > 0)
            {
                sb.AppendLine("## Project Memory (.octopus/memory.md)");
                sb.AppendLine(project);
                sb.AppendLine();
            }
            var text = sb.ToString().Trim();
            return text.Length > 0
                ? text
                : PluginText.Get("（当前尚未填写全局或项目记忆）", "(No global or project memory written yet)");
        }
    }

    public string MemoryPreviewToggleLabel => IsMemoryPreviewVisible
        ? PluginText.Get("返回编辑", "Back to Editor")
        : PluginText.Get("合并预览", "Preview");

    // --- Bilingual UI copy (concise & low-noise) ---
    public string PageTitle => PluginText.Get("技能与记忆", "Skills & Memory");
    public string PageHelpTip => PluginText.Get(
        "统一维护跨智能体技能（SKILL.md）与三级共享记忆（全局 → 项目 → Bot），一次配置即可同步至 Claude Code、Codex、Cursor、OpenCode 等智能体。",
        "Manage cross-agent skills (SKILL.md) and 3-tier shared memory (Global → Project → Bot) across Claude Code, Codex, Cursor, OpenCode, and ACP.");

    public string TabSkillsLabel => PluginText.Get("技能库", "Skills");
    public string TabMemoryLabel => PluginText.Get("项目记忆", "Memory");

    public string FilterAllLabel => PluginText.Get("全部", "All");
    public string FilterGlobalLabel => PluginText.Get("全局", "Global");
    public string FilterProjectLabel => PluginText.Get("项目", "Project");
    public string SearchPlaceholder => PluginText.Get("搜索技能名称或简介...", "Search skills...");

    public string LabelImport => PluginText.Get("导入", "Import");
    public string LabelNewSkill => PluginText.Get("新建技能", "New Skill");
    public string LabelImportLocalTab => PluginText.Get("本地目录 / ZIP", "Folder / ZIP");
    public string LabelImportRemoteTab => PluginText.Get("远程 URL", "Remote URL");
    public string LabelImportPathPlaceholder => PluginText.Get("选择或粘贴技能目录、.zip 或 SKILL.md 路径", "Choose or paste a folder, .zip, or SKILL.md path");
    public string LabelBrowseFolder => PluginText.Get("选目录", "Folder");
    public string LabelBrowseZip => PluginText.Get("选 ZIP", "ZIP");
    public string LabelImportConfirm => PluginText.Get("确认导入", "Import");
    public string LabelRemoteUrlPlaceholder => PluginText.Get("https://... 技能清单、ZIP 包或 SKILL.md", "https://... manifest, .zip bundle, or SKILL.md");
    public string LabelRemoteShaPlaceholder => PluginText.Get("SHA-256 校验值（可选）", "SHA-256 digest (optional)");
    public string LabelRemoteConfirm => PluginText.Get("拉取并导入", "Fetch & Import");
    public string SecurityHintCompact => PluginText.Get(
        "第三方技能会向智能体注入指令，请仅从可信来源导入，远程包建议核对 SHA-256。",
        "Third-party skills inject instructions into agents. Only import from trusted sources and verify SHA-256 when possible.");

    public string EmptyTitle => PluginText.Get("技能库为空", "No skills yet");
    public string EmptySubtitle => PluginText.Get(
        "创建一个 SKILL.md 或导入已有技能包，即可一键分发到本机智能体。",
        "Create a SKILL.md or import an existing bundle to sync across your AI agents.");
    public string StarterSectionTitle => PluginText.Get("或从常用模板快速开始", "Or start from a template");
    public string FilteredEmptyText => PluginText.Get("没有匹配当前筛选条件的技能。", "No skills match the current filter.");
    public string LabelClearFilter => PluginText.Get("清除筛选", "Clear filter");

    public string LabelBackToLibrary => PluginText.Get("返回技能库", "Back to Skills");
    public string LabelSkillName => PluginText.Get("技能标识 (slug)", "Skill slug");
    public string LabelSkillVersion => PluginText.Get("版本", "Version");
    public string LabelSkillScope => PluginText.Get("作用域", "Scope");
    public string LabelGlobalScope => PluginText.Get("全局", "Global");
    public string LabelProjectScope => PluginText.Get("当前项目", "Project");
    public string LabelSkillDesc => PluginText.Get("简介", "Description");
    public string LabelSkillDescPlaceholder => PluginText.Get("用一句话说明何时触发、完成什么任务", "Briefly describe when to use this skill");
    public string LabelSkillBody => PluginText.Get("技能正文 (Markdown)", "Instructions (Markdown)");
    public string LabelSkillBodyPlaceholder => PluginText.Get("# 使用说明\n\n- 明确步骤、约束与输出格式...", "# Instructions\n\n- Steps, constraints, and expected output...");
    public string LabelTargetAgents => PluginText.Get("同步到智能体目录", "Sync to Agent Directories");
    public string LabelSelectDetected => PluginText.Get("仅选已探测", "Detected only");
    public string LabelSaveOnly => PluginText.Get("仅保存", "Save Only");
    public string LabelCancel => PluginText.Get("取消", "Cancel");
    public string LabelDeleteSkill => PluginText.Get("删除技能", "Delete");
    public string LabelEditAction => PluginText.Get("编辑", "Edit");
    public string LabelSyncAction => PluginText.Get("同步", "Sync");

    public string LabelInheritanceGlobal => PluginText.Get("全局记忆", "Global");
    public string LabelInheritanceProject => PluginText.Get("项目记忆", "Project");
    public string LabelInheritanceBot => PluginText.Get("Bot 差异", "Bot");
    public string LabelGlobalMemoryTitle => PluginText.Get("全局记忆", "Global Memory");
    public string LabelGlobalMemoryHint => PluginText.Get("所有项目与 Bot 默认继承", "Inherited by all projects & bots");
    public string LabelGlobalMemoryPlaceholder => PluginText.Get("例如：回复语言偏好、通用代码风格、常用工具习惯...", "e.g. response language, coding style, common tool preferences...");
    public string LabelProjectMemoryTitle => PluginText.Get("当前项目记忆", "Project Memory");
    public string LabelProjectMemoryHint => HasCurrentProject
        ? ".octopus/memory.md"
        : PluginText.Get("打开任意本地项目后可编辑", "Open a local project to edit");
    public string LabelProjectMemoryPlaceholder => PluginText.Get("例如：构建/测试命令、目录规范、架构约定...", "e.g. build & test commands, directory layout, architectural rules...");
    public string LabelConflictHeading => PluginText.Get("仓库 AGENTS.md 同步方式", "Repository AGENTS.md Sync");
    public string LabelConflictRefTitle => PluginText.Get("追加引用（推荐）", "Append Reference");
    public string LabelConflictRefDesc => PluginText.Get("保留手写内容，仅追加 @.octopus/memory.md", "Keep existing lines, append reference block");
    public string LabelConflictMergeTitle => PluginText.Get("合并并备份", "Merge & Backup");
    public string LabelConflictMergeDesc => PluginText.Get("备份为 .octopus/AGENTS.md.bak 后合并", "Back up original, merge into project memory");
    public string LabelConflictSepTitle => PluginText.Get("仅启动注入", "Launch Injection");
    public string LabelConflictSepDesc => PluginText.Get("不改动仓库内的 AGENTS.md / CLAUDE.md", "Never touch repository AGENTS.md / CLAUDE.md");
    public string LabelUserAgentsNotice => PluginText.Get(
        "检测到当前仓库存在手写的 AGENTS.md，Octopus 不会直接覆盖，将按下方所选方式安全处理。",
        "Existing user-authored AGENTS.md detected. Octopus will handle it safely using the mode selected below.");
    public string LabelSaveAndSyncMemory => PluginText.Get("保存并同步", "Save & Sync");
    public string LabelPreviewHeading => PluginText.Get("最终注入上下文预览（全局 + 项目）", "Effective Injected Context (Global + Project)");

    // --- Property change reactions ---
    partial void OnActiveTabKeyChanged(string value)
    {
        OnPropertyChanged(nameof(IsSkillsTab));
        OnPropertyChanged(nameof(IsMemoryTab));
        OnPropertyChanged(nameof(ShowSkillsOverview));
        OnPropertyChanged(nameof(ShowSkillsEditor));
    }

    partial void OnIsEditingSkillChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSkillsOverview));
        OnPropertyChanged(nameof(ShowSkillsEditor));
        OnPropertyChanged(nameof(CanDeleteCurrentSkill));
        OnPropertyChanged(nameof(EditorHeaderTitle));
    }

    partial void OnIsNewSkillDraftChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDeleteCurrentSkill));
        OnPropertyChanged(nameof(EditorHeaderTitle));
    }

    partial void OnImportModeKeyChanged(string value)
    {
        OnPropertyChanged(nameof(IsLocalImportMode));
        OnPropertyChanged(nameof(IsRemoteImportMode));
    }

    partial void OnIsImportPanelOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOverviewToolbar));
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (_ready) ApplySkillFilter();
    }

    partial void OnScopeFilterKeyChanged(string value)
    {
        if (_ready) ApplySkillFilter();
    }

    partial void OnFeedbackMessageChanged(string? value) => OnPropertyChanged(nameof(HasFeedback));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnEditorNameChanged(string value)
    {
        OnPropertyChanged(nameof(EditorHeaderTitle));
    }

    partial void OnEditorScopeKeyChanged(string value)
    {
        if (!_ready) return;
        RefreshTargetRows();
    }

    partial void OnSelectedSkillChanged(SkillListItemViewModel? value)
    {
        OnPropertyChanged(nameof(CanDeleteCurrentSkill));
    }

    partial void OnGlobalMemoryContentChanged(string value)
    {
        OnPropertyChanged(nameof(GlobalMemoryLengthLabel));
        if (IsMemoryPreviewVisible) OnPropertyChanged(nameof(EffectiveMemoryPreviewText));
    }

    partial void OnProjectMemoryContentChanged(string value)
    {
        OnPropertyChanged(nameof(ProjectMemoryLengthLabel));
        if (IsMemoryPreviewVisible) OnPropertyChanged(nameof(EffectiveMemoryPreviewText));
    }

    partial void OnMemoryConflictStrategyKeyChanged(string value)
    {
        OnPropertyChanged(nameof(IsConflictReference));
        OnPropertyChanged(nameof(IsConflictMerge));
        OnPropertyChanged(nameof(IsConflictSeparate));
    }

    partial void OnIsMemoryPreviewVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(MemoryPreviewToggleLabel));
        OnPropertyChanged(nameof(EffectiveMemoryPreviewText));
    }

    // --- Commands ---
    [RelayCommand] private void ShowSkillsTab() => ActiveTabKey = "skills";
    [RelayCommand] private void ShowMemoryTab() => ActiveTabKey = "memory";
    [RelayCommand] private void DismissFeedback() => FeedbackMessage = null;
    [RelayCommand] private void DismissError() => ErrorMessage = null;

    [RelayCommand]
    private void ToggleImportPanel()
    {
        IsImportPanelOpen = !IsImportPanelOpen;
        if (IsImportPanelOpen)
        {
            ErrorMessage = null;
        }
    }

    [RelayCommand]
    private void CloseImportPanel() => IsImportPanelOpen = false;

    [RelayCommand]
    private void ClearFilter()
    {
        SearchQuery = "";
        ScopeFilterKey = "all";
    }

    [RelayCommand]
    private async Task BrowseLocalFolderAsync()
    {
        if (_pathPicker is null) return;
        var chosen = await _pathPicker.PickAsync(folder: true, PluginText.Get("选择技能目录", "Choose Skill Folder"));
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            ImportPathInput = chosen;
        }
    }

    [RelayCommand]
    private async Task BrowseLocalArchiveAsync()
    {
        if (_pathPicker is null) return;
        var chosen = await _pathPicker.PickAsync(folder: false, PluginText.Get("选择技能 ZIP 或 SKILL.md", "Choose Skill ZIP or SKILL.md"));
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            ImportPathInput = chosen;
        }
    }

    [RelayCommand]
    public void RefreshSkills()
    {
        var previousSlug = SelectedSkill?.Slug;
        var previousScope = SelectedSkill?.Scope;

        _allSkills.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _skills.ListSkills(CurrentProjectRoot))
        {
            seen.Add($"{entry.Scope}:{entry.Slug}");
            _allSkills.Add(new SkillListItemViewModel(entry));
        }

        if (Composition.AppHost.Services?.GetService(typeof(PluginAgentBridge)) is PluginAgentBridge pluginAgents)
        {
            foreach (var entry in pluginAgents.ListBundledSkills())
            {
                if (seen.Add($"{entry.Scope}:{entry.Slug}"))
                {
                    _allSkills.Add(new SkillListItemViewModel(entry));
                }
            }
        }

        ApplySkillFilter();

        if (previousSlug is not null)
        {
            SelectedSkill = _allSkills.FirstOrDefault(s =>
                string.Equals(s.Slug, previousSlug, StringComparison.OrdinalIgnoreCase) &&
                s.Scope == previousScope);
        }

        if (IsEditingSkill)
        {
            RefreshTargetRows();
        }
    }

    [RelayCommand]
    private void StartNewSkill()
    {
        IsImportPanelOpen = false;
        SelectedSkill = null;
        IsNewSkillDraft = true;
        EditorName = "";
        EditorDescription = "";
        EditorVersion = "1.0.0";
        EditorScopeKey = ScopeFilterKey == "project" && HasCurrentProject ? "project" : "global";
        EditorBody = PluginText.Get(
            "# 使用规范\n\n- 在此处描述该技能的触发条件、执行步骤与输出要求。\n",
            "# Guidelines\n\n- Describe when to use this skill, key steps, and expected output.\n");
        FeedbackMessage = null;
        ErrorMessage = null;
        IsEditingSkill = true;
        RefreshTargetRows();
    }

    [RelayCommand]
    private void StartFromTemplate(SkillStarterTemplate? template)
    {
        if (template is null) return;
        IsImportPanelOpen = false;
        SelectedSkill = null;
        IsNewSkillDraft = true;
        EditorName = template.Slug;
        EditorDescription = template.Description;
        EditorVersion = "1.0.0";
        EditorScopeKey = ScopeFilterKey == "project" && HasCurrentProject ? "project" : "global";
        EditorBody = template.Body;
        FeedbackMessage = null;
        ErrorMessage = null;
        IsEditingSkill = true;
        RefreshTargetRows();
    }

    [RelayCommand]
    public void OpenSkillEditor(SkillListItemViewModel? item)
    {
        if (item is null) return;
        IsImportPanelOpen = false;
        SelectedSkill = item;
        IsNewSkillDraft = false;
        EditorName = item.Entry.Slug;
        EditorDescription = item.Entry.Description;
        EditorVersion = item.Entry.Version;
        EditorScopeKey = item.Entry.Scope == SkillInstallScope.ProjectLocal && HasCurrentProject ? "project" : "global";
        EditorBody = item.Entry.Body;
        FeedbackMessage = null;
        ErrorMessage = null;
        IsEditingSkill = true;
        RefreshTargetRows();
    }

    [RelayCommand]
    private void CloseSkillEditor()
    {
        IsEditingSkill = false;
        IsNewSkillDraft = false;
        ErrorMessage = null;
    }

    [RelayCommand]
    private void SelectDetectedTargets()
    {
        var slug = SelectedSkill?.Entry.Slug ?? SkillMarkdownCodec.NormalizeSlug(EditorName);
        var scope = SelectedSkill?.Entry.Scope ?? EditorScope;
        if (scope == SkillInstallScope.ProjectLocal && !HasCurrentProject) scope = SkillInstallScope.UserGlobal;

        var statuses = _skills.InspectTargetsForSkill(slug, scope, CurrentProjectRoot)
            .ToDictionary(s => s.Spec.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var row in TargetRows)
        {
            if (statuses.TryGetValue(row.TargetId, out var st))
            {
                row.IsSelected = st.AgentRootDetected || !string.IsNullOrWhiteSpace(st.InstalledVersion);
            }
        }
        NotifyTargetSelectionChanged();
    }

    [RelayCommand]
    public void SaveCurrentSkill()
    {
        SaveCurrentSkillCore();
    }

    [RelayCommand]
    public async Task SaveAndSyncSkillAsync()
    {
        if (IsBusy) return;
        var saved = SaveCurrentSkillCore();
        if (saved is null) return;

        var selectedIds = TargetRows.Where(r => r.IsSelected).Select(r => r.TargetId).ToList();
        if (selectedIds.Count == 0)
        {
            FeedbackMessage = PluginText.Get(
                $"已保存技能「{saved.Slug}」。",
                $"Saved skill '{saved.Slug}'.");
            IsEditingSkill = false;
            return;
        }

        IsBusy = true;
        try
        {
            var batch = await _skills.SyncSkillToTargetsAsync(
                saved.Slug,
                saved.Scope,
                selectedIds,
                CurrentProjectRoot);

            RefreshSkills();
            SelectedSkill = _allSkills.FirstOrDefault(s => s.Slug == saved.Slug && s.Scope == saved.Scope);
            FeedbackMessage = batch.FailedCount == 0
                ? PluginText.Get(
                    $"已保存并同步「{saved.Slug}」到 {batch.SucceededCount} 个智能体目录。",
                    $"Saved and synced '{saved.Slug}' to {batch.SucceededCount} agent target(s).")
                : PluginText.Get(
                    $"已保存「{saved.Slug}」，同步完成（成功 {batch.SucceededCount}，失败 {batch.FailedCount}）。",
                    $"Saved '{saved.Slug}'. Sync finished: {batch.SucceededCount} succeeded, {batch.FailedCount} failed.");
            IsEditingSkill = false;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task QuickSyncSkillAsync(SkillListItemViewModel? item)
    {
        if (item is null || IsBusy) return;
        if (item.Entry.SyncedTargetIds.Count == 0)
        {
            OpenSkillEditor(item);
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var batch = await _skills.SyncSkillToTargetsAsync(
                item.Entry.Slug,
                item.Entry.Scope,
                item.Entry.SyncedTargetIds,
                CurrentProjectRoot);

            RefreshSkills();
            FeedbackMessage = batch.FailedCount == 0
                ? PluginText.Get(
                    $"已重新同步「{item.Entry.Slug}」到 {batch.SucceededCount} 个智能体目录。",
                    $"Re-synced '{item.Entry.Slug}' to {batch.SucceededCount} agent target(s).")
                : PluginText.Get(
                    $"同步完成：成功 {batch.SucceededCount}，失败 {batch.FailedCount}。",
                    $"Sync finished: {batch.SucceededCount} succeeded, {batch.FailedCount} failed.");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteSelectedSkillAsync()
    {
        if (SelectedSkill is null || SelectedSkill.IsBuiltin) return;
        var target = SelectedSkill.Entry;
        if (_dialogs is not null)
        {
            var ok = await _dialogs.ConfirmAsync(
                PluginText.Get("删除技能", "Delete Skill"),
                PluginText.Get(
                    $"确定删除技能「{target.Slug}」并清理其已同步的智能体副本吗？",
                    $"Delete skill '{target.Slug}' and remove its synced copies from agent directories?"),
                PluginText.Get("删除", "Delete"),
                isDanger: true);
            if (!ok) return;
        }

        _skills.DeleteSkill(target.Slug, target.Scope, CurrentProjectRoot, removeFromTargets: true);
        SelectedSkill = null;
        IsEditingSkill = false;
        IsNewSkillDraft = false;
        RefreshSkills();
        FeedbackMessage = PluginText.Get($"已删除技能「{target.Slug}」。", $"Deleted skill '{target.Slug}'.");
    }

    [RelayCommand]
    public async Task ImportFromPathAsync()
    {
        if (string.IsNullOrWhiteSpace(ImportPathInput) || IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var scope = ScopeFilterKey == "project" && HasCurrentProject
                ? SkillInstallScope.ProjectLocal
                : SkillInstallScope.UserGlobal;
            var res = await _skills.ImportFromPathAsync(ImportPathInput, scope, CurrentProjectRoot);
            if (!res.Succeeded || res.Skill is null)
            {
                ErrorMessage = res.Error ?? PluginText.Get("导入技能失败。", "Failed to import skill.");
                return;
            }
            ImportPathInput = "";
            IsImportPanelOpen = false;
            RefreshSkills();
            var imported = _allSkills.FirstOrDefault(s => s.Slug == res.Skill.Slug && s.Scope == res.Skill.Scope);
            if (imported is not null)
            {
                OpenSkillEditor(imported);
            }
            FeedbackMessage = PluginText.Get(
                $"已导入「{res.Skill.Slug}」，请确认正文后选择需要同步的智能体。",
                $"Imported '{res.Skill.Slug}'. Review its instructions and select agent targets to sync.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ImportFromUrlAsync()
    {
        if (string.IsNullOrWhiteSpace(RemoteUrlInput) || IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var scope = ScopeFilterKey == "project" && HasCurrentProject
                ? SkillInstallScope.ProjectLocal
                : SkillInstallScope.UserGlobal;
            var res = await _skills.ImportFromRemoteUrlAsync(RemoteUrlInput, scope, CurrentProjectRoot, RemoteSha256Input);
            if (!res.Succeeded || res.Skill is null)
            {
                ErrorMessage = res.Error ?? PluginText.Get("远程安装技能失败。", "Failed to install remote skill.");
                return;
            }
            RemoteUrlInput = "";
            RemoteSha256Input = "";
            IsImportPanelOpen = false;
            RefreshSkills();
            var imported = _allSkills.FirstOrDefault(s => s.Slug == res.Skill.Slug && s.Scope == res.Skill.Scope);
            if (imported is not null)
            {
                OpenSkillEditor(imported);
            }
            FeedbackMessage = PluginText.Get(
                $"已校验并导入远程技能「{res.Skill.Slug}」，请审阅正文后再同步。",
                $"Verified and imported remote skill '{res.Skill.Slug}'. Review before syncing.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SyncSelectedSkillToTargetsAsync()
    {
        if (SelectedSkill is null || IsBusy) return;
        var selectedIds = TargetRows.Where(r => r.IsSelected).Select(r => r.TargetId).ToList();
        if (selectedIds.Count == 0)
        {
            ErrorMessage = PluginText.Get("请至少勾选一个目标智能体目录。", "Select at least one target agent directory.");
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var batch = await _skills.SyncSkillToTargetsAsync(
                SelectedSkill.Entry.Slug,
                SelectedSkill.Entry.Scope,
                selectedIds,
                CurrentProjectRoot);

            RefreshSkills();
            FeedbackMessage = batch.FailedCount == 0
                ? PluginText.Get(
                    $"已将「{SelectedSkill.Entry.Slug}」同步到 {batch.SucceededCount} 个智能体目录。",
                    $"Synced '{SelectedSkill.Entry.Slug}' to {batch.SucceededCount} agent target(s).")
                : PluginText.Get(
                    $"同步完成：成功 {batch.SucceededCount}，失败 {batch.FailedCount}。",
                    $"Sync finished: {batch.SucceededCount} succeeded, {batch.FailedCount} failed.");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Memory commands ---
    [RelayCommand]
    private void SelectConflictStrategy(string? strategy)
    {
        if (!string.IsNullOrWhiteSpace(strategy))
        {
            MemoryConflictStrategyKey = strategy;
        }
    }

    [RelayCommand]
    private void ToggleMemoryPreview()
    {
        IsMemoryPreviewVisible = !IsMemoryPreviewVisible;
    }

    [RelayCommand]
    public void RefreshMemory()
    {
        var state = _memory.Inspect(CurrentProjectRoot);
        GlobalMemoryContent = state.GlobalContent;
        ProjectMemoryContent = state.ProjectContent;
        HasExistingUserAgentsMd = state.HasExistingUserAgentsMd;
        ExistingAgentsMdReferencesOctopus = state.ExistingAgentsMdReferencesOctopus;
        HasClaudeMd = state.HasClaudeMd;
        MemoryStatusSummary = !HasCurrentProject
            ? PluginText.Get("保存将更新全局共享记忆。", "Saving updates global shared memory.")
            : state.HasExistingUserAgentsMd
                ? (state.ExistingAgentsMdReferencesOctopus
                    ? PluginText.Get("现有 AGENTS.md 已引用 .octopus/memory.md。", "Existing AGENTS.md already references .octopus/memory.md.")
                    : PluginText.Get("现有 AGENTS.md 为手写文件，保存时将按所选策略安全处理。", "User-authored AGENTS.md will be handled safely using the selected mode."))
                : PluginText.Get("保存时将自动同步 .octopus/memory.md、AGENTS.md 与 CLAUDE.md。", "Saving syncs .octopus/memory.md, AGENTS.md, and CLAUDE.md.");
        OnPropertyChanged(nameof(ShowUserAgentsMdNotice));
        OnPropertyChanged(nameof(EffectiveMemoryPreviewText));
    }

    [RelayCommand]
    public void SaveAndSyncMemory()
    {
        ErrorMessage = null;
        FeedbackMessage = null;
        var res = _memory.SaveAndSync(CurrentProjectRoot, GlobalMemoryContent, ProjectMemoryContent, MemoryConflictStrategy);
        if (res.Succeeded)
        {
            RefreshMemory();
            FeedbackMessage = res.Summary;
        }
        else
        {
            ErrorMessage = res.Error ?? res.Summary;
        }
    }

    // --- Private helpers ---
    private SkillLibraryEntry? SaveCurrentSkillCore()
    {
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var saved = _skills.SaveSkill(new SkillSaveRequest(
                EditorName,
                EditorDescription,
                EditorVersion,
                EditorBody,
                EditorScope,
                CurrentProjectRoot,
                SelectedSkill?.Entry.Source ?? "local"));

            IsNewSkillDraft = false;
            RefreshSkills();
            SelectedSkill = _allSkills.FirstOrDefault(s => s.Slug == saved.Slug && s.Scope == saved.Scope);
            FeedbackMessage = PluginText.Get($"已保存技能「{saved.Slug}」。", $"Saved skill '{saved.Slug}'.");
            return saved;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return null;
        }
    }

    private void ApplySkillFilter()
    {
        Skills.Clear();
        var query = (SearchQuery ?? "").Trim();
        foreach (var item in _allSkills)
        {
            if (ScopeFilterKey == "global" && item.Scope != SkillInstallScope.UserGlobal) continue;
            if (ScopeFilterKey == "project" && item.Scope != SkillInstallScope.ProjectLocal) continue;
            if (query.Length > 0 &&
                !item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Slug.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            Skills.Add(item);
        }

        OnPropertyChanged(nameof(HasAnySkills));
        OnPropertyChanged(nameof(ShowOverviewToolbar));
        OnPropertyChanged(nameof(ShowEmptySkills));
        OnPropertyChanged(nameof(ShowFilteredEmpty));
        OnPropertyChanged(nameof(ShowSkillsList));
    }

    private void RefreshTargetRows()
    {
        TargetRows.Clear();
        var slug = SelectedSkill?.Entry.Slug ?? SkillMarkdownCodec.NormalizeSlug(EditorName);
        var scope = EditorScope;
        if (scope == SkillInstallScope.ProjectLocal && !HasCurrentProject) scope = SkillInstallScope.UserGlobal;

        foreach (var status in _skills.InspectTargetsForSkill(slug, scope, CurrentProjectRoot))
        {
            var selected = status.InstalledVersion is not null || (IsNewSkillDraft && status.Spec.DefaultSelected);
            TargetRows.Add(new SkillTargetRowViewModel(status, selected, NotifyTargetSelectionChanged));
        }

        NotifyTargetSelectionChanged();
    }

    private void NotifyTargetSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedTargetsCount));
        OnPropertyChanged(nameof(ShowSaveOnlyButton));
        OnPropertyChanged(nameof(TargetSelectionCounter));
        OnPropertyChanged(nameof(PrimarySaveButtonLabel));
    }

    private static string FormatCharCount(string? text)
    {
        var len = (text ?? "").Trim().Length;
        if (len == 0) return PluginText.Get("未填写", "Empty");
        return PluginText.Get($"{len} 字", $"{len} chars");
    }

    private static IReadOnlyList<SkillStarterTemplate> BuildStarterTemplates() =>
    [
        new(
            "commit-conventions",
            PluginText.Get("提交规范", "Commit Conventions"),
            PluginText.Get("统一 Git commit 格式与提交前检查", "Conventional commits & pre-commit checks"),
            "commit-conventions",
            PluginText.Get("遵循 Conventional Commits 规范并在提交前运行必要测试。", "Follow Conventional Commits and run required checks before committing."),
            PluginText.Get(
                "# 提交规范\n\n- 提交信息使用 `type(scope): summary` 格式（如 `feat`, `fix`, `refactor`, `docs`）。\n- 每次提交只包含一个清晰主题。\n- 提交前运行相关单元测试并确认无警告或失败。\n",
                "# Commit Conventions\n\n- Use `type(scope): summary` format (`feat`, `fix`, `refactor`, `docs`).\n- Keep each commit focused on a single logical change.\n- Run relevant unit tests before committing.\n")),
        new(
            "code-review",
            PluginText.Get("代码审查清单", "Code Review Checklist"),
            PluginText.Get("从正确性、边界条件与可维护性审阅变更", "Review changes for correctness, edge cases, and clarity"),
            "code-review",
            PluginText.Get("按固定维度审查代码变更，给出可执行的精炼反馈。", "Review code diffs systematically with concise, actionable feedback."),
            PluginText.Get(
                "# 代码审查清单\n\n1. **正确性**：检查空值、并发竞争、资源释放与错误处理。\n2. **安全性**：校验用户输入，避免路径穿越、命令注入或敏感信息泄露。\n3. **简洁性**：优先清晰直观的实现，避免过度抽象。\n",
                "# Code Review Checklist\n\n1. **Correctness**: Verify null handling, concurrency, resource disposal, and error paths.\n2. **Security**: Validate inputs and prevent path traversal, injection, or secret leaks.\n3. **Clarity**: Prefer simple, maintainable implementations over unnecessary abstraction.\n")),
    ];
}
