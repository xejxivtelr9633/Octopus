using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Shell;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>One toolbar action button/popover contributed inside Agent GUI composer cards (<c>contributes.composerActions</c>).</summary>
public sealed class AwPluginComposerAction
{
    private readonly Lock _gate = new();
    private string? _text;
    private string? _icon;
    private string? _tooltip;
    private string? _level;
    private bool _isShown = true;

    public AwPluginComposerAction(PluginHost plugin, string id, int order, string? icon, string? tooltip)
    {
        Plugin = plugin;
        Id = id;
        Order = order;
        _icon = icon;
        _tooltip = tooltip;
    }

    public PluginHost Plugin { get; }

    public string Id { get; }

    public int Order { get; }

    public string? Text
    {
        get { lock (_gate) return _text; }
    }

    public string? Icon
    {
        get { lock (_gate) return _icon; }
    }

    public string? Tooltip
    {
        get { lock (_gate) return _tooltip; }
    }

    public string? Level
    {
        get { lock (_gate) return _level; }
    }

    public bool IsShown
    {
        get { lock (_gate) return _isShown; }
    }

    public event EventHandler? Updated;

    internal void ApplyUpdate(JsonObject state)
    {
        var changed = false;
        lock (_gate)
        {
            if (state.ContainsKey("text"))
            {
                var v = Trim(AwPluginLiveHelpers.Str(state, "text"));
                if (!string.Equals(_text, v, StringComparison.Ordinal))
                {
                    _text = v;
                    changed = true;
                }
            }

            if (state.ContainsKey("icon"))
            {
                var v = AwPluginLiveHelpers.Str(state, "icon");
                if (!string.Equals(_icon, v, StringComparison.Ordinal))
                {
                    _icon = v;
                    changed = true;
                }
            }

            if (state.ContainsKey("tooltip"))
            {
                var v = AwPluginLiveHelpers.Str(state, "tooltip");
                if (!string.Equals(_tooltip, v, StringComparison.Ordinal))
                {
                    _tooltip = v;
                    changed = true;
                }
            }

            if (state.ContainsKey("level"))
            {
                var v = AwPluginLiveHelpers.Str(state, "level");
                if (!string.Equals(_level, v, StringComparison.Ordinal))
                {
                    _level = v;
                    changed = true;
                }
            }

            if (state.ContainsKey("visible"))
            {
                var v = AwPluginLiveHelpers.Bool(state, "visible") ?? true;
                if (_isShown != v)
                {
                    _isShown = v;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Updated?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string? Trim(string? text) => text is { Length: > 24 } ? text[..23] + "…" : text;
}

/// <summary>One runtime-registered plugin slash command surfaced in the composer <c>/</c> picker.</summary>
public sealed record AwPluginSlashCommandEntry(
    PluginHost Plugin,
    string Id,
    string Name,
    string Title,
    string Description,
    string? Icon);

/// <summary>Optional draft mutation returned by a plugin slash command handler (never auto-sends).</summary>
public sealed record AwPluginSlashCommandResult(
    string? InsertText = null,
    string? ReplaceText = null,
    bool ClearInput = false);

/// <summary>Result of evaluating all <c>composer.onWillSendPrompt</c> interceptors before sending a prompt.</summary>
public sealed record AwWillSendPromptOutcome(
    string Prompt,
    bool Cancelled = false,
    string? CancelReason = null,
    string? CancelledByPlugin = null);

/// <summary>
/// Manages plugin-contributed composer toolbar actions (<c>composer.createAction</c>), custom slash commands
/// (<c>composer.registerSlashCommand</c>), and circuit-broken <c>composer.onWillSendPrompt</c> interceptors.
/// </summary>
public sealed class AwPluginComposerHost
{
    public const int MaxActionsPerPlugin = 3;
    public const int MaxWillSendHooksPerPlugin = 4;
    public const int MaxPromptLength = 512 * 1024;
    public const int WillSendCircuitBreakerLimit = 3;
    private static readonly TimeSpan SlashCommandTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan WillSendPromptTimeout = TimeSpan.FromMilliseconds(300);

    private readonly AwPluginSurfaceHub _surfaces;
    private readonly ISettingsStore _settings;
    private readonly Lock _actionGate = new();
    private readonly List<AwPluginComposerAction> _actions = [];
    private readonly ConcurrentDictionary<(string PluginId, string CommandId), AwPluginSlashCommandEntry> _slashCommands = new();
    private readonly ConcurrentDictionary<(string PluginId, string HookId), WillSendHook> _willSendHooks = new();
    private volatile IReadOnlyList<AwPluginComposerAction> _actionSnapshot = [];
    private volatile IReadOnlyList<AwPluginSlashCommandEntry> _slashSnapshot = [];

    public AwPluginComposerHost(AwPluginSurfaceHub surfaces, ISettingsStore settings)
    {
        _surfaces = surfaces ?? throw new ArgumentNullException(nameof(surfaces));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public IReadOnlyList<AwPluginComposerAction> Actions => _actionSnapshot;

    public IReadOnlyList<AwPluginSlashCommandEntry> SlashCommands => _slashSnapshot;

    public bool HasSlashCommands => _slashSnapshot.Count > 0;

    public event EventHandler? ActionsChanged;

    public event EventHandler? SlashCommandsChanged;

    public void CreateAction(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.ComposerActions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Composer action \"{id}\" is not declared under contributes.composerActions; it is not shown.");
            return;
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var tooltip = declared.Localized.Pick(lang, "tooltip")
            ?? declared.Tooltip
            ?? declared.Localized.Pick(lang, "title")
            ?? declared.Title;

        var added = false;
        lock (_actionGate)
        {
            if (_actions.Any(a => string.Equals(a.Plugin.Id, plugin.Id, StringComparison.Ordinal) && string.Equals(a.Id, id, StringComparison.Ordinal)))
            {
                return;
            }

            if (_actions.Count(a => string.Equals(a.Plugin.Id, plugin.Id, StringComparison.Ordinal)) >= MaxActionsPerPlugin)
            {
                return;
            }

            var action = new AwPluginComposerAction(plugin, id, declared.Order, declared.Icon, tooltip);
            var index = 0;
            while (index < _actions.Count
                && (_actions[index].Order < declared.Order
                    || (_actions[index].Order == declared.Order && string.CompareOrdinal(_actions[index].Plugin.Id, plugin.Id) <= 0)))
            {
                index++;
            }

            _actions.Insert(index, action);
            _actionSnapshot = _actions.ToArray();
            added = true;
        }

        if (added)
        {
            ActionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void UpdateAction(PluginHost plugin, string id, JsonObject state)
    {
        AwPluginComposerAction? target;
        lock (_actionGate)
        {
            target = _actions.FirstOrDefault(a =>
                string.Equals(a.Plugin.Id, plugin.Id, StringComparison.Ordinal)
                && string.Equals(a.Id, id, StringComparison.Ordinal));
        }

        if (target is not null)
        {
            target.ApplyUpdate(state);
            ActionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RemoveAction(PluginHost plugin, string id)
    {
        var removed = false;
        lock (_actionGate)
        {
            removed = _actions.RemoveAll(a =>
                string.Equals(a.Plugin.Id, plugin.Id, StringComparison.Ordinal)
                && string.Equals(a.Id, id, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                _actionSnapshot = _actions.ToArray();
            }
        }

        if (removed)
        {
            ActionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Clicks a composer action; returns a live popover surface when the plugin returns a declarative tree.</summary>
    public async Task<AwPluginLiveSurface?> ClickActionAsync(
        AwPluginComposerAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var json = await _surfaces.InvokeQuietlyAsync(
            action.Plugin,
            $"composer.action.click:{action.Id}",
            new JsonArray(),
            TimeSpan.FromSeconds(5),
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree)
            {
                return null;
            }

            var instanceId = AwPluginLiveHelpers.Str(result, "instanceId") ?? $"composerAction:{action.Id}";
            var title = action.Tooltip ?? action.Text ?? action.Id;
            return new AwPluginLiveSurface(_surfaces, action.Plugin, action.Id, instanceId, title, tree);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool RegisterSlashCommand(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.SlashCommands.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Slash command \"{id}\" is not declared under contributes.slashCommands; ignored.");
            return false;
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var title = declared.Localized.Pick(lang, "title") ?? declared.Title;
        var desc = declared.Localized.Pick(lang, "description") ?? declared.Description ?? title;
        _slashCommands[(plugin.Id, id)] = new AwPluginSlashCommandEntry(plugin, id, declared.Name, title, desc, declared.Icon);
        RebuildSlashSnapshot();
        return true;
    }

    public void UnregisterSlashCommand(PluginHost plugin, string id)
    {
        if (_slashCommands.TryRemove((plugin.Id, id), out _))
        {
            RebuildSlashSnapshot();
        }
    }

    public async Task<AwPluginSlashCommandResult?> ExecuteSlashCommandAsync(
        string commandId,
        JsonObject context,
        CancellationToken cancellationToken = default)
    {
        var entry = _slashSnapshot.FirstOrDefault(c => string.Equals(c.Id, commandId, StringComparison.Ordinal));
        if (entry is null)
        {
            return null;
        }

        var json = await _surfaces.InvokeQuietlyAsync(
            entry.Plugin,
            $"composer.slash:{entry.Id}",
            AwPluginLiveHelpers.CreateArgs(context),
            SlashCommandTimeout,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonValue v && v.TryGetValue<string>(out var text))
            {
                return new AwPluginSlashCommandResult(InsertText: text);
            }

            if (node is JsonObject obj)
            {
                return new AwPluginSlashCommandResult(
                    InsertText: AwPluginLiveHelpers.Str(obj, "insertText"),
                    ReplaceText: AwPluginLiveHelpers.Str(obj, "replaceText"),
                    ClearInput: AwPluginLiveHelpers.Bool(obj, "clearInput") ?? false);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    public void RegisterWillSendPrompt(PluginHost plugin, string hookId, string handlerKey)
    {
        if (!plugin.Grants.Has("agents.promptIntercept"))
        {
            plugin.Write(PluginLogLevel.Warn, "composer.onWillSendPrompt requires \"agents.promptIntercept\" permission.");
            return;
        }

        var count = _willSendHooks.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxWillSendHooksPerPlugin && !_willSendHooks.ContainsKey((plugin.Id, hookId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"composer.onWillSendPrompt limit ({MaxWillSendHooksPerPlugin}) exceeded.");
            return;
        }

        _willSendHooks[(plugin.Id, hookId)] = new WillSendHook(plugin, hookId, handlerKey);
    }

    public void UnregisterWillSendPrompt(PluginHost plugin, string hookId) =>
        _willSendHooks.TryRemove((plugin.Id, hookId), out _);

    /// <summary>
    /// Evaluates registered <c>composer.onWillSendPrompt</c> interceptors before sending a user prompt.
    /// Zero overhead when empty; enforces a 300 ms hard timeout per hook and trips a session circuit-breaker
    /// after 3 consecutive timeouts.
    /// </summary>
    public async Task<AwWillSendPromptOutcome> EvaluateWillSendPromptAsync(
        string itemId,
        string agentId,
        string? projectId,
        string? projectPath,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        if (_willSendHooks.IsEmpty)
        {
            return new AwWillSendPromptOutcome(prompt);
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var current = prompt;
        foreach (var hook in _willSendHooks.Values)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (hook.Plugin.State != PluginHostState.Running || !hook.Plugin.Grants.Has("agents.promptIntercept"))
            {
                continue;
            }

            if (hook.ConsecutiveTimeouts >= WillSendCircuitBreakerLimit)
            {
                continue;
            }

            var payload = new JsonObject
            {
                ["itemId"] = itemId,
                ["agentId"] = agentId,
                ["projectId"] = projectId,
                ["projectPath"] = projectPath,
                ["prompt"] = current,
            };

            try
            {
                var json = await hook.Plugin.InvokeAsync(
                    hook.HandlerKey,
                    AwPluginLiveHelpers.CreateArgs(payload),
                    WillSendPromptTimeout,
                    cancellationToken).ConfigureAwait(false);
                hook.ResetTimeouts();
                if (string.IsNullOrWhiteSpace(json) || string.Equals(json, "null", StringComparison.Ordinal))
                {
                    continue;
                }

                if (JsonNode.Parse(json) is not JsonObject obj)
                {
                    continue;
                }

                if (AwPluginLiveHelpers.Bool(obj, "cancel") == true)
                {
                    return new AwWillSendPromptOutcome(
                        current,
                        Cancelled: true,
                        CancelReason: AwPluginLiveHelpers.Str(obj, "reason"),
                        CancelledByPlugin: AwPluginLiveHelpers.PluginNameOf(hook.Plugin, lang));
                }

                if (AwPluginLiveHelpers.Str(obj, "prompt") is { } rewritten)
                {
                    current = rewritten.Length > MaxPromptLength ? rewritten[..MaxPromptLength] : rewritten;
                }

                if (AwPluginLiveHelpers.Str(obj, "appendContext") is { Length: > 0 } extra)
                {
                    var combined = $"{current}\n\n{extra}";
                    current = combined.Length > MaxPromptLength ? combined[..MaxPromptLength] : combined;
                }
            }
            catch (TimeoutException)
            {
                var strikes = hook.RecordTimeout();
                hook.Plugin.Write(
                    PluginLogLevel.Warn,
                    strikes >= WillSendCircuitBreakerLimit
                        ? $"composer.onWillSendPrompt timed out ({WillSendPromptTimeout.TotalMilliseconds:F0} ms) {strikes} times; muted for this session."
                        : $"composer.onWillSendPrompt timed out after {WillSendPromptTimeout.TotalMilliseconds:F0} ms; skipped.");
            }
            catch (Exception e) when (e is PluginInvokeException or OperationCanceledException or JsonException)
            {
                hook.Plugin.Write(PluginLogLevel.Warn, $"composer.onWillSendPrompt: {e.Message}");
            }
        }

        return new AwWillSendPromptOutcome(current);
    }

    public void RemoveAll(PluginHost plugin)
    {
        var removedActions = false;
        lock (_actionGate)
        {
            removedActions = _actions.RemoveAll(a => string.Equals(a.Plugin.Id, plugin.Id, StringComparison.Ordinal)) > 0;
            if (removedActions)
            {
                _actionSnapshot = _actions.ToArray();
            }
        }

        if (removedActions)
        {
            ActionsChanged?.Invoke(this, EventArgs.Empty);
        }

        var removedSlash = false;
        foreach (var key in _slashCommands.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedSlash |= _slashCommands.TryRemove(key, out _);
        }

        foreach (var key in _willSendHooks.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _willSendHooks.TryRemove(key, out _);
        }

        if (removedSlash)
        {
            RebuildSlashSnapshot();
        }
    }

    private void RebuildSlashSnapshot()
    {
        _slashSnapshot = _slashCommands.Values
            .OrderBy(static c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static c => c.Plugin.Id, StringComparer.Ordinal)
            .ToArray();
        SlashCommandsChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class WillSendHook(PluginHost plugin, string hookId, string handlerKey)
    {
        private int _consecutiveTimeouts;

        public PluginHost Plugin { get; } = plugin;

        public string HookId { get; } = hookId;

        public string HandlerKey { get; } = handlerKey;

        public int ConsecutiveTimeouts => Volatile.Read(ref _consecutiveTimeouts);

        public int RecordTimeout() => Interlocked.Increment(ref _consecutiveTimeouts);

        public void ResetTimeouts() => Volatile.Write(ref _consecutiveTimeouts, 0);
    }
}

/// <summary>One runtime-registered action button/popover contributed to Agent GUI timeline turns.</summary>
public sealed record AwPluginTimelineActionEntry(
    PluginHost Plugin,
    string Id,
    string Title,
    string? Icon,
    string? Tooltip,
    TimelineActionRole Role,
    int Order);

/// <summary>One runtime-registered inline card provider contributed below Agent GUI timeline turns.</summary>
public sealed record AwPluginTimelineCardEntry(
    PluginHost Plugin,
    string Id,
    string Title,
    string? Icon,
    TimelineActionRole Role,
    int Order);

/// <summary>
/// Manages plugin-contributed Agent GUI timeline action buttons (<c>timeline.registerAction</c>) and inline cards
/// (<c>timeline.registerCard</c>). Caps contributions per plugin, enforces invocation timeouts, and drops everything
/// cleanly when a plugin stops.
/// </summary>
public sealed class AwPluginTimelineHost
{
    public const int MaxActionsPerPlugin = 3;
    public const int MaxCardsPerPlugin = 2;
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CardRenderTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<PluginManager?> _managerAccessor;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly ISettingsStore _settings;
    private readonly ConcurrentDictionary<(string PluginId, string ActionId), AwPluginTimelineActionEntry> _actions = new();
    private readonly ConcurrentDictionary<(string PluginId, string CardId), AwPluginTimelineCardEntry> _cards = new();
    private volatile IReadOnlyList<AwPluginTimelineActionEntry> _actionSnapshot = [];
    private volatile IReadOnlyList<AwPluginTimelineCardEntry> _cardSnapshot = [];
    private long _cardVersion;
    private long _nextCardInstanceSeq;
    private int _timelineActivated;

    public AwPluginTimelineHost(
        Func<PluginManager?> managerAccessor,
        AwPluginSurfaceHub surfaces,
        ISettingsStore settings)
    {
        _managerAccessor = managerAccessor ?? throw new ArgumentNullException(nameof(managerAccessor));
        _surfaces = surfaces ?? throw new ArgumentNullException(nameof(surfaces));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public IReadOnlyList<AwPluginTimelineActionEntry> Actions => _actionSnapshot;

    public IReadOnlyList<AwPluginTimelineCardEntry> Cards => _cardSnapshot;

    public long CardVersion => Volatile.Read(ref _cardVersion);

    public event EventHandler? ActionsChanged;

    public event EventHandler? CardsChanged;

    public bool RegisterAction(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.TimelineActions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline action \"{id}\" is not declared under contributes.timelineActions; ignored.");
            return false;
        }

        var key = (plugin.Id, id);
        if (!_actions.ContainsKey(key) && _actions.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)) >= MaxActionsPerPlugin)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline action limit ({MaxActionsPerPlugin}) reached for plugin \"{plugin.Id}\".");
            return false;
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var title = declared.Localized.Pick(lang, "title") ?? declared.Title;
        var tooltip = declared.Localized.Pick(lang, "tooltip") ?? declared.Tooltip ?? title;
        _actions[key] = new AwPluginTimelineActionEntry(plugin, id, title, declared.Icon, tooltip, declared.Role, declared.Order);
        RebuildActions();
        return true;
    }

    public void UnregisterAction(PluginHost plugin, string id)
    {
        if (_actions.TryRemove((plugin.Id, id), out _))
        {
            RebuildActions();
        }
    }

    public bool RegisterCard(PluginHost plugin, string id)
    {
        var declared = plugin.Manifest.Contributes.TimelineCards.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
        if (declared is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline card \"{id}\" is not declared under contributes.timelineCards; ignored.");
            return false;
        }

        var key = (plugin.Id, id);
        if (!_cards.ContainsKey(key) && _cards.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)) >= MaxCardsPerPlugin)
        {
            plugin.Write(PluginLogLevel.Warn, $"Timeline card limit ({MaxCardsPerPlugin}) reached for plugin \"{plugin.Id}\".");
            return false;
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var title = declared.Localized.Pick(lang, "title") ?? declared.Title;
        _cards[key] = new AwPluginTimelineCardEntry(plugin, id, title, declared.Icon, declared.Role, declared.Order);
        RebuildCards();
        return true;
    }

    public void UnregisterCard(PluginHost plugin, string id)
    {
        if (_cards.TryRemove((plugin.Id, id), out _))
        {
            RebuildCards();
        }
    }

    public void RefreshCards(PluginHost plugin, string? cardId = null)
    {
        var hasMatching = cardId is null
            ? _cards.Keys.Any(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal))
            : _cards.ContainsKey((plugin.Id, cardId));
        if (!hasMatching)
        {
            return;
        }

        Interlocked.Increment(ref _cardVersion);
        CardsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveAll(PluginHost plugin)
    {
        var removedActions = false;
        foreach (var key in _actions.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedActions |= _actions.TryRemove(key, out _);
        }

        if (removedActions)
        {
            RebuildActions();
        }

        var removedCards = false;
        foreach (var key in _cards.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedCards |= _cards.TryRemove(key, out _);
        }

        if (removedCards)
        {
            RebuildCards();
        }
    }

    public IReadOnlyList<AwPluginTimelineActionEntry> GetActionsForRole(TimelineActionRole role)
    {
        var all = _actionSnapshot;
        if (all.Count == 0)
        {
            return [];
        }

        var matching = new List<AwPluginTimelineActionEntry>(all.Count);
        foreach (var item in all)
        {
            if (item.Role == TimelineActionRole.Any || item.Role == role)
            {
                matching.Add(item);
            }
        }

        return matching;
    }

    public IReadOnlyList<AwPluginTimelineCardEntry> GetCardsForRole(TimelineActionRole role)
    {
        var all = _cardSnapshot;
        if (all.Count == 0)
        {
            return [];
        }

        var matching = new List<AwPluginTimelineCardEntry>(all.Count);
        foreach (var item in all)
        {
            if (item.Role == TimelineActionRole.Any || item.Role == role)
            {
                matching.Add(item);
            }
        }

        return matching;
    }

    public void EnsureTimelineActivated()
    {
        if (Interlocked.CompareExchange(ref _timelineActivated, 1, 0) != 0)
        {
            return;
        }

        if (_managerAccessor() is { } manager)
        {
            _ = manager.FireAsync("onTimeline");
        }
    }

    /// <summary>Invokes a timeline action; returns a live popover surface when the plugin returns a declarative tree.</summary>
    public async Task<AwPluginLiveSurface?> InvokeActionAsync(
        AwPluginTimelineActionEntry entry,
        string role,
        string? messageText,
        string? agentId,
        string? agentName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var ctx = BuildContext(role, messageText, agentId, agentName);
        var json = await _surfaces.InvokeQuietlyAsync(
            entry.Plugin,
            $"timeline.action:{entry.Id}",
            AwPluginLiveHelpers.CreateArgs(ctx),
            ActionTimeout,
            cancellationToken).ConfigureAwait(false);
        return ParseLiveSurface(entry.Plugin, entry.Id, entry.Title, json, $"timelineAction:{entry.Id}", customDisposeHandler: null);
    }

    /// <summary>Renders an inline timeline card for one message turn as a live surface.</summary>
    public async Task<AwPluginLiveSurface?> RenderCardAsync(
        AwPluginTimelineCardEntry entry,
        string role,
        string? messageText,
        string? agentId,
        string? agentName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var instanceId = $"timelineCard:{entry.Id}:{Interlocked.Increment(ref _nextCardInstanceSeq)}";
        var ctx = BuildContext(role, messageText, agentId, agentName);
        var json = await _surfaces.InvokeQuietlyAsync(
            entry.Plugin,
            $"timeline.card.render:{entry.Id}",
            AwPluginLiveHelpers.CreateArgs(JsonValue.Create(instanceId), ctx),
            CardRenderTimeout,
            cancellationToken).ConfigureAwait(false);
        return ParseLiveSurface(
            entry.Plugin,
            entry.Id,
            entry.Title,
            json,
            instanceId,
            customDisposeHandler: $"timeline.card.dispose:{entry.Id}");
    }

    public static JsonObject BuildContext(string role, string? messageText, string? agentId, string? agentName)
    {
        var ctx = new JsonObject
        {
            ["role"] = role,
            ["text"] = messageText ?? string.Empty,
        };
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            ctx["agentId"] = agentId;
        }

        if (!string.IsNullOrWhiteSpace(agentName))
        {
            ctx["agentName"] = agentName;
        }

        return ctx;
    }

    private AwPluginLiveSurface? ParseLiveSurface(
        PluginHost plugin,
        string viewId,
        string title,
        string? json,
        string fallbackInstanceId,
        string? customDisposeHandler)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree)
            {
                return null;
            }

            var instanceId = AwPluginLiveHelpers.Str(result, "instanceId") is { Length: > 0 } id ? id : fallbackInstanceId;
            return new AwPluginLiveSurface(
                _surfaces,
                plugin,
                viewId,
                instanceId,
                title,
                tree,
                canSave: false,
                sendViewCloseOnDispose: customDisposeHandler is null,
                customDisposeHandler: customDisposeHandler);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void RebuildActions()
    {
        _actionSnapshot = _actions.Values
            .OrderBy(static a => a.Order)
            .ThenBy(static a => a.Plugin.Id, StringComparer.Ordinal)
            .ThenBy(static a => a.Id, StringComparer.Ordinal)
            .ToArray();
        ActionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildCards()
    {
        _cardSnapshot = _cards.Values
            .OrderBy(static c => c.Order)
            .ThenBy(static c => c.Plugin.Id, StringComparer.Ordinal)
            .ThenBy(static c => c.Id, StringComparer.Ordinal)
            .ToArray();
        Interlocked.Increment(ref _cardVersion);
        CardsChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Result of evaluating registered <c>agents.registerToolMiddleware</c> before-hooks for an agent tool call.</summary>
public sealed record AwPluginToolVerdict(
    string? Decision,
    string? Reason,
    string? PluginName)
{
    public static readonly AwPluginToolVerdict None = new(null, null, null);

    public bool IsDeny => string.Equals(Decision, "deny", StringComparison.OrdinalIgnoreCase);

    public bool IsAsk => string.Equals(Decision, "ask", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Manages plugin-registered <c>agents.registerToolMiddleware</c> before/after hooks with a 300 ms hard timeout
/// and 3-strike per-session circuit breaker.
/// </summary>
public sealed class AwPluginToolMiddlewareHost
{
    public const int MaxToolMiddlewaresPerPlugin = 4;
    public const int ToolMiddlewareCircuitBreakerLimit = 3;
    public static readonly TimeSpan ToolMiddlewareTimeout = TimeSpan.FromMilliseconds(300);

    private readonly ISettingsStore _settings;
    private readonly ConcurrentDictionary<(string PluginId, string MiddlewareId), ToolMiddlewareEntry> _middlewares = new();

    public AwPluginToolMiddlewareHost(ISettingsStore settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public bool HasMiddlewares => !_middlewares.IsEmpty;

    public int Count => _middlewares.Count;

    public void Register(PluginHost plugin, string middlewareId, string? beforeKey, string? afterKey)
    {
        if (!plugin.Grants.Has("agents.toolMiddleware"))
        {
            plugin.Write(PluginLogLevel.Warn, "agents.registerToolMiddleware requires \"agents.toolMiddleware\" permission.");
            return;
        }

        if (string.IsNullOrWhiteSpace(beforeKey) && string.IsNullOrWhiteSpace(afterKey))
        {
            return;
        }

        var count = _middlewares.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxToolMiddlewaresPerPlugin && !_middlewares.ContainsKey((plugin.Id, middlewareId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"agents.registerToolMiddleware limit ({MaxToolMiddlewaresPerPlugin}) exceeded.");
            return;
        }

        _middlewares[(plugin.Id, middlewareId)] = new ToolMiddlewareEntry(plugin, middlewareId, beforeKey, afterKey);
    }

    public void Unregister(PluginHost plugin, string middlewareId) =>
        _middlewares.TryRemove((plugin.Id, middlewareId), out _);

    public void RemoveAll(PluginHost plugin)
    {
        foreach (var key in _middlewares.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _middlewares.TryRemove(key, out _);
        }
    }

    /// <summary>Evaluates all registered before-tool middlewares. First <c>deny</c> short-circuits; <c>ask</c> forces manual approval.</summary>
    public async Task<AwPluginToolVerdict> EvaluateBeforeAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string? toolName,
        string? toolKind,
        string? rawInputJson,
        CancellationToken cancellationToken = default)
    {
        if (_middlewares.IsEmpty)
        {
            return AwPluginToolVerdict.None;
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        AwPluginToolVerdict? askVerdict = null;
        foreach (var entry in _middlewares.Values)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (entry.BeforeKey is null
                || entry.Plugin.State != PluginHostState.Running
                || !entry.Plugin.Grants.Has("agents.toolMiddleware")
                || entry.ConsecutiveTimeouts >= ToolMiddlewareCircuitBreakerLimit)
            {
                continue;
            }

            var req = new JsonObject
            {
                ["itemId"] = itemId,
                ["agentId"] = agentId,
                ["projectPath"] = projectPath,
                ["toolName"] = toolName ?? string.Empty,
                ["toolKind"] = toolKind,
                ["input"] = rawInputJson,
            };

            try
            {
                var json = await entry.Plugin.InvokeAsync(
                    entry.BeforeKey,
                    AwPluginLiveHelpers.CreateArgs(req),
                    ToolMiddlewareTimeout,
                    cancellationToken).ConfigureAwait(false);
                entry.ResetTimeouts();
                if (string.IsNullOrWhiteSpace(json) || string.Equals(json, "null", StringComparison.Ordinal))
                {
                    continue;
                }

                if (JsonNode.Parse(json) is not JsonObject obj)
                {
                    continue;
                }

                var decision = AwPluginLiveHelpers.Str(obj, "decision")?.Trim().ToLowerInvariant();
                var reason = AwPluginLiveHelpers.Str(obj, "reason");
                if (string.Equals(decision, "deny", StringComparison.Ordinal))
                {
                    return new AwPluginToolVerdict("deny", reason, AwPluginLiveHelpers.PluginNameOf(entry.Plugin, lang));
                }

                if (string.Equals(decision, "ask", StringComparison.Ordinal) && askVerdict is null)
                {
                    askVerdict = new AwPluginToolVerdict("ask", reason, AwPluginLiveHelpers.PluginNameOf(entry.Plugin, lang));
                }
            }
            catch (TimeoutException)
            {
                var strikes = entry.RecordTimeout();
                entry.Plugin.Write(
                    PluginLogLevel.Warn,
                    strikes >= ToolMiddlewareCircuitBreakerLimit
                        ? $"toolMiddleware.{entry.MiddlewareId}.before timed out {strikes} times; muted for this session."
                        : $"toolMiddleware.{entry.MiddlewareId}.before timed out after {ToolMiddlewareTimeout.TotalMilliseconds:F0} ms; skipped.");
            }
            catch (Exception e) when (e is PluginInvokeException or OperationCanceledException or JsonException)
            {
                entry.Plugin.Write(PluginLogLevel.Warn, $"toolMiddleware.{entry.MiddlewareId}.before: {e.Message}");
            }
        }

        return askVerdict ?? AwPluginToolVerdict.None;
    }

    /// <summary>Notifies registered after-tool middlewares when a tool call finishes.</summary>
    public async Task NotifyAfterAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string? toolName,
        string? toolKind,
        bool succeeded,
        double? durationMs = null,
        string? outputSummary = null,
        CancellationToken cancellationToken = default)
    {
        if (_middlewares.IsEmpty)
        {
            return;
        }

        foreach (var entry in _middlewares.Values)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (entry.AfterKey is null
                || entry.Plugin.State != PluginHostState.Running
                || !entry.Plugin.Grants.Has("agents.toolMiddleware")
                || entry.ConsecutiveTimeouts >= ToolMiddlewareCircuitBreakerLimit)
            {
                continue;
            }

            var ev = new JsonObject
            {
                ["itemId"] = itemId,
                ["agentId"] = agentId,
                ["projectPath"] = projectPath,
                ["toolName"] = toolName ?? string.Empty,
                ["toolKind"] = toolKind,
                ["succeeded"] = succeeded,
                ["outputSummary"] = outputSummary,
            };
            if (durationMs is { } ms)
            {
                ev["durationMs"] = Math.Round(ms, 1);
            }

            try
            {
                await entry.Plugin.InvokeAsync(
                    entry.AfterKey,
                    AwPluginLiveHelpers.CreateArgs(ev),
                    ToolMiddlewareTimeout,
                    cancellationToken).ConfigureAwait(false);
                entry.ResetTimeouts();
            }
            catch (TimeoutException)
            {
                var strikes = entry.RecordTimeout();
                entry.Plugin.Write(
                    PluginLogLevel.Warn,
                    strikes >= ToolMiddlewareCircuitBreakerLimit
                        ? $"toolMiddleware.{entry.MiddlewareId}.after timed out {strikes} times; muted for this session."
                        : $"toolMiddleware.{entry.MiddlewareId}.after timed out after {ToolMiddlewareTimeout.TotalMilliseconds:F0} ms; skipped.");
            }
            catch (Exception e) when (e is PluginInvokeException or OperationCanceledException)
            {
                entry.Plugin.Write(PluginLogLevel.Warn, $"toolMiddleware.{entry.MiddlewareId}.after: {e.Message}");
            }
        }
    }

    private sealed class ToolMiddlewareEntry(PluginHost plugin, string middlewareId, string? beforeKey, string? afterKey)
    {
        private int _consecutiveTimeouts;

        public PluginHost Plugin { get; } = plugin;

        public string MiddlewareId { get; } = middlewareId;

        public string? BeforeKey { get; } = beforeKey;

        public string? AfterKey { get; } = afterKey;

        public int ConsecutiveTimeouts => Volatile.Read(ref _consecutiveTimeouts);

        public int RecordTimeout() => Interlocked.Increment(ref _consecutiveTimeouts);

        public void ResetTimeouts() => Volatile.Write(ref _consecutiveTimeouts, 0);
    }
}

/// <summary>
/// Evaluates <c>contributes.keybindings</c> from enabled plugins against AwAUI keyboard events, honoring
/// platform-specific bindings (<c>mac</c>/<c>other</c>) and <c>when</c> context expressions.
/// </summary>
public sealed class AwPluginKeybindingsHost : IDisposable
{
    private const KeyModifiers SupportedModifiers =
        KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta;

    private readonly PluginManager _manager;
    private readonly AwPluginContextStore _context;
    private readonly bool _useMacConventions;
    private volatile Dictionary<AwShellKeyGesture, List<KeybindingEntry>> _table = new();
    private bool _disposed;

    public AwPluginKeybindingsHost(
        PluginManager manager,
        AwPluginContextStore context,
        bool? useMacConventions = null)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _useMacConventions = useMacConventions ?? Shortcuts.UseMacConventions;

        _manager.HostChanged += OnHostsChanged;
        _manager.RegistrationsChanged += OnHostsChanged;
        Rebuild();
    }

    public int BindingCount => _table.Values.Sum(static list => list.Count);

    public void Rebuild()
    {
        var next = new Dictionary<AwShellKeyGesture, List<KeybindingEntry>>();
        foreach (var host in _manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped)
            {
                continue;
            }

            foreach (var kb in host.Manifest.Contributes.Keybindings)
            {
                var raw = _useMacConventions ? (kb.Mac ?? kb.Other) : (kb.Other ?? kb.Mac);
                if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(kb.Command))
                {
                    continue;
                }

                if (!AwShellKeyboardDispatcher.TryParseGesture(raw, _useMacConventions, out var gesture))
                {
                    continue;
                }

                // Require at least one non-Shift modifier unless the key is a function key (F1–F24),
                // so plugins cannot hijack bare typing keys.
                var hasPrimaryModifier = (gesture.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != KeyModifiers.None;
                if (!hasPrimaryModifier && !IsFunctionKey(gesture.Key))
                {
                    continue;
                }

                if (!next.TryGetValue(gesture, out var list))
                {
                    list = [];
                    next[gesture] = list;
                }

                list.Add(new KeybindingEntry(host.Id, kb.Command, kb.When));
            }
        }

        _table = next;
    }

    /// <summary>Matches a key event against registered plugin keybindings; executes the first matching command.</summary>
    public bool TryHandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.DefaultPrevented || e.IsRepeat || e.IsComposing)
        {
            return false;
        }

        var normalizedMods = e.Modifiers & SupportedModifiers;
        var key = ResolveEffectiveKey(e.PhysicalKey, e.Key);
        if (key == PhysicalKey.Unknown)
        {
            return false;
        }

        if (!TryHandleGesture(key, e.Key, normalizedMods))
        {
            return false;
        }

        e.PreventDefault();
        e.StopPropagation();
        return true;
    }

    /// <summary>Matches a physical key + modifier gesture and executes the first matching plugin command.</summary>
    public bool TryHandleGesture(PhysicalKey physicalKey, string? key, KeyModifiers modifiers)
    {
        var normalizedMods = modifiers & SupportedModifiers;
        var effectiveKey = ResolveEffectiveKey(physicalKey, key);
        if (effectiveKey == PhysicalKey.Unknown)
        {
            return false;
        }

        if (!TryMatchCommand(new AwShellKeyGesture(effectiveKey, normalizedMods), out var commandId))
        {
            return false;
        }

        _ = ExecuteQuietlyAsync(commandId);
        return true;
    }

    /// <summary>Resolves the first registered plugin command matching <paramref name="gesture"/> whose <c>when</c> clause holds.</summary>
    public bool TryMatchCommand(AwShellKeyGesture gesture, out string commandId)
    {
        commandId = string.Empty;
        var table = _table;
        if (table.Count == 0 || !table.TryGetValue(gesture, out var entries))
        {
            return false;
        }

        foreach (var entry in entries)
        {
            if (!_context.EvaluateWhen(entry.When))
            {
                continue;
            }

            commandId = entry.Command;
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
        _manager.RegistrationsChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild();

    private async Task ExecuteQuietlyAsync(string commandId)
    {
        try
        {
            await _manager.ExecuteCommandAsync(commandId, new JsonArray()).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginApiException or PluginInvokeException or TimeoutException or OperationCanceledException)
        {
        }
    }

    private static bool IsFunctionKey(PhysicalKey key) => key is >= PhysicalKey.F1 and <= PhysicalKey.F24;

    private static PhysicalKey ResolveEffectiveKey(PhysicalKey physicalKey, string? key)
    {
        if (physicalKey != PhysicalKey.Unknown)
        {
            return physicalKey;
        }

        return AwShellKeyboardDispatcher.TryParseGesture(key, useMacConventions: false, out var gesture)
            ? gesture.Key
            : PhysicalKey.Unknown;
    }

    private sealed record KeybindingEntry(string PluginId, string Command, string? When);
}
