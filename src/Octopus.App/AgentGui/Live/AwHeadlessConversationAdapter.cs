using System.ComponentModel;
using System.Globalization;
using System.Text;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Headless;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Attaches a desktop <see cref="AwAgentGuiTabState"/> / <see cref="AwAgentGuiTabView"/> directly to an existing
/// live <see cref="HeadlessAcpConversation"/> (for example a background collaboration child task started via
/// <see cref="HeadlessCollabHandler"/>) without spawning a second concurrent ACP subprocess for the same session.
/// </summary>
public sealed class AwHeadlessConversationAdapter : IDisposable
{
    private readonly HeadlessAcpConversation _conversation;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly AwCollabBridge? _collabBridge;
    private readonly Action? _onActivityStateChanged;
    private readonly List<string> _effortOptionIds = [];

    private IAcpAttachment? _attachment;
    private bool _syncingComposer;
    private bool _disposed;

    public AwHeadlessConversationAdapter(
        HeadlessAcpConversation conversation,
        AwAgentGuiTabState state,
        AwUiDispatcher? dispatcher = null,
        AwCollabBridge? collabBridge = null,
        Action? onActivityStateChanged = null)
    {
        _conversation = conversation ?? throw new ArgumentNullException(nameof(conversation));
        State = state ?? throw new ArgumentNullException(nameof(state));
        _dispatcher = dispatcher;
        _collabBridge = collabBridge;
        _onActivityStateChanged = onActivityStateChanged;
    }

    public HeadlessAcpConversation Conversation => _conversation;

    public AwAgentGuiTabState State { get; }

    public string ItemId => _conversation.ItemId;

    public bool IsAttached => _attachment is not null && !_disposed;

    public bool IsBusy => _conversation.IsBusy;

    public bool IsConnected => _conversation.IsConnected;

