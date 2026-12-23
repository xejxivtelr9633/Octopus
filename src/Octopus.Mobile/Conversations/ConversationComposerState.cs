using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Conversations;

/// <param name="Name">What the chip shows; for a picture also the <c>#</c> token in the text.</param>
/// <param name="RemotePath">Where the host keeps it.</param>
internal sealed record ConversationAttachment(string Name, string RemotePath, bool IsImage);

/// <summary>A message taken out of the composer, complete enough to put back when sending fails.</summary>
internal sealed record TakenMessage(
    string Text,
    string Draft,
    string? Quote,
    IReadOnlyList<ConversationAttachment> Attachments,
    IReadOnlyList<MentionToken> Tokens,
    IReadOnlyDictionary<(string Kind, string TargetId), ConversationMentionTarget>? MentionTargets = null)
{
    /// <summary>Host-dispatched mentions still present in the draft.</summary>
    public IReadOnlyList<ConversationMention> Mentions { get; } =
    [
        .. MentionText.DistinctInOrder(MentionText.Scan(Draft, Tokens))
            .Where(static t => MobileMentionKinds.IsHostCollab(t.Kind))
            .Select(static t => new ConversationMention(t.Kind, t.TargetId, t.Text, t.AgentId)),
    ];

    /// <summary>Cross-device direct-dispatch mentions still present in the draft.</summary>
    public IReadOnlyList<MentionToken> DirectMentions { get; } =
    [
        .. MentionText.DistinctInOrder(MentionText.Scan(Draft, Tokens))
            .Where(static t => MobileMentionKinds.IsDirectDispatch(t.Kind)),
    ];

    /// <summary>False when the message only dispatches directly to remote machines with no local collab targets or attachments.</summary>
    public bool SendToCurrentHost => DirectMentions.Count == 0 || Mentions.Count > 0 || Attachments.Count > 0;
}

/// <param name="Text">What it puts into the draft (or the file name for a workspace file target).</param>
/// <param name="Target">Whom it addresses; null for a slash command or inline skill trigger.</param>
/// <param name="Command">Structured slash command or skill metadata when triggered via <c>/</c> or <c>$</c>.</param>
internal sealed record ComposerSuggestion(
    string Text,
    ConversationMentionTarget? Target = null,
    ConversationSlashCommand? Command = null);

internal sealed record MentionCategoryCount(MentionCategory Category, int Count);

internal sealed record MentionPickerSnapshot(
    IReadOnlyList<ComposerSuggestion> Items,
    IReadOnlyList<MentionCategoryCount> Categories,
    MentionCategory SelectedCategory,
    bool IsLoadingFiles,
    bool IsEmptyCategory);

internal enum ComposerTray
{
    None,
    Queue,
    Tasks,
}

internal enum ComposerSheet
{
    None,
    Attach,
    Model,
    Mode,
    ClearQueue,
}

/// <summary>What the user is writing. Held apart from the page so that a keystroke repaints the composer, not the timeline.</summary>
internal sealed class ConversationComposerState
{
    private const int MaxSlashSuggestions = 12;
    private const int MaxAllMentionSuggestions = 24;
    private const int MaxCategoryMentionSuggestions = 30;

    private static readonly ConversationSlashCommand[] BuiltInSlashCommands =
    [
        new("plan"),
        new("compact"),
        new("review"),
        new("test"),
        new("diff"),
    ];

    private static readonly MentionCategory[] AllMentionCategories =
    [
        MentionCategory.All,
        MentionCategory.Devices,
        MentionCategory.Agents,
        MentionCategory.Sessions,
        MentionCategory.Files,
        MentionCategory.Skills,
    ];

    private readonly List<MentionToken> _mentions = [];
    private readonly Dictionary<(string Kind, string TargetId), ConversationMentionTarget> _mentionTargetMap = [];
    private readonly List<ConversationAttachment> _attachments = [];
    private IReadOnlyList<ConversationMentionTarget> _hostMentionTargets = [];
    private IReadOnlyList<ConversationMentionTarget> _crossHostMentionTargets = [];
    private IReadOnlyList<ConversationMentionTarget> _workspaceFileTargets = [];

    // The queue gives back plain text, so editing a queued message looks up here whom its tokens meant.
    // By token text, the latest wins.
    private readonly Dictionary<string, MentionToken> _sentMentions = new(StringComparer.Ordinal);

    // The queue only carries paths, so editing a queued message looks up here what each one was called.
    private readonly Dictionary<string, ConversationAttachment> _sentAttachments = new(StringComparer.Ordinal);

