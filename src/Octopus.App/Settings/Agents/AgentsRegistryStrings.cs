using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Agents;

/// <summary>Bilingual UI strings for ACP Registry discovery and installation (kept separate from .xlf resources).</summary>
internal static class AgentsRegistryStrings
{
    private static bool IsZh =>
        ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(string zh, string en) => IsZh ? zh : en;

    public static string RegistryButton => Get("ACP 注册表", "ACP Registry");

    public static string SectionTitle => Get("ACP 注册表发现", "ACP Registry");

    public static string SectionSubtitle => Get(
        "从官方 ACP Registry 浏览并一键添加与安装兼容当前平台的智能体适配器。",
        "Browse the official ACP Registry and add/install compatible agent adapters in one click.");

    public static string SearchPlaceholder => Get("按名称或描述搜索 ACP 智能体…", "Search ACP agents by name or description…");

    public static string CompatibleOnlyLabel => Get("仅显示兼容当前平台", "Compatible with this platform only");

    public static string RefreshText => Get("刷新", "Refresh");

    public static string LoadingText => Get("正在获取 ACP 注册表…", "Loading ACP Registry…");

    public static string EmptyText => Get("没有匹配的 ACP 注册表条目。", "No matching ACP Registry entries.");

    public static string OfflineBannerTitle => Get("ACP 注册表当前不可用", "ACP Registry is currently unavailable");

    public static string OfflineBannerBody(string? error) => string.IsNullOrWhiteSpace(error)
        ? Get(
            "无法连接远程注册表，且本地无可用缓存。已配置智能体与「添加智能体」手动创建仍可正常使用。",
            "Could not reach the remote registry and no local cache is available. Configured agents and custom \"Add Agent\" creation still work normally.")
        : Get(
            $"无法连接远程注册表（{error}），且本地无可用缓存。已配置智能体与「添加智能体」手动创建仍可正常使用。",
            $"Could not reach the remote registry ({error}), and no local cache is available. Configured agents and custom \"Add Agent\" creation still work normally.");

    public static string CachedFallbackTitle => Get("当前显示本地缓存的注册表数据", "Showing cached ACP Registry entries");

    public static string CachedFallbackBody(string? error) => string.IsNullOrWhiteSpace(error)
        ? Get(
            "远程注册表不可达，已回退到上次成功拉取的本地缓存；已有智能体启动不受影响。",
            "The live registry could not be reached, so cached entries are shown; launching existing agents is unaffected.")
        : Get(
            $"远程注册表不可达（{error}），已回退到上次成功拉取的本地缓存；已有智能体启动不受影响。",
            $"The live registry could not be reached ({error}), so cached entries are shown; launching existing agents is unaffected.");

    public static string DistBinary(string? target) => string.IsNullOrWhiteSpace(target)
        ? Get("独立二进制", "Binary")
        : Get($"独立二进制 ({target})", $"Binary ({target})");

    public static string DistBinaryTargets(IReadOnlyCollection<string> targets) => targets.Count == 0
        ? Get("独立二进制", "Binary")
        : Get($"独立二进制 ({string.Join(", ", targets)})", $"Binary ({string.Join(", ", targets)})");

    public static string DistNpx => "npm / npx";

    public static string DistUvx => "uvx (Python)";

    public static string DistUnsupported => Get("未提供受支持的分发包", "Unsupported distribution");

    public static string RuntimeLabelPrefix => Get("运行环境：", "Runtime: ");

    public static string DistributionLabelPrefix => Get("发布类型：", "Distribution: ");

    public static string RuntimeNone => Get("无需额外运行时（独立二进制）", "None (standalone binary)");

    public static string RuntimeNode => "Node.js (npm / npx)";

    public static string RuntimePython => "Python (uv / uvx)";

    public static string RuntimeUnavailableForHost(string? target) => string.IsNullOrWhiteSpace(target)
        ? Get("当前平台不支持此二进制包", "No binary package for this platform")
        : Get($"当前平台（{target}）无匹配二进制包", $"No binary package for {target}");

    public static string CompatibleBadge => Get("兼容", "Compatible");

    public static string IncompatibleBadge => Get("平台不兼容", "Incompatible");

    public static string AddedBadge => Get("已添加", "Added");

    public static string OpenProjectUrl => Get("打开项目主页", "Open project URL");

    public static string AddAndInstallButton => Get("添加并安装", "Add & Install");

    public static string UpdateAndInstallButton => Get("更新并安装", "Update & Install");

    public static string InstallingButton => Get("安装中…", "Installing…");

    public static string IncompatibleButton => Get("不兼容", "Incompatible");

    public static string AddedFeedback(string name, string id) => Get(
        $"已将「{name}」保存为智能体（{id}）并完成配置。",
        $"Added and configured \"{name}\" ({id}).");

    public static string UpdatedFeedback(string name, string id) => Get(
        $"已更新智能体「{name}」（{id}）。",
        $"Updated agent \"{name}\" ({id}).");

    public static string InstallBinaryMissingError(string name) => Get(
        $"未能从归档中定位「{name}」的可执行文件，或注册表条目缺少当前平台归档。",
        $"Could not locate an executable for \"{name}\" in the downloaded archive, or no archive was found for this platform.");

    public static string MissingNodeRuntimeError => Get(
        "此条目需要 Node.js（npm / npx），但未在 PATH 中找到。",
        "This entry requires Node.js (npm / npx), which was not found on PATH.");

    public static string MissingUvxRuntimeError => Get(
        "此条目需要 Python uv（uvx），但未在 PATH 中找到。",
        "This entry requires Python uv (uvx), which was not found on PATH.");

    public static string ConflictTitle(string agentName) => Get(
        $"智能体「{agentName}」已存在",
        $"Agent \"{agentName}\" already exists");

    public static string ConflictDescription(string agentName, string candidateId, string existingId, string existingName) => Get(
        $"本地目录中已存在同 ID 或同名的智能体定义「{existingName}」（ID: {existingId}）。请选择覆盖更新现有定义，或另存为新智能体（目标 ID: {candidateId}）。",
        $"An agent definition with a matching ID or name already exists: \"{existingName}\" (ID: {existingId}). Choose whether to update the existing definition or save \"{agentName}\" as a new agent.");

    public static string ConflictCancel => Get("取消", "Cancel");

    public static string ConflictSaveAsNew => Get("另存为新智能体", "Save as new");

    public static string ConflictUpdateExisting => Get("更新现有定义", "Update existing");

    public static string IncompatibleError(string? target) => string.IsNullOrWhiteSpace(target)
        ? Get("该条目与当前操作系统/架构不兼容。", "This entry is not compatible with the current OS/architecture.")
        : Get($"该条目不支持当前平台（{target}）。", $"This entry does not support the current platform ({target}).");

    public static string StoreUnavailableError => Get(
        "当前无法写入智能体定义文件。",
        "Agent definition storage is not available.");

    public static string InstallerUnavailableError => Get(
        "当前无法初始化 ACP 适配器安装器。",
        "ACP adapter installer is not available.");
}
