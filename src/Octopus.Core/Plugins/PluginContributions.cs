namespace Octopus.Core.Plugins;

/// <summary>
/// What a plugin adds to Octopus (<c>contributes</c>, design/plugins/03-清单与生命周期.md §3). Declarative contributions
/// work without running any plugin code; the others name a provider that the plugin registers in <c>activate()</c>.
/// Ids are the plugin id or start with it plus a dot.
/// </summary>
public sealed class PluginContributions
{
    public static readonly PluginContributions Empty = new();

    // ---- declarative

    public IReadOnlyList<ThemeContribution> Themes { get; init; } = [];
    public IReadOnlyList<IconThemeContribution> IconThemes { get; init; } = [];
    /// <summary>Agent definition files, same schema as <c>&lt;data&gt;/agents/*.json</c>.</summary>
    public IReadOnlyList<string> Agents { get; init; } = [];
    public IReadOnlyList<AgentFeaturesContribution> AgentFeatures { get; init; } = [];
    public IReadOnlyList<PromptContribution> Prompts { get; init; } = [];
    public IReadOnlyList<AgentPresetContribution> AgentPresets { get; init; } = [];
    public IReadOnlyList<TerminalProfileContribution> TerminalProfiles { get; init; } = [];
    public IReadOnlyList<TerminalLinkContribution> TerminalLinks { get; init; } = [];
    public IReadOnlyList<KeybindingContribution> Keybindings { get; init; } = [];
    /// <summary>Menu location (<c>launcher</c>, <c>explorer/context</c>…) → entries.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<MenuEntryContribution>> Menus { get; init; } = new Dictionary<string, IReadOnlyList<MenuEntryContribution>>();
    public IReadOnlyList<ConfigurationProperty> Configuration { get; init; } = [];
    public IReadOnlyList<LanguageContribution> Languages { get; init; } = [];
    /// <summary>Declarative workbench layout presets bundled by a plugin (zero code required).</summary>
    public IReadOnlyList<LayoutPresetContribution> LayoutPresets { get; init; } = [];
    /// <summary>Agent skill directories or <c>SKILL.md</c> files bundled by a plugin (zero code required).</summary>
    public IReadOnlyList<SkillContribution> Skills { get; init; } = [];

    // ---- need code

    public IReadOnlyList<CommandContribution> Commands { get; init; } = [];
    public IReadOnlyList<ViewContribution> Views { get; init; } = [];
    public IReadOnlyList<EditorContribution> Editors { get; init; } = [];
    public IReadOnlyList<PanelContribution> Panels { get; init; } = [];
    public IReadOnlyList<NamedContribution> SidebarSections { get; init; } = [];
    /// <summary>Full primary-sidebar layout providers contributed by plugins (e.g. Codex-style or custom navigation).</summary>
    public IReadOnlyList<SidebarLayoutContribution> SidebarLayouts { get; init; } = [];
    /// <summary>Bottom status bar items contributed by plugins (e.g. live TPS / cache hit rate telemetry).</summary>
    public IReadOnlyList<StatusBarContribution> StatusBar { get; init; } = [];
    public IReadOnlyList<NamedContribution> Indicators { get; init; } = [];
    public IReadOnlyList<UsageProviderContribution> UsageProviders { get; init; } = [];
    public IReadOnlyList<NamedContribution> TaskProviders { get; init; } = [];
    public IReadOnlyList<NamedContribution> StatusProviders { get; init; } = [];
    /// <summary>In-process JS MCP tools hosted by Octopus's unified <c>octopus-plugins</c> loopback MCP gateway.</summary>
    public IReadOnlyList<McpToolContribution> McpTools { get; init; } = [];
    /// <summary>External stdio/HTTP/SSE MCP servers injected when launching matching agents (static or dynamically resolved).</summary>
    public IReadOnlyList<McpServerContribution> McpServers { get; init; } = [];
    /// <summary>Custom <c>@mention</c> context providers wired into the Agent GUI composer.</summary>
    public IReadOnlyList<ContextProviderContribution> ContextProviders { get; init; } = [];
    /// <summary>Pre-launch hooks that augment agent sessions with dynamic MCP servers, instructions, or env vars.</summary>
    public IReadOnlyList<NamedContribution> LaunchContributors { get; init; } = [];
    /// <summary>Tool-approval guardrail/audit hooks evaluated before an agent executes a privileged tool.</summary>
    public IReadOnlyList<NamedContribution> ApprovalHooks { get; init; } = [];