    public event Action? Changed;

    public string Draft { get; private set; } = string.Empty;
    public string? StagedQuote { get; private set; }
    public bool IsVoiceMode { get; private set; }
    public bool IsCancelling { get; private set; }
    public bool IsSending { get; private set; }
    public bool IsExpanded { get; private set; }
    public bool ShowJumpToEnd { get; private set; }
    public string? UploadText { get; private set; }
    public string? Notice { get; private set; }
    public ComposerTray Tray { get; private set; }
    public ComposerSheet Sheet { get; private set; }
    public ConversationDetails Details { get; private set; } = ConversationDetails.Empty;
    public MentionCategory SelectedMentionCategory { get; private set; } = MentionCategory.All;
    public bool IsLoadingMentionFiles { get; private set; }
    public ConversationDispatchedTask? LastDispatchedTask { get; private set; }
    public string? LastDispatchedSummary { get; private set; }
    public IReadOnlyList<ConversationAttachment> Attachments => _attachments;

    public bool HasInput => !string.IsNullOrWhiteSpace(Draft) || _attachments.Count > 0 || !string.IsNullOrEmpty(StagedQuote);
    public bool CanSend => HasInput && !IsSending && UploadText is null;

    /// <summary>Short banner text when the draft contains cross-device direct-dispatch mentions, or null otherwise.</summary>
    public string? DirectDispatchBanner
    {
        get
        {
            var active = MentionText.DistinctInOrder(MentionText.Scan(Draft, _mentions));
            var hasDirect = active.Any(static t => MobileMentionKinds.IsDirectDispatch(t.Kind));
            if (!hasDirect) return null;
            var hasHostCollab = active.Any(static t => MobileMentionKinds.IsHostCollab(t.Kind));
            return MobileLangResources.Get(hasHostCollab
                ? MobileLangResourceKind.MentionDirectDispatchMixedBanner
                : MobileLangResourceKind.MentionDirectDispatchBanner);
        }
    }

    public void NotifyChanged() => Changed?.Invoke();

    public void SetDraft(string? value)
    {
        Draft = value ?? string.Empty;
        if (!IsMentioning && SelectedMentionCategory != MentionCategory.All)
        {
            SelectedMentionCategory = MentionCategory.All;
        }

        NotifyChanged();
    }

    /// <summary>Appends an <c>@</c> trigger so phone users can open the mention picker in one tap.</summary>
    public void StartMention()
    {
        var lead = Draft.Length > 0 && !char.IsWhiteSpace(Draft[^1]) ? " " : string.Empty;
        Draft += lead + "@";
        SelectedMentionCategory = MentionCategory.All;
        NotifyChanged();
    }

    public void SetVoiceMode(bool value)
    {
        IsVoiceMode = value;
        NotifyChanged();
    }

    public void SetCancelling(bool value)
    {
        IsCancelling = value;
        NotifyChanged();
    }

    public void SetSending(bool value) => Set(IsSending, value, v => IsSending = v);
    public void SetExpanded(bool value) => Set(IsExpanded, value, v => IsExpanded = v);
    public void SetShowJumpToEnd(bool value) => Set(ShowJumpToEnd, value, v => ShowJumpToEnd = v);
    public void SetUploadText(string? value) => Set(UploadText, value, v => UploadText = v);
    public void SetNotice(string? value) => Set(Notice, value, v => Notice = v);
    public void SetSheet(ComposerSheet value) => Set(Sheet, value, v => Sheet = v);
    public void SetLoadingMentionFiles(bool value) => Set(IsLoadingMentionFiles, value, v => IsLoadingMentionFiles = v);
    public void SelectMentionCategory(MentionCategory category) => Set(SelectedMentionCategory, category, v => SelectedMentionCategory = v);
    public void ToggleTray(ComposerTray tray) => Set(Tray, Tray == tray ? ComposerTray.None : tray, v => Tray = v);

    public void SetDispatchedTask(ConversationDispatchedTask? task, string? summary)
    {
        LastDispatchedTask = task;
        LastDispatchedSummary = summary;
        NotifyChanged();
    }

    public void ClearDispatchedTask() => SetDispatchedTask(null, null);

    public void SetDetails(ConversationDetails value)
    {
        if (ReferenceEquals(Details, value)) return;
        Details = value;
        NotifyChanged();
    }