    /// <summary>
    /// Attaches to the live <see cref="HeadlessAcpConversation"/>, hydrates the initial <see cref="AcpSnapshotMessage"/>
    /// onto <see cref="State"/>, and subscribes to incremental <see cref="AcpUpdateMessage"/> frames.
    /// </summary>
    public void Attach()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_attachment is not null)
        {
            return;
        }

        var attachment = _conversation.Attach(OnConversationUpdate);
        _attachment = attachment;
        State.Composer.PropertyChanged += HandleComposerPropertyChanged;

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                ApplySnapshotCore(attachment.Snapshot);
            }
        });
    }

    /// <summary>Wires <see cref="AwAgentGuiTabView"/> interactive callbacks directly to the live headless conversation.</summary>
    public void BindToTabView(AwAgentGuiTabView tabView)
    {
        ArgumentNullException.ThrowIfNull(tabView);

        tabView.OnSend = payload => _ = SendPromptAsync(payload, immediate: false);
        tabView.OnEnqueuePrompt = payload => _ = SendPromptAsync(payload, immediate: false);
        tabView.OnStop = () => _ = CancelTurnAsync();
        tabView.OnReconnect = () => _ = ReconnectAsync(clearResumeSession: false);
        tabView.OnClearTimeline = () => _ = ResetConversationAsync();
        tabView.OnClearQueue = () => _ = ManageQueueAsync(AcpQueueActions.Clear, promptId: null);
        tabView.OnRemoveQueuedItem = promptId => _ = ManageQueueAsync(AcpQueueActions.Remove, promptId);
        tabView.OnSendQueuedNow = queued =>
        {
            if (queued is not null && !string.IsNullOrWhiteSpace(queued.Id))
            {
                _ = ManageQueueAsync(AcpQueueActions.SendNow, queued.Id);
            }
        };
    }

    /// <summary>Sends or queues a user prompt on the attached live headless conversation.</summary>
    public async Task<bool> SendPromptAsync(AwComposerSendPayload payload, bool immediate = false)
    {
        if (_disposed || payload is null)
        {
            return false;
        }

        var displayText = payload.Text?.Trim() ?? string.Empty;
        var attachments = new List<string>(payload.Attachments.Count);
        foreach (var att in payload.Attachments)
        {
            if (!string.IsNullOrWhiteSpace(att.FullPath))
            {
                attachments.Add(att.FullPath);
            }
        }

        if (displayText.Length == 0 && attachments.Count == 0)
        {
            return false;
        }

        string? agentText = null;
        if (_collabBridge is not null && payload.Mentions is { Count: > 0 } mentions)
        {
            var enriched = _collabBridge.AppendMentionContext(ItemId, displayText, mentions);
            if (!string.Equals(enriched, displayText, StringComparison.Ordinal))
            {
                agentText = enriched;
            }
        }

        try
        {
            await _conversation.EnqueuePromptAsync(
                new AcpPromptMessage
                {
                    ItemId = ItemId,
                    Text = displayText,
                    Attachments = attachments.Count > 0 ? attachments : null,
                    Immediate = immediate,
                },
                agentText: agentText).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Octopus.Remote.Protocol.RemoteException)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    State.ErrorBanner = ex.Message;
                }
            });
            return false;
        }
    }

    public async Task CancelTurnAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _conversation.CancelTurnAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    public async Task ReconnectAsync(bool clearResumeSession = false)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _conversation.ReconnectAsync(clearResumeSession).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    public async Task ResetConversationAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _conversation.ResetConversationAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        State.Composer.PropertyChanged -= HandleComposerPropertyChanged;

        var attachment = Interlocked.Exchange(ref _attachment, null);
        attachment?.Dispose();
    }

    private void OnConversationUpdate(AcpUpdateMessage update)
    {
        if (_disposed || update is null)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            ApplyUpdateCore(update);
        });
    }

    private void ApplySnapshotCore(AcpSnapshotMessage snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.AgentId))
        {
            State.AgentId = snapshot.AgentId;
            State.Composer.AgentId = snapshot.AgentId;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.AgentName))
        {
            State.AgentName = snapshot.AgentName;
            State.Composer.AgentName = snapshot.AgentName;
        }

        ApplyStateFields(snapshot.State, snapshot.StatusDetail, snapshot.ErrorText);

        State.BeginMessageBatch();
        try
        {
            State.Messages.Clear();
            foreach (var entry in snapshot.Entries)
            {
                State.Messages.Add(CreateTimelineMessage(entry));
            }
        }
        finally
        {
            State.EndMessageBatch();
        }

        ApplyQueuedPrompts(snapshot.QueuedPrompts);
        ApplyTasks(snapshot.Tasks);
        if (snapshot.Composer is not null)
        {
            ApplyComposer(snapshot.Composer);
        }

        if (snapshot.Telemetry is not null)
        {
            ApplyTelemetry(snapshot.Telemetry);
        }
    }

    private void ApplyUpdateCore(AcpUpdateMessage update)
    {
        if (!string.IsNullOrWhiteSpace(update.AgentId))
        {
            State.AgentId = update.AgentId;
            State.Composer.AgentId = update.AgentId;
        }

        if (!string.IsNullOrWhiteSpace(update.AgentName))
        {
            State.AgentName = update.AgentName;
            State.Composer.AgentName = update.AgentName;
        }

        var stateChanged = false;
        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            stateChanged = update.State is not null;
            ApplyStateFields(update.State, update.StatusDetail, update.ErrorText);
        }

        if (update.Removed is { Count: > 0 })
        {
            var removedSet = new HashSet<string>(update.Removed, StringComparer.Ordinal);
            for (var i = State.Messages.Count - 1; i >= 0; i--)
            {
                if (removedSet.Contains(State.Messages[i].Id))
                {
                    State.Messages.RemoveAt(i);
                }
            }
        }

        if (update.Upserts is { Count: > 0 })
        {
            foreach (var upsert in update.Upserts)
            {
                UpsertTimelineMessage(upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 })
        {
            foreach (var delta in update.BlockDeltas)
            {
                ApplyBlockDelta(delta);
            }
        }

        if (update.QueuedPrompts is not null)
        {
            ApplyQueuedPrompts(update.QueuedPrompts);
        }

        if (update.Tasks is not null)
        {
            ApplyTasks(update.Tasks);
        }

        if (update.Composer is not null)
        {
            ApplyComposer(update.Composer);
        }

        if (update.Telemetry is not null)
        {
            ApplyTelemetry(update.Telemetry);
        }

        if (stateChanged)
        {
            _onActivityStateChanged?.Invoke();
        }
    }

    private void ApplyStateFields(string? acpState, string? statusDetail, string? errorText)
    {
        if (acpState is not null)
        {
            var isConnecting = string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
            var isWorking = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase);
            var isWaiting = string.Equals(acpState, AcpStates.Waiting, StringComparison.OrdinalIgnoreCase);

            State.IsConnecting = isConnecting;
            State.IsBusy = isConnecting || isWorking || isWaiting;
            State.Composer.IsTurnActive = isWorking || isWaiting;
            if (!isWorking && !isWaiting)
            {
                State.Composer.IsCancelling = false;
            }
        }

        if (statusDetail is not null)
        {
            State.StatusText = statusDetail;
            if (State.IsConnecting && !string.IsNullOrWhiteSpace(statusDetail))
            {
                State.LoadingStatusText = statusDetail;
            }
        }
        else if (State.IsConnecting && string.IsNullOrWhiteSpace(State.LoadingStatusText))
        {
            State.LoadingStatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting);
        }

        if (errorText is not null)
        {
            State.ErrorBanner = string.IsNullOrWhiteSpace(errorText) ? null : errorText;
        }
    }

    private void UpsertTimelineMessage(AcpEntryMessage entry)
    {
        var existingIndex = -1;
        for (var i = 0; i < State.Messages.Count; i++)
        {
            if (string.Equals(State.Messages[i].Id, entry.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        var mapped = CreateTimelineMessage(entry);
        if (existingIndex >= 0)
        {
            State.Messages[existingIndex] = mapped;
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.AfterId))
        {
            for (var i = 0; i < State.Messages.Count; i++)
            {
                if (string.Equals(State.Messages[i].Id, entry.AfterId, StringComparison.Ordinal))
                {
                    State.Messages.Insert(i + 1, mapped);
                    return;
                }
            }
        }

        State.Messages.Add(mapped);
    }

    private void ApplyBlockDelta(AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrWhiteSpace(delta.EntryId) || string.IsNullOrEmpty(delta.AppendText))
        {
            return;
        }

        var target = State.Messages.FirstOrDefault(m => string.Equals(m.Id, delta.EntryId, StringComparison.Ordinal));
        if (target is null)
        {
            target = new AwTimelineMessageItem
            {
                Id = delta.EntryId,
                Kind = AwTimelineItemKind.Assistant,
                AgentId = State.AgentId,
                AuthorName = State.AgentName,
                IsStreaming = delta.IsStreaming ?? true,
            };
            State.Messages.Add(target);
        }

        if (string.Equals(delta.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase))
        {
            target.ThinkingText += delta.AppendText;
        }
        else
        {
            target.MarkdownText += delta.AppendText;
            target.Text += delta.AppendText;
        }

        if (delta.IsStreaming is { } streaming)
        {
            target.IsStreaming = streaming;
        }

        State.NotifyStreamingChunkReceived();
    }

    private AwTimelineMessageItem CreateTimelineMessage(AcpEntryMessage entry)
    {
        var kind = entry.Kind switch
        {
            AcpEntryKinds.User => AwTimelineItemKind.User,
            AcpEntryKinds.Permission or AcpEntryKinds.Question => AwTimelineItemKind.Approval,
            AcpEntryKinds.AgentSwitch => AwTimelineItemKind.System,
            _ => !string.IsNullOrWhiteSpace(entry.ErrorText) ? AwTimelineItemKind.Error : AwTimelineItemKind.Assistant,
        };

        var markdown = BuildEntryMarkdown(entry);
        var thinking = BuildEntryThinking(entry);
        var entryId = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N")[..8] : entry.Id;

        var item = new AwTimelineMessageItem
        {
            Id = entryId,
            Kind = kind,
            AgentId = entry.AgentId ?? State.AgentId,
            AuthorName = kind == AwTimelineItemKind.User ? "You" : (entry.AgentName ?? State.AgentName),
            Text = entry.Text ?? markdown,
            MarkdownText = markdown,
            ThinkingText = thinking,
            IsStreaming = entry.IsStreaming,
            LiveStatusText = entry.Duration ?? string.Empty,
        };

        if (entry.Attachments is { Count: > 0 })
        {
            foreach (var name in entry.Attachments)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    item.Attachments.Add(new AwAttachmentChip(
                        Id: "att-" + Guid.NewGuid().ToString("N")[..8],
                        Label: name,
                        FullPath: name,
                        CanRemove: false));
                }
            }
        }

        if (entry.Tools is { Count: > 0 })
        {
            foreach (var tool in entry.Tools)
            {
                var status = MapToolStatus(tool.Status);
                var step = new AwToolCallStep
                {
                    Id = string.IsNullOrWhiteSpace(tool.Id) ? Guid.NewGuid().ToString("N")[..8] : tool.Id,
                    Kind = string.IsNullOrWhiteSpace(tool.Kind) ? "other" : tool.Kind,
                    Title = string.IsNullOrWhiteSpace(tool.Title) ? tool.Kind : tool.Title,
                    Target = tool.Path ?? tool.Command ?? string.Empty,
                    PrimaryPath = tool.Path ?? string.Empty,
                    Status = status,
                    CommandPreview = tool.Command ?? string.Empty,
                    TerminalOutput = tool.Output ?? string.Empty,
                    ExitCode = tool.ExitCode,
                    DiffFilePath = tool.Path,
                };
                if (tool.Diff is { Count: > 0 })
                {
                    foreach (var line in tool.Diff)
                    {
                        var diffLine = line ?? string.Empty;
                        var diffKind = diffLine.StartsWith('+')
                            ? AwDiffLineKind.Add
                            : diffLine.StartsWith('-')
                                ? AwDiffLineKind.Remove
                                : AwDiffLineKind.Context;
                        step.DiffLines.Add(new AwDiffLine(diffKind, diffLine));
                    }
                }

                item.ToolCalls.Add(step);
            }
        }

        if (entry.Permission is { } permission)
        {
            item.Approval = BuildPermissionApprovalCard(entryId, permission);
        }
        else if (entry.Question is { } question)
        {
            item.Approval = BuildQuestionApprovalCard(entryId, question);
        }

        return item;
    }

    private AwApprovalCardState BuildPermissionApprovalCard(string entryId, AcpPermissionMessage permission)
    {
        var allowOptionId = permission.Options.FirstOrDefault(static o =>
                string.Equals(o.Detail, "allow_once", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Detail, "allow", StringComparison.OrdinalIgnoreCase))?.Id
            ?? permission.Options.FirstOrDefault()?.Id;
        var allowAlwaysOptionId = permission.Options.FirstOrDefault(static o =>
            string.Equals(o.Detail, "allow_always", StringComparison.OrdinalIgnoreCase))?.Id;
        var rejectOptionId = permission.Options.FirstOrDefault(static o =>
            string.Equals(o.Detail, "reject_once", StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Detail, "reject_always", StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Detail, "reject", StringComparison.OrdinalIgnoreCase))?.Id;

        var card = new AwApprovalCardState
        {
            Id = entryId,
            Kind = AwApprovalKind.ToolPermission,
            Title = permission.Title ?? string.Empty,
            Description = permission.Detail ?? string.Empty,
            WarningMessage = permission.Warning ?? string.Empty,
            SupportsApproveAlways = !string.IsNullOrWhiteSpace(allowAlwaysOptionId),
            IsResolved = permission.IsResolved,
            ResolutionText = permission.ResolvedSummary ?? string.Empty,
        };

        foreach (var opt in permission.Options)
        {
            var variant = opt.Detail is "allow_once" or "allow" or "allow_always"
                ? "primary"
                : opt.Detail is "reject_once" or "reject_always" or "reject"
                    ? "danger"
                    : "secondary";
            card.ActionOptions.Add(new AwApprovalActionOption(
                Id: opt.Id,
                Label: string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label,
                Variant: variant));
        }

        card.OnSelectActionOption = (_, optionId) => Discard(RespondPermissionAsync(entryId, optionId));
        card.OnApprove = _ => Discard(RespondPermissionAsync(entryId, allowOptionId));
        card.OnApproveAlways = _ => Discard(RespondPermissionAsync(entryId, allowAlwaysOptionId ?? allowOptionId));
        card.OnReject = _ => Discard(RespondPermissionAsync(entryId, rejectOptionId));
        card.OnDecline = _ => Discard(RespondPermissionAsync(entryId, rejectOptionId));
        return card;
    }

    private AwApprovalCardState BuildQuestionApprovalCard(string entryId, AcpQuestionMessage question)
    {
        var card = new AwApprovalCardState
        {
            Id = entryId,
            Kind = AwApprovalKind.UserInput,
            Title = question.Title ?? string.Empty,
            IsResolved = question.IsResolved,
            ResolutionText = question.ResolvedSummary ?? string.Empty,
        };

        foreach (var field in question.Fields)
        {
            var qState = new AwApprovalQuestionState
            {
                Id = field.Id,
                Prompt = field.Prompt ?? string.Empty,
                MultiSelect = field.MultiSelect,
                AllowFreeText = field.AllowFreeText,
            };
            foreach (var choice in field.Choices)
            {
                qState.Options.Add(new AwChoiceItem(
                    Id: choice.Id,
                    Label: string.IsNullOrWhiteSpace(choice.Label) ? choice.Id : choice.Label,
                    Description: choice.Detail));
            }

            card.Questions.Add(qState);
        }

        if (question.Fields.Count == 1)
        {
            card.QuestionPrompt = question.Fields[0].Prompt ?? string.Empty;
        }

        card.OnSubmitAnswer = (_, answer) =>
        {
            var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (question.Fields.Count > 0 && !string.IsNullOrWhiteSpace(answer))
            {
                answers[question.Fields[0].Id] = [answer];
            }

            Discard(RespondQuestionAsync(entryId, answers));
        };
        card.OnSubmitAnswers = (_, answers) =>
        {
            var converted = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (k, v) in answers)
            {
                converted[k] = [.. v];
            }

            Discard(RespondQuestionAsync(entryId, converted));
        };
        card.OnReject = _ => Discard(RespondQuestionAsync(entryId, answers: null));
        card.OnDecline = _ => Discard(RespondQuestionAsync(entryId, answers: null));
        return card;
    }

    private void ApplyQueuedPrompts(IReadOnlyList<AcpQueuedPromptMessage>? prompts)
    {
        State.QueuedPrompts.QueuedPrompts.Clear();
        if (prompts is { Count: > 0 })
        {
            foreach (var q in prompts)
            {
                var preview = q.Text ?? string.Empty;
                State.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem(
                    Id: q.Id,
                    PreviewText: preview,
                    FullTooltip: preview,
                    AttachmentCount: q.Attachments?.Count ?? 0));
            }
        }

        State.Composer.HasQueuedPrompts = State.QueuedPrompts.QueuedPrompts.Count > 0;
    }

    private void ApplyTasks(IReadOnlyList<AcpWorkflowTaskMessage>? tasks)
    {
        State.ActivityTray.WorkflowTasks.Clear();
        if (tasks is { Count: > 0 })
        {
            foreach (var task in tasks)
            {
                State.ActivityTray.WorkflowTasks.Add(new AwWorkflowTaskItem(
                    Id: task.Id,
                    DisplayId: task.Id,
                    DisplayTitle: task.Title,
                    Status: task.Status,
                    ActiveForm: task.ActiveForm,
                    Owner: task.Owner));
            }
        }

        State.ActivityTray.NotifyDerivedChanged();
    }

    private void ApplyComposer(AcpComposerMessage composer)
    {
        _syncingComposer = true;
        try
        {
            var picker = State.Composer.EnginePicker;
            if (composer.Models is { Count: > 0 })
            {
                var pinnedIds = new HashSet<string>(StringComparer.Ordinal);
                for (var i = picker.Models.Count - 1; i >= 0; i--)
                {
                    var existing = picker.Models[i];
                    if (string.Equals(existing.EngineId, State.AgentId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (existing.IsPinned)
                        {
                            pinnedIds.Add(existing.Id);
                        }

                        picker.Models.RemoveAt(i);
                    }
                }

                var selectedId = composer.Model ?? State.Composer.SelectedModelId;
                AwEngineModelItem? matched = null;
                var insertIndex = 0;
                foreach (var model in composer.Models)
                {
                    if (string.IsNullOrWhiteSpace(model.Id))
                    {
                        continue;
                    }

                    var label = string.IsNullOrWhiteSpace(model.Label) ? model.Id : model.Label;
                    var isSelected = !string.IsNullOrWhiteSpace(selectedId)
                        && string.Equals(model.Id, selectedId, StringComparison.OrdinalIgnoreCase);
                    var iconKey = Common.Icons.ModelIcons.KeyFor(model.Id) ?? Common.Icons.ModelIcons.KeyFor(label) ?? State.AgentId;
                    var item = new AwEngineModelItem(
                        Id: model.Id,
                        EngineId: State.AgentId,
                        Label: label,
                        Description: model.Detail,
                        Meta: model.Meta,
                        ModelIconKey: iconKey,
                        IsPinned: pinnedIds.Contains(model.Id),
                        IsSelected: isSelected);
                    picker.Models.Insert(insertIndex++, item);
                    if (isSelected)
                    {
                        matched = item;
                    }
                }

                if (matched is null && insertIndex > 0)
                {
                    matched = picker.Models[0];
                    picker.Models[0] = matched with { IsSelected = true };
                }

                if (matched is not null)
                {
                    State.Composer.SetSelectedModel(matched.Id, matched.Label, matched.ModelIconKey ?? State.AgentId, suppressTransportSync: true);
                    picker.SelectedEngineId = State.AgentId;
                    picker.SelectModel(matched.Id, State.AgentId);
                    picker.PreviewEffortModelLabel = matched.Label;
                    picker.PreviewEffortModelIconKey = matched.ModelIconKey ?? State.AgentId;
                    State.Composer.ShowModelSelector = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(composer.Model))
            {
                State.Composer.SetSelectedModel(composer.Model, composer.Model, State.AgentId, suppressTransportSync: true);
            }

            if (!string.IsNullOrWhiteSpace(composer.Permission))
            {
                State.Composer.SelectPermission(MapFromCorePermission(composer.Permission));
            }

            if (composer.Modes is { Count: > 1 })
            {
                State.Composer.ModeChoices.Clear();
                foreach (var m in composer.Modes)
                {
                    State.Composer.ModeChoices.Add(new AwChoiceItem(
                        Id: m.Id,
                        Label: string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label,
                        Description: m.Detail));
                }

                if (!string.IsNullOrWhiteSpace(composer.Mode))
                {
                    State.Composer.SelectedModeId = composer.Mode;
                    var modeLabel = composer.Modes.FirstOrDefault(m =>
                        string.Equals(m.Id, composer.Mode, StringComparison.OrdinalIgnoreCase))?.Label;
                    if (!string.IsNullOrWhiteSpace(modeLabel))
                    {
                        State.Composer.SelectedModeLabel = modeLabel;
                    }
                }
            }

            _effortOptionIds.Clear();
            State.Composer.EffortLabels.Clear();
            picker.EffortLabels.Clear();
            if (composer.Efforts is { Count: > 0 })
            {
                var selectedIdx = 0;
                for (var i = 0; i < composer.Efforts.Count; i++)
                {
                    var eff = composer.Efforts[i];
                    var label = string.IsNullOrWhiteSpace(eff.Label) ? eff.Id : eff.Label;
                    _effortOptionIds.Add(eff.Id);
                    State.Composer.EffortLabels.Add(label);
                    picker.EffortLabels.Add(label);
                    if (!string.IsNullOrWhiteSpace(composer.Effort)
                        && string.Equals(eff.Id, composer.Effort, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }

                State.Composer.SelectedEffortIndex = selectedIdx;
                picker.EffortIndex = selectedIdx;
                State.Composer.ShowEffortSelector = true;
            }
            else
            {
                State.Composer.ShowEffortSelector = false;
            }

            State.Composer.ShowFastToggle = composer.ShowFastToggle == true;
            picker.SupportsFastMode = composer.ShowFastToggle == true;
            State.Composer.FastMode = composer.FastMode == true;
            picker.FastMode = composer.FastMode == true;
            State.Composer.ShowThinkingToggle = composer.ShowThinkingToggle == true;
            picker.SupportsThinkingToggle = composer.ShowThinkingToggle == true;
            State.Composer.ThinkingEnabled = composer.ThinkingEnabled ?? true;
            picker.ThinkingEnabled = composer.ThinkingEnabled ?? true;
        }
        finally
        {
            _syncingComposer = false;
        }
    }

    private void ApplyTelemetry(AcpTelemetryMessage telemetry)
    {
        if (telemetry.ContextSize is > 0 && telemetry.ContextUsed is >= 0)
        {
            var percent = Math.Clamp((double)telemetry.ContextUsed.Value / telemetry.ContextSize.Value * 100.0, 0.0, 100.0);
            State.Composer.ContextUsagePercent = percent;
            State.Composer.ContextUsageText = string.Create(
                CultureInfo.InvariantCulture,
                $"{telemetry.ContextUsed.Value / 1000.0:0.#}k / {telemetry.ContextSize.Value / 1000.0:0.#}k");
        }

        if (telemetry.CurrentTps is > 0)
        {
            State.Composer.TelemetrySpeedText = string.Create(
                CultureInfo.InvariantCulture,
                $"{telemetry.CurrentTps.Value:0.#} tok/s");
        }
    }

    private void HandleComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _syncingComposer || State.Composer.IsSuppressingModelTransportSync)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AwComposerState.SelectedModelId) when !string.IsNullOrWhiteSpace(State.Composer.SelectedModelId):
                _ = SetOptionAsync(AcpOptionKinds.Model, State.Composer.SelectedModelId);
                break;

            case nameof(AwComposerState.SelectedPermissionId) when !string.IsNullOrWhiteSpace(State.Composer.SelectedPermissionId):
                _ = SetOptionAsync(AcpOptionKinds.Permission, MapToCorePermission(State.Composer.SelectedPermissionId));
                break;

            case nameof(AwComposerState.SelectedModeId) when !string.IsNullOrWhiteSpace(State.Composer.SelectedModeId):
                _ = SetOptionAsync(AcpOptionKinds.Mode, State.Composer.SelectedModeId);
                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (State.Composer.SelectedEffortIndex >= 0 && State.Composer.SelectedEffortIndex < _effortOptionIds.Count)
                {
                    _ = SetOptionAsync(AcpOptionKinds.Effort, _effortOptionIds[State.Composer.SelectedEffortIndex]);
                }

                break;

            case nameof(AwComposerState.FastMode):
                _ = SetOptionAsync(AcpOptionKinds.Fast, State.Composer.FastMode ? "true" : "false");
                break;

            case nameof(AwComposerState.ThinkingEnabled):
                _ = SetOptionAsync(AcpOptionKinds.Thinking, State.Composer.ThinkingEnabled ? "true" : "false");
                break;
        }
    }

    private async Task RespondPermissionAsync(string entryId, string? optionId)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _conversation.RespondAsync(new AcpRespondMessage
            {
                ItemId = ItemId,
                EntryId = entryId,
                OptionId = optionId,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task RespondQuestionAsync(string entryId, Dictionary<string, List<string>>? answers)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _conversation.RespondAsync(new AcpRespondMessage
            {
                ItemId = ItemId,
                EntryId = entryId,
                Answers = answers,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task SetOptionAsync(string kind, string value)
    {
        if (_disposed || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            await _conversation.SetOptionAsync(new AcpSetOptionMessage
            {
                ItemId = ItemId,
                Kind = kind,
                Value = value,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task ManageQueueAsync(string action, string? promptId)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _conversation.ManageQueueAsync(new AcpQueueActionMessage
            {
                ItemId = ItemId,
                Action = action,
                PromptId = promptId,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static void Discard(Task _)
    {
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess() || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private static string MapToolStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "completed" or "done" => "done",
            "failed" or "error" => "failed",
            _ => "running",
        };

    private static string MapFromCorePermission(string permission) =>
        string.Equals(permission, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
            ? "bypassPermissions"
            : permission;

    private static string MapToCorePermission(string permission) =>
        string.Equals(permission, "bypassPermissions", StringComparison.OrdinalIgnoreCase)
            ? PermissionModes.Full
            : permission;

    private static string BuildEntryMarkdown(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append("\n\n");
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            return entry.Text;
        }

        return entry.ErrorText ?? string.Empty;
    }

    private static string BuildEntryThinking(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return entry.Thought ?? string.Empty;
    }
}