    /// <summary>True when the plugin has nothing that needs its code to run.</summary>
    public bool IsDeclarativeOnly =>
        Commands.Count == 0 && Views.Count == 0 && Editors.Count == 0 && Panels.Count == 0 && SidebarSections.Count == 0
        && SidebarLayouts.Count == 0 && StatusBar.Count == 0
        && Indicators.Count == 0 && UsageProviders.Count == 0 && TaskProviders.Count == 0 && StatusProviders.Count == 0
        && McpTools.Count == 0 && ContextProviders.Count == 0 && LaunchContributors.Count == 0 && ApprovalHooks.Count == 0
        && !McpServers.Any(s => s.Dynamic);
}

public enum ThemeAppearance
{
    Light,
    Dark,
}

/// <summary>A color theme file (design/plugins/07-主题.md).</summary>
public sealed record ThemeContribution(string Id, string Label, ThemeAppearance Appearance, string Path, PluginLocalized Localized);

public sealed record IconThemeContribution(string Id, string Label, string Path, PluginLocalized Localized);

/// <summary>Extra <c>features[]</c> or <c>env.known[]</c> entries for an existing agent, from a file.</summary>
public sealed record AgentFeaturesContribution(string Agent, string Path);

/// <summary>A prompt template offered next to the prompt box. Variables: <c>{file}</c>, <c>{selection}</c>, <c>{project}</c>…</summary>
public sealed record PromptContribution(string Id, string Title, string? Description, string Text, IReadOnlyList<string> Agents, PluginLocalized Localized);

/// <summary>A named launch: agent with model, effort and an optional prompt template.</summary>
public sealed record AgentPresetContribution(string Id, string Title, string Agent, string? Model, string? Effort, string? Prompt, PluginLocalized Localized);

/// <summary>A named terminal start: command, arguments, environment, directory relative to the project.</summary>
public sealed record TerminalProfileContribution(
    string Id,
    string Title,
    string? Icon,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    string? Cwd,
    PluginLocalized Localized);

public enum TerminalLinkKind
{
    File,
    Url,
}

/// <summary>A regular expression over terminal lines that becomes a link (run by the host, never by plugin code).</summary>
public sealed record TerminalLinkContribution(string Pattern, TerminalLinkKind Kind, string Template);

/// <summary>A default key for a command. <c>Mac</c> and <c>Other</c> use the <c>cmd+shift+e</c> notation.</summary>
public sealed record KeybindingContribution(string Command, string? Mac, string? Other, string? When);

public sealed record MenuEntryContribution(string Command, string? When, string? Group, int Order);

/// <summary>A setting of the plugin, rendered by the same field view models as the agent settings.</summary>
/// <param name="DefaultJson">The default value as JSON text; null when there is none.</param>
public sealed record ConfigurationProperty(
    string Key,
    ConfigurationType Type,
    string Label,
    string? Description,
    string? DefaultJson,
    IReadOnlyList<string> Options,
    PluginLocalized Localized);

public enum ConfigurationType
{
    String,
    Text,
    Bool,
    Number,
    Enum,
    File,
    List,
    Secret,
    /// <summary>
    /// A command line only the user enters (in Settings → Plugins). The plugin can neither read nor change it; it can
    /// only ask the host to run it and gets the output (<c>config.runCommand</c>). Used for user-defined data sources.
    /// </summary>
    Command,
}

/// <summary>An interface translation of Octopus itself (an XLIFF file).</summary>
public sealed record LanguageContribution(string Language, string Path);

public sealed record CommandContribution(string Id, string Title, string? Icon, string? Category, PluginLocalized Localized);

public enum ViewSingleton
{
    None,
    Project,
    App,
}