    // The timeline reports in on every frame it moves; only a real change may repaint the composer.
    private void Set<T>(T current, T value, Action<T> apply)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        apply(value);
        NotifyChanged();
    }

    /// <summary>Adds an uploaded or workspace file. A picture is also named in the text, so a sentence can say which one it means.</summary>
    public void AddAttachment(string name, string remotePath, bool isImage)
    {
        if (!isImage && _attachments.Any(a => string.Equals(a.RemotePath, remotePath, StringComparison.Ordinal)))
        {
            return;
        }

        if (isImage)
        {
            var label = MobileLangResources.Format(MobileLangResourceKind.UploadImageLabel, MentionText.NextImageNumber(_mentions));
            var token = MentionText.BuildImageToken(label);
            _mentions.Add(token);
            Draft = MentionText.InsertToken(Draft, Draft.Length, Draft.Length, token.Text).Text;
            name = label;
        }

        _attachments.Add(new ConversationAttachment(name, remotePath, isImage));
        NotifyChanged();
    }

    public void RemoveAttachment(ConversationAttachment attachment)
    {
        _attachments.Remove(attachment);
        if (_mentions.FirstOrDefault(m => m.Kind == MentionText.ImageKind && m.TargetId == attachment.Name) is { } token)
        {
            var spans = MentionText.Scan(Draft, _mentions).Where(s => s.Token == token).ToList();
            _mentions.Remove(token);
            for (var i = spans.Count - 1; i >= 0; i--)
            {
                var end = spans[i].End < Draft.Length && Draft[spans[i].End] == ' ' ? spans[i].End + 1 : spans[i].End;
                Draft = Draft.Remove(spans[i].Start, end - spans[i].Start);
            }
        }

        NotifyChanged();
    }

    /// <summary>Puts a queued message back for editing, after anything already being written.</summary>
    public void RestoreQueued(ConversationQueuedPrompt prompt)
    {
        if (!string.IsNullOrWhiteSpace(prompt.Text))
        {
            Draft = string.IsNullOrWhiteSpace(Draft) ? prompt.Text : $"{Draft.TrimEnd()}\n{prompt.Text}";
        }

        foreach (var span in MentionText.Scan(prompt.Text, _sentMentions.Values))
        {
            if (!_mentions.Contains(span.Token)) _mentions.Add(span.Token);
        }

        foreach (var path in prompt.Attachments)
        {
            var name = Path.GetFileName(path) is { Length: > 0 } file ? file : path;
            var attachment = _sentAttachments.GetValueOrDefault(path)
                ?? new ConversationAttachment(name, path, ConversationAttachments.IsImageName(name));
            if (_attachments.Any(a => a.RemotePath == attachment.RemotePath)) continue;
            _attachments.Add(attachment);

            // The token is still in the restored text; knowing it again keeps removal and numbering right.
            var token = MentionText.BuildImageToken(attachment.Name);
            if (attachment.IsImage && !_mentions.Contains(token)) _mentions.Add(token);
        }

        Tray = ComposerTray.None;
        NotifyChanged();
    }

    /// <summary>Gives a message back that could not be sent, unless something new was written meanwhile.</summary>
    public void Restore(TakenMessage message)
    {
        if (!HasInput)
        {
            Draft = message.Draft;
            StagedQuote = message.Quote;
            _attachments.AddRange(message.Attachments);
            _mentions.Clear();
            _mentions.AddRange(message.Tokens);
            _mentionTargetMap.Clear();
            if (message.MentionTargets is not null)
            {
                foreach (var (key, target) in message.MentionTargets) _mentionTargetMap[key] = target;
            }
        }

        NotifyChanged();
    }

    public void StageQuote(string? selection)
    {
        var normalized = selection is null ? string.Empty : QuoteText.Normalize(selection);
        StagedQuote = normalized.Length > 0 ? normalized : null;
        NotifyChanged();
    }

    /// <summary>Returns the message to send and clears the composer, or null when there is nothing to send.</summary>
    public TakenMessage? TakeMessage()
    {
        if (!CanSend) return null;
        var body = Draft.Trim();

        var composed = string.IsNullOrEmpty(StagedQuote)
            ? body
            : $"> {StagedQuote.Replace("\n", "\n> ", StringComparison.Ordinal)}\n\n{body}";

        var taken = new TakenMessage(
            composed.Trim(),
            Draft,
            StagedQuote,
            [.. _attachments],
            [.. _mentions],
            new Dictionary<(string Kind, string TargetId), ConversationMentionTarget>(_mentionTargetMap));
        foreach (var span in MentionText.Scan(Draft, _mentions)) _sentMentions[span.Token.Text] = span.Token;
        foreach (var attachment in _attachments) _sentAttachments[attachment.RemotePath] = attachment;

        Draft = string.Empty;
        StagedQuote = null;
        IsExpanded = false;
        Notice = null;
        SelectedMentionCategory = MentionCategory.All;
        _attachments.Clear();
        _mentions.Clear();
        _mentionTargetMap.Clear();
        NotifyChanged();
        return taken;
    }

    /// <summary>An <c>@</c> is being typed, so the page should have the targets at hand.</summary>
    public bool IsMentioning => FindMention() is not null;

    public void SetMentionTargets(IReadOnlyList<ConversationMentionTarget> targets)
    {
        _hostMentionTargets = targets;
        NotifyChanged();
    }

    public void SetCrossHostMentionTargets(IReadOnlyList<ConversationMentionTarget> targets)
    {
        if (_crossHostMentionTargets.SequenceEqual(targets)) return;
        _crossHostMentionTargets = targets;
        NotifyChanged();
    }

    public void SetWorkspaceFileTargets(IReadOnlyList<ConversationMentionTarget> targets)
    {
        _workspaceFileTargets = targets;
        NotifyChanged();
    }

    private MentionQuery? FindMention() => MentionText.FindQuery(Draft, Draft.Length, MentionText.Scan(Draft, _mentions));

    private IReadOnlyList<ConversationSlashCommand> ActiveCommands()
    {
        if (Details.Choices.SlashCommands.Count > 0) return Details.Choices.SlashCommands;
        if (Details.Choices.Commands.Count > 0)
        {
            return
            [
                .. Details.Choices.Commands
                    .Where(static c => c.Length > 1 && c[0] is '/' or '$')
                    .Select(static c => new ConversationSlashCommand(c[1..], Prefix: c[..1], IsSkill: c[0] == '$')),
            ];
        }

        return BuiltInSlashCommands;
    }

    private static char? SkillSigilOf(IReadOnlyList<ConversationSlashCommand> commands) =>
        commands.Any(static c => c.EffectivePrefix == "$") ? '$' : null;

    /// <summary>The token for a target, for example <c>@Codex（重构登录）</c>; unique among those already in the draft.</summary>
    private string TokenOf(ConversationMentionTarget target)
    {
        if (target.IsFile) return target.Name;
        if (target.IsSkill) return target.SkillCommand?.InsertToken ?? target.Name;
        var tokenName = target.IsRemoteSession && !string.IsNullOrWhiteSpace(target.HostName)
            ? $"{target.HostName}·{target.Name}"
            : target.Name.TrimStart('@');
        return MentionText.BuildLabel(
            tokenName,
            target.IsSession ? target.Detail : null,
            target.Kind,
            target.TargetId,
            _mentions);
    }

    public void ApplySuggestion(ComposerSuggestion suggestion)
    {
        var spans = MentionText.Scan(Draft, _mentions);
        if (suggestion.Target is { } target)
        {
            var mention = MentionText.FindQuery(Draft, Draft.Length, spans);
            var start = mention?.Start ?? Draft.Length;
            var end = mention?.End ?? Draft.Length;

            if (target.IsFile)
            {
                var remotePath = target.FileRemotePath ?? target.TargetId;
                if (!string.IsNullOrWhiteSpace(remotePath)
                    && !_attachments.Any(a => string.Equals(a.RemotePath, remotePath, StringComparison.Ordinal)))
                {
                    var displayName = Path.GetFileName(target.Name) is { Length: > 0 } file ? file : target.Name;
                    _attachments.Add(new ConversationAttachment(displayName, remotePath, IsImage: false));
                }

                Draft = string.Concat(Draft.AsSpan(0, start), Draft.AsSpan(end));
                SelectedMentionCategory = MentionCategory.All;
                NotifyChanged();
                return;
            }

            if (target.IsSkill)
            {
                var insertText = target.SkillCommand?.InsertToken ?? suggestion.Text;
                var skillToken = new MentionToken(MentionText.SkillKind, target.TargetId, insertText);
                if (!_mentions.Any(m => m.Kind == skillToken.Kind && m.TargetId == skillToken.TargetId)) _mentions.Add(skillToken);
                Draft = MentionText.InsertToken(Draft, start, end, insertText).Text;
                SelectedMentionCategory = MentionCategory.All;
                NotifyChanged();
                return;
            }

            var token = new MentionToken(target.Kind, target.TargetId, suggestion.Text, target.AgentId);
            if (!_mentions.Any(m => m.Kind == token.Kind && m.TargetId == token.TargetId)) _mentions.Add(token);
            _mentionTargetMap[(target.Kind, target.TargetId)] = target;
            Draft = MentionText.InsertToken(Draft, start, end, token.Text).Text;
            SelectedMentionCategory = MentionCategory.All;
            NotifyChanged();
            return;
        }

        var commands = ActiveCommands();
        if (SlashCommandText.FindQuery(Draft, Draft.Length, spans, SkillSigilOf(commands)) is { } slash)
        {
            var aliases = suggestion.Command is { } cmd ? new[] { cmd.Name } : null;
            Draft = SlashCommandText.ApplyInsertion(Draft, Draft.Length, slash, suggestion.Text, aliases).Text;
            if (suggestion.Command is { IsSkill: true } skill)
            {
                var skillToken = new MentionToken(MentionText.SkillKind, skill.Name, skill.InsertToken);
                if (!_mentions.Any(m => m.Kind == skillToken.Kind && m.TargetId == skillToken.TargetId)) _mentions.Add(skillToken);
            }
        }

        NotifyChanged();
    }

    /// <summary>Computes slash/skill suggestions when a <c>/</c> or <c>$</c> trigger is active ahead of any <c>@</c> trigger.</summary>
    public IReadOnlyList<ComposerSuggestion> ComputeSlashSuggestions()
    {
        if (string.IsNullOrEmpty(Draft)) return [];
        var spans = MentionText.Scan(Draft, _mentions);
        var commands = ActiveCommands();
        var slash = SlashCommandText.FindQuery(Draft, Draft.Length, spans, SkillSigilOf(commands));
        if (slash is not { } slashQuery) return [];
        if (MentionText.FindQuery(Draft, Draft.Length, spans) is { } mention && mention.Start > slashQuery.Start) return [];

        var q = slashQuery.Query.StartsWith("skill:", StringComparison.Ordinal) ? slashQuery.Query[6..] : slashQuery.Query;
        var scored = new List<(int Rank, ConversationSlashCommand Command)>();
        foreach (var command in commands)
        {
            if (!slashQuery.IsLeading && !command.IsSkill) continue;
            var rank = q.Length == 0 ? 0
                : string.Equals(command.Name, q, StringComparison.OrdinalIgnoreCase) ? 0
                : command.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
                : command.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 2
                : command.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ? 3
                : -1;
            if (rank >= 0) scored.Add((rank, command));
        }

        return
        [
            .. scored
                .OrderBy(static item => item.Rank)
                .Take(MaxSlashSuggestions)
                .Select(static item => new ComposerSuggestion(item.Command.InsertToken, Command: item.Command)),
        ];
    }

    /// <summary>Computes the multi-category <c>@</c> mention picker snapshot, or null when no mention query is active.</summary>
    public MentionPickerSnapshot? ComputeMentionPicker()
    {
        if (string.IsNullOrEmpty(Draft)) return null;
        var spans = MentionText.Scan(Draft, _mentions);
        var mention = MentionText.FindQuery(Draft, Draft.Length, spans);
        if (mention is not { } mentionQuery) return null;

        var commands = ActiveCommands();
        if (SlashCommandText.FindQuery(Draft, Draft.Length, spans, SkillSigilOf(commands)) is { } slash && slash.Start >= mentionQuery.Start)
        {
            return null;
        }

        var all = CollectMentionTargets(commands);
        var q = mentionQuery.Query.Trim();
        var matched = new List<(int Priority, ConversationMentionTarget Target)>(all.Count);
        int deviceCount = 0, agentCount = 0, sessionCount = 0, fileCount = 0, skillCount = 0;

        foreach (var target in all)
        {
            var rank = ScoreMentionMatch(target, q);
            if (rank < 0) continue;

            var sourceOrder = target.Kind switch
            {
                CollabMentionKinds.DeviceAgent or CollabMentionKinds.Session or CollabMentionKinds.Agent => 0,
                MobileMentionKinds.RemoteDeviceAgent => 1,
                MobileMentionKinds.RemoteSession => 2,
                MobileMentionKinds.File => 3,
                MentionText.SkillKind => 4,
                _ => 5,
            };

            matched.Add((rank * 10 + sourceOrder, target));

            switch (target.Category)
            {
                case MentionCategory.Devices: deviceCount++; break;
                case MentionCategory.Agents: agentCount++; break;
                case MentionCategory.Sessions: sessionCount++; break;
                case MentionCategory.Files: fileCount++; break;
                case MentionCategory.Skills: skillCount++; break;
            }
        }

        var hasAnyOverall = matched.Count > 0 || (SelectedMentionCategory == MentionCategory.Files && IsLoadingMentionFiles);
        if (!hasAnyOverall) return null;

        var categories = new List<MentionCategoryCount>(AllMentionCategories.Length);
        foreach (var cat in AllMentionCategories)
        {
            var count = cat switch
            {
                MentionCategory.All => matched.Count,
                MentionCategory.Devices => deviceCount,
                MentionCategory.Agents => agentCount,
                MentionCategory.Sessions => sessionCount,
                MentionCategory.Files => fileCount,
                MentionCategory.Skills => skillCount,
                _ => 0,
            };
            categories.Add(new MentionCategoryCount(cat, count));
        }

        var category = SelectedMentionCategory;
        var limit = category == MentionCategory.All ? MaxAllMentionSuggestions : MaxCategoryMentionSuggestions;
        var items = matched
            .Where(item => category == MentionCategory.All || item.Target.Category == category)
            .OrderBy(static item => item.Priority)
            .Take(limit)
            .Select(item => new ComposerSuggestion(TokenOf(item.Target), item.Target))
            .ToList();

        var isEmptyCategory = items.Count == 0 && !(category == MentionCategory.Files && IsLoadingMentionFiles);
        return new MentionPickerSnapshot(items, categories, category, IsLoadingMentionFiles, isEmptyCategory);
    }

    public IReadOnlyList<ComposerSuggestion> ComputeSuggestions()
    {
        var slash = ComputeSlashSuggestions();
        if (slash.Count > 0) return slash;
        return ComputeMentionPicker()?.Items ?? [];
    }

    private List<ConversationMentionTarget> CollectMentionTargets(IReadOnlyList<ConversationSlashCommand> commands)
    {
        var all = new List<ConversationMentionTarget>(_hostMentionTargets.Count + _crossHostMentionTargets.Count + _workspaceFileTargets.Count);
        var hostDeviceAgents = new HashSet<(string HostId, string AgentId)>();
        var hostSessionIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in _hostMentionTargets)
        {
            if (raw.Kind == CollabMentionKinds.DeviceAgent
                && CollabMentionKinds.TryParseDeviceAgent(raw.TargetId, out var devHostId, out var devAgentId))
            {
                hostDeviceAgents.Add((devHostId, devAgentId.ToLowerInvariant()));
            }
            else if (raw.Kind == CollabMentionKinds.Session)
            {
                hostSessionIds.Add(raw.TargetId);
            }

            all.Add(raw);
        }

        foreach (var target in _crossHostMentionTargets)
        {
            if (target.Kind == MobileMentionKinds.RemoteDeviceAgent
                && CollabMentionKinds.TryParseDeviceAgent(target.TargetId, out var devHostId, out var devAgentId)
                && hostDeviceAgents.Contains((devHostId, devAgentId.ToLowerInvariant())))
            {
                continue;
            }

            if (target.Kind == MobileMentionKinds.RemoteSession
                && target.TargetSession is { } remoteSession
                && hostSessionIds.Contains(remoteSession.Id))
            {
                continue;
            }

            all.Add(target);
        }

        all.AddRange(_workspaceFileTargets);

        foreach (var cmd in commands)
        {
            if (!cmd.IsSkill) continue;
            all.Add(new ConversationMentionTarget(
                Kind: MentionText.SkillKind,
                TargetId: cmd.Name,
                Name: cmd.InsertToken,
                Detail: cmd.Name,
                Subtitle: string.IsNullOrWhiteSpace(cmd.Description) ? null : cmd.Description,
                SkillCommand: cmd));
        }

        return all;
    }

    /// <summary>0 on exact match, 1 on prefix match, 2 on substring match, -1 when nothing matches.</summary>
    private static int ScoreMentionMatch(ConversationMentionTarget target, string query)
    {
        if (query.Length == 0) return 0;

        if (string.Equals(target.Name, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(target.TargetId, query, StringComparison.OrdinalIgnoreCase)
            || (target.Aliases?.Any(a => string.Equals(a, query, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return 0;
        }

        if (target.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || (target.HostName?.StartsWith(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.AgentId?.StartsWith(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.Aliases?.Any(a => a.StartsWith(query, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return 1;
        }

        if (target.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (target.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.HostName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || target.TargetId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (target.AgentId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.Subtitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.Aliases?.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return 2;
        }

        return -1;
    }
}