/// <summary>A plugin tab type (design/plugins/06-标签与渲染.md §3).</summary>
public sealed record ViewContribution(string Id, string Title, string? Icon, bool Launcher, ViewSingleton Singleton, bool Restore, PluginLocalized Localized);

public enum EditorPriority
{
    /// <summary>Becomes the default way to open matching files.</summary>
    Default,
    /// <summary>Only listed under "Open with".</summary>
    Option,
}

public enum FileAccessKind
{
    Read,
    ReadWrite,
}

/// <summary>A way to open files (design/plugins/06-标签与渲染.md §2).</summary>
/// <param name="Selector">File name or project-relative globs such as <c>*.csv</c> or <c>**/data/*.txt</c>.</param>
public sealed record EditorContribution(
    string Id,
    string Title,
    string? Icon,
    IReadOnlyList<string> Selector,
    EditorPriority Priority,
    FileAccessKind Access,
    long? MaxSize,
    bool Binary,
    PluginLocalized Localized);

/// <summary>When a right-panel tab contributed by a plugin is eligible to appear.</summary>
public enum PanelScope
{
    /// <summary>Only while a project is open.</summary>
    Project,
    /// <summary>Available for the active device even when no project is open.</summary>
    Device,
    /// <summary>Always available regardless of device or project.</summary>
    Global,
}

/// <summary>A right-panel tab contributed by a plugin (shown alongside Files, Git, Tunnels and Sessions).</summary>
public sealed record PanelContribution(
    string Id,
    string Title,
    string? Icon,
    PanelScope Scope,
    string? When,
    int Order,
    PluginLocalized Localized);

/// <summary>A contribution that only needs an id, a title and an icon in the manifest (indicators, providers…).</summary>
public sealed record NamedContribution(string Id, string? Title, string? Icon, PluginLocalized Localized);

public sealed record UsageProviderContribution(string Id, string Agent);

/// <summary>A full primary-sidebar layout provider contributed by a plugin (<c>contributes.sidebarLayouts</c>).</summary>
public sealed record SidebarLayoutContribution(
    string Id,
    string Title,
    string? Description,
    string? Icon,
    bool HideActivityBar,
    PluginLocalized Localized);

public enum StatusBarAlignment
{
    Left,
    Right,
}

/// <summary>A bottom status bar item contributed by a plugin (<c>contributes.statusBar</c>).</summary>
public sealed record StatusBarContribution(
    string Id,
    string Title,
    string? Icon,
    StatusBarAlignment Alignment,
    int Order,
    PluginLocalized Localized);

/// <summary>A declarative workbench layout preset bundled by a plugin (<c>contributes.layoutPresets</c>).</summary>
public sealed record LayoutPresetContribution(
    string Id,
    string Title,
    string? Description,
    bool ShowActivityBar,
    string SidebarMode,
    bool ShowRightPanel,
    bool ShowStatusBar,
    IReadOnlyList<string> SidebarSections,
    PluginLocalized Localized);

/// <summary>An Agent Skill folder (containing <c>SKILL.md</c>) bundled inside a plugin (<c>contributes.skills</c>).</summary>
public sealed record SkillContribution(
    string Id,
    string Name,
    string? Description,
    string Path,
    PluginLocalized Localized);

/// <summary>A JS-implemented MCP tool hosted by Octopus's unified <c>octopus-plugins</c> MCP gateway (<c>contributes.mcpTools</c>).</summary>
public sealed record McpToolContribution(
    string Id,
    string Name,
    string Description,
    string? InputSchemaJson,
    IReadOnlyList<string> Agents,
    string? When,
    PluginLocalized Localized);

/// <summary>An external or dynamically-resolved MCP server injected when launching agents (<c>contributes.mcpServers</c>).</summary>
public sealed record McpServerContribution(
    string Id,
    string Name,
    string Transport,
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    string? Url,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<string> Agents,
    string? When,
    bool Dynamic,
    PluginLocalized Localized);

/// <summary>A custom <c>@mention</c> context provider wired into the Agent composer (<c>contributes.contextProviders</c>).</summary>
public sealed record ContextProviderContribution(
    string Id,
    string Trigger,
    string Title,
    string? Description,
    string? Icon,
    PluginLocalized Localized);
