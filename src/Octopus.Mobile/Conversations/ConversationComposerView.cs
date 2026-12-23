using System.ComponentModel;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Conversations;

/// <summary>The input bar. It repaints on its own, so typing never rebuilds the messages above it.</summary>
internal sealed class ConversationComposerView : AwAUI.UI.Component
{
    public required ConversationComposerState State { get; set; }
    public required RemoteSession Session { get; set; }
    public required MobileVoiceService Voice { get; set; }
    /// <summary>True interrupts the running turn instead of queueing behind it.</summary>
    public required Action<bool> OnSend { get; set; }
    public required Action OnJumpToEnd { get; set; }
    public required Action<string, ConversationQueuedPrompt> OnManageQueue { get; set; }
    public required Action<ConversationQueuedPrompt> OnEditQueued { get; set; }
    public Action? OnOpenDispatched { get; set; }
    public required Action OnCancel { get; set; }
    public required Action OnToggleVoice { get; set; }
    public int LanguageRevision { get; set; }

    // The callbacks always come from the same page instance, so a new delegate is no reason to repaint.
    protected override bool PropsEqual(AwAUI.UI.Component other) =>
        other is ConversationComposerView o
        && ReferenceEquals(o.State, State)
        && ReferenceEquals(o.Session, Session)
        && ReferenceEquals(o.Voice, Voice)
        && o.LanguageRevision == LanguageRevision;

    protected override void AdoptProps(AwAUI.UI.Component other)
    {
        var o = (ConversationComposerView)other;
        if (IsMounted) Unsubscribe();
        State = o.State;
        Session = o.Session;
        Voice = o.Voice;
        OnSend = o.OnSend;
        OnJumpToEnd = o.OnJumpToEnd;
        OnManageQueue = o.OnManageQueue;
        OnEditQueued = o.OnEditQueued;
        OnOpenDispatched = o.OnOpenDispatched;
        OnCancel = o.OnCancel;
        OnToggleVoice = o.OnToggleVoice;
        LanguageRevision = o.LanguageRevision;
        if (IsMounted) Subscribe();
    }

    protected override void OnMount() => Subscribe();

    protected override void OnUnmount() => Unsubscribe();

    private void Subscribe()
    {
        State.Changed += OnStateChanged;
        Session.PropertyChanged += OnSessionPropertyChanged;
    }

    private void Unsubscribe()
    {
        State.Changed -= OnStateChanged;
        Session.PropertyChanged -= OnSessionPropertyChanged;
    }

    private void OnStateChanged() { if (IsMounted) Invalidate(); }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RemoteSession.Activity)) return;
        MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    }

    protected override Node Build()
    {
        var footerNodes = new List<Node>();
        if (State.ShowJumpToEnd) footerNodes.Add(BuildJumpToEnd());
        AddTrays(footerNodes);

        if (State.Notice is { } notice)
        {
            footerNodes.Add(BuildClosableRow("conversation-notice", "mob-step-row mob-step-failed", notice, () => State.SetNotice(null)));
        }

        if (State.LastDispatchedTask is not null && !string.IsNullOrEmpty(State.LastDispatchedSummary))
        {
            footerNodes.Add(BuildDispatchedBanner(State.LastDispatchedSummary));
        }

        if (State.DirectDispatchBanner is { } dispatchBanner)
        {
            var banner = new Div
            {
                Class = "mob-step-row mob-dispatch-banner",
                Children =
                [
                    new Svg(ArcIcons.Send) { Class = "mob-inline-icon" },
                    new Text(dispatchBanner) { Class = "mob-col mob-one-line" },
                ],
            };
            banner.Attributes["data-testid"] = "conversation-direct-dispatch";
            footerNodes.Add(banner);
        }

        if (!string.IsNullOrEmpty(State.StagedQuote))
        {
            footerNodes.Add(BuildClosableRow("conversation-quote", "mob-step-row", $"> {State.StagedQuote}", () => State.StageQuote(null)));
        }

        AddAttachments(footerNodes);
        AddAutocomplete(footerNodes);

        // A turn that waits for an answer can be stopped too, and still holds back the queue.
        var isWorking = Session.Activity is SessionActivity.Working or SessionActivity.Waiting;
        AddActionChips(footerNodes, isWorking);
        if (State.IsVoiceMode)
        {
            var listening = Voice.State == VoiceCaptureState.Listening;
            var voiceLabel = listening
                ? (string.IsNullOrWhiteSpace(Voice.PartialTranscript)
                    ? MobileLangResources.Get(MobileLangResourceKind.VoiceListening)
                    : Voice.PartialTranscript)
                : MobileLangResources.Get(MobileLangResourceKind.VoiceHoldToTalk);

            var voiceRow = new List<Node>
            {
                new IconButton
                {
                    Icon = ArcIcons.Keyboard,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToKeyboard),
                    OnClick = _ => State.SetVoiceMode(false),
                },
                new Div
                {
                    Class = "mob-col",
                    Children =
                    [
                        new MobileButton
                        {
                            Label = voiceLabel,
                            Icon = ArcIcons.Mic,
                            Variant = listening ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = _ => OnToggleVoice(),
                        },
                    ],
                },
            };

            if (isWorking)
            {
                voiceRow.Add(BuildStopButton());
            }

            footerNodes.Add(new Div { Class = "mob-composer-row", Children = [.. voiceRow] });
        }
        else
        {
            // The input has a line of its own: beside the buttons it would be a few characters wide while a turn runs.
            footerNodes.Add(new MobileScrollableTextArea
            {
                Key = "input",
                Class = "mob-composer-input",
                TestId = "conversation-input",
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder),
                Value = State.Draft,
                ValueChanged = State.SetDraft,
                Rows = State.IsExpanded ? ExpandedRows : 1,
                MaxRows = State.IsExpanded ? ExpandedRows : CollapsedMaxRows,
            });

            var mentionBtn = new Div
            {
                Children =
                [
                    new IconButton
                    {
                        Icon = ArcIcons.AtSign,
                        Variant = IconButtonVariant.Plain,
                        AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationMention),
                        OnClick = _ => State.StartMention(),
                    },
                ],
            };
            mentionBtn.Attributes["data-testid"] = "conversation-mention-btn";

            var composerRow = new List<Node>
            {
                new IconButton
                {
                    Icon = ArcIcons.Plus,
                    Variant = IconButtonVariant.Plain,
                    Disabled = !State.Details.CanAttach || State.UploadText is not null,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationAttach),
                    OnClick = _ => State.SetSheet(ComposerSheet.Attach),
                },
                mentionBtn,
                new IconButton
                {
                    Icon = ArcIcons.Mic,
                    Variant = IconButtonVariant.Plain,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToVoice),
                    OnClick = _ => State.SetVoiceMode(true),
                },
                BuildChoiceChips(),
            };

            if (isWorking)
            {
                composerRow.Add(BuildStopButton());
            }

            composerRow.Add(new IconButton
            {
                Icon = ArcIcons.ArrowUp,
                Variant = IconButtonVariant.Filled,
                Disabled = !State.CanSend,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Send),
                OnClick = _ => OnSend(false),
            });

            footerNodes.Add(new Div { Class = "mob-composer-row", Children = [.. composerRow] });
        }

        var composer = new Div { Class = "mob-composer", Children = [.. footerNodes] };
        composer.Attributes["data-testid"] = "conversation-composer";
        return composer;
    }

    private const int CollapsedMaxRows = 5;
    private const int ExpandedRows = 14;

    /// <summary>About two lines on a narrow phone, from where a larger editor helps.</summary>
    private const int ExpandFromLength = 40;

    private Div BuildDispatchedBanner(string summary)
    {
        var openWrap = new Div
        {
            Children =
            [
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.MentionDispatchedOpen),
                    Icon = ArcIcons.ArrowUpRight,
                    Variant = MobileButtonVariant.Tinted,
                    OnClick = _ => OnOpenDispatched?.Invoke(),
                },
            ],
        };
        openWrap.Attributes["data-testid"] = "conversation-dispatched-open";

        var row = new Div
        {
            Class = "mob-step-row mob-dispatch-banner",
            Children =
            [
                new Svg(ArcIcons.CircleCheck) { Class = "mob-inline-icon" },
                new Text(summary) { Class = "mob-col mob-one-line" },
                openWrap,
                BuildSmallButton(ArcIcons.X, MobileLangResourceKind.Cancel, State.ClearDispatchedTask),
            ],
        };
        row.Attributes["data-testid"] = "conversation-dispatched";
        return row;
    }

    private void AddAutocomplete(List<Node> target)
    {
        var slashSuggestions = State.ComputeSlashSuggestions();
        if (slashSuggestions.Count > 0)
        {
            var items = new List<Node>(slashSuggestions.Count);
            foreach (var suggestion in slashSuggestions)
            {
                var captured = suggestion;
                var detail = captured.Command?.Description is { Length: > 0 } desc ? $" · {desc}" : string.Empty;
                var badge = captured.Command?.IsSkill == true ? $" [{MobileLangResources.Get(MobileLangResourceKind.MentionBadgeSkill)}]" : string.Empty;
                items.Add(new MobileButton
                {
                    Label = $"{captured.Text}{detail}{badge}",
                    Icon = captured.Command?.IsSkill == true ? ArcIcons.Sparkles : ArcIcons.Command,
                    Variant = MobileButtonVariant.Plain,
                    FullWidth = true,
                    Class = "mob-mention-row",
                    OnClick = _ => State.ApplySuggestion(captured),
                });
            }

            var list = new Div { Class = "mob-autocomplete-list", Children = [.. items] };
            var ac = new Div { Class = "mob-autocomplete", Children = [list] };
            ac.Attributes["data-testid"] = "conversation-autocomplete";
            target.Add(ac);
            return;
        }

        if (State.ComputeMentionPicker() is not { } picker) return;

        var tabNodes = new NodeList();
        foreach (var cat in picker.Categories)
        {
            var capturedCategory = cat.Category;
            var isSelected = capturedCategory == picker.SelectedCategory;
            var label = CategoryLabel(capturedCategory);
            var chipText = cat.Count > 0 ? $"{label} {cat.Count}" : label;
            var chip = new Div
            {
                Key = capturedCategory.ToString(),
                Class = isSelected ? "mob-mention-tab mob-mention-tab-active" : "mob-mention-tab",
                Children = [new Text(chipText) { Class = "mob-one-line" }],
                OnClick = _ => State.SelectMentionCategory(capturedCategory),
            };
            chip.Attributes["role"] = "button";
            chip.Attributes["aria-selected"] = isSelected ? "true" : "false";
            chip.Attributes["data-testid"] = $"mention-cat-{capturedCategory.ToString().ToLowerInvariant()}";
            tabNodes.Add(chip);
        }

        var children = new List<Node>
        {
            new Div { Class = "mob-mention-tabs", Children = tabNodes },
        };

        if (picker.Items.Count > 0)
        {
            var rows = new List<Node>(picker.Items.Count);
            for (var i = 0; i < picker.Items.Count; i++)
            {
                var captured = picker.Items[i];
                var rowWrap = new Div
                {
                    Key = $"{captured.Target?.Kind}:{captured.Target?.TargetId}:{i}",
                    Children =
                    [
                        new MobileButton
                        {
                            Label = FormatMentionRowLabel(captured),
                            Icon = IconForTarget(captured.Target),
                            Variant = MobileButtonVariant.Plain,
                            FullWidth = true,
                            Class = "mob-mention-row",
                            OnClick = _ => State.ApplySuggestion(captured),
                        },
                    ],
                };
                rowWrap.Attributes["data-testid"] = $"mention-item-{i}";
                rows.Add(rowWrap);
            }

            children.Add(new Div { Class = "mob-autocomplete-list", Children = [.. rows] });
        }
        else if (picker.SelectedCategory == MentionCategory.Files && picker.IsLoadingFiles)
        {
            children.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.WorkspaceTaskLoading)) { Class = "mob-card-muted mob-mention-empty" });
        }
        else if (picker.IsEmptyCategory)
        {
            children.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.MentionEmptyCategory)) { Class = "mob-card-muted mob-mention-empty" });
        }

        var panel = new Div { Class = "mob-autocomplete", Children = [.. children] };
        panel.Attributes["data-testid"] = "conversation-autocomplete";
        target.Add(panel);
    }

    private static string FormatMentionRowLabel(ComposerSuggestion suggestion)
    {
        if (suggestion.Target is not { } target) return suggestion.Text;
        var primary = target.IsFile || target.IsSkill ? target.Name : suggestion.Text;
        var badge = BadgeForTarget(target);
        var subtitle = target.Subtitle is { Length: > 0 } sub ? $" · {sub}" : string.Empty;
        return badge.Length > 0 ? $"{primary}{subtitle} · {badge}" : $"{primary}{subtitle}";
    }

    private static string CategoryLabel(MentionCategory category) => MobileLangResources.Get(category switch
    {
        MentionCategory.Devices => MobileLangResourceKind.MentionCategoryDevices,
        MentionCategory.Agents => MobileLangResourceKind.MentionCategoryAgents,
        MentionCategory.Sessions => MobileLangResourceKind.MentionCategorySessions,
        MentionCategory.Files => MobileLangResourceKind.MentionCategoryFiles,
        MentionCategory.Skills => MobileLangResourceKind.MentionCategorySkills,
        _ => MobileLangResourceKind.MentionCategoryAll,
    });

    private static string BadgeForTarget(ConversationMentionTarget target) => target.Kind switch
    {
        CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeDevice),
        CollabMentionKinds.Agent => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeAgent),
        CollabMentionKinds.Session => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeSession),
        MobileMentionKinds.RemoteSession => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeRootSession),
        MobileMentionKinds.File => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeFile),
        MentionText.SkillKind => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeSkill),
        _ => string.Empty,
    };

    private static AwAUI.Svg.SvgDocument IconForTarget(ConversationMentionTarget? target) => target?.Kind switch
    {
        CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent => target.HostIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor,
        CollabMentionKinds.Agent => ArcIcons.Cpu,
        CollabMentionKinds.Session or MobileMentionKinds.RemoteSession => ArcIcons.MessageSquare,
        MobileMentionKinds.File => ArcIcons.FileText,
        Octopus.App.Common.Mentions.MentionText.SkillKind => ArcIcons.Sparkles,
        _ => ArcIcons.AtSign,
    };

    private Div BuildJumpToEnd()
    {
        var jump = new Div
        {
            Class = "mob-jump-to-end",
            Children =
            [
                new IconButton
                {
                    Icon = ArcIcons.ArrowDown,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationScrollToBottom),
                    OnClick = _ => OnJumpToEnd(),
                },
            ],
        };
        jump.Attributes["data-testid"] = "conversation-jump-to-end";
        return jump;
    }

    private static Div BuildClosableRow(string testId, string rowClass, string text, Action close)
    {
        var row = new Div
        {
            Class = rowClass,
            Children =
            [
                new Text(text) { Class = "mob-col mob-three-lines" },
                BuildSmallButton(ArcIcons.X, MobileLangResourceKind.Cancel, close),
            ],
        };
        row.Attributes["data-testid"] = testId;
        return row;
    }

    private static IconButton BuildSmallButton(AwAUI.Svg.SvgDocument icon, MobileLangResourceKind label, Action click, bool disabled = false) => new()
    {
        Icon = icon,
        Variant = IconButtonVariant.Plain,
        Disabled = disabled,
        AriaLabel = MobileLangResources.Get(label),
        OnClick = _ => click(),
    };

    private void AddAttachments(List<Node> target)
    {
        if (State.Attachments.Count > 0)
        {
            var chips = new NodeList();
            foreach (var attachment in State.Attachments)
            {
                chips.Add(new Div
                {
                    Key = attachment.RemotePath,
                    Class = "mob-attachment-chip",
                    Children =
                    [
                        new Svg(attachment.IsImage ? ArcIcons.Image : ArcIcons.Paperclip) { Class = "mob-inline-icon" },
                        new Text(attachment.Name) { Class = "mob-one-line" },
                        BuildSmallButton(ArcIcons.X, MobileLangResourceKind.ConversationRemoveAttachment, () => State.RemoveAttachment(attachment)),
                    ],
                });
            }

            var row = new Div { Class = "mob-chip-row", Children = chips };
            row.Attributes["data-testid"] = "conversation-attachments";
            target.Add(row);
        }

        if (State.UploadText is { } upload) target.Add(new Text(upload) { Class = "mob-card-muted" });
    }

    private void AddActionChips(List<Node> target, bool isWorking)
    {
        var choices = State.Details.Choices;
        var chips = new NodeList();

        if (!isWorking && State.Draft.Length == 0 && State.Details.QueuedCount == 0 && choices.PromptSuggestion is { } suggestion)
        {
            chips.Add(BuildChip("conversation-suggestion", ArcIcons.Sparkles, suggestion, () => State.SetDraft(suggestion)));
        }

        // Send already queues behind a running turn; this is the way past the queue.
        if (isWorking && State.CanSend && !State.IsVoiceMode)
        {
            chips.Add(BuildChip(
                "conversation-send-now",
                ArcIcons.Zap,
                MobileLangResources.Get(MobileLangResourceKind.ConversationSendNow),
                () => OnSend(true)));
        }

        if (!State.IsVoiceMode && (State.IsExpanded || State.Draft.Contains('\n') || State.Draft.Length > ExpandFromLength))
        {
            chips.Add(BuildChip(
                "conversation-expand",
                State.IsExpanded ? ArcIcons.Minimize2 : ArcIcons.Maximize2,
                MobileLangResources.Get(State.IsExpanded
                    ? MobileLangResourceKind.ConversationCollapseComposer
                    : MobileLangResourceKind.ConversationExpandComposer),
                () => State.SetExpanded(!State.IsExpanded)));
        }

        if (chips.Count > 0) target.Add(new Div { Class = "mob-chip-row", Children = chips });
    }

    private Div BuildChoiceChips()
    {
        var choices = State.Details.Choices;
        var chips = new NodeList();
        var model = LabelOf(choices.Models, choices.Model);
        var effort = LabelOf(choices.Efforts, choices.Effort);
        var modelText = string.Join(" · ", new[] { model, effort }.Where(static t => !string.IsNullOrEmpty(t)));
        if (modelText.Length > 0 || choices.CustomOptions.Count > 0 || choices.FastMode is not null || choices.ThinkingEnabled is not null)
        {
            chips.Add(BuildChip(
                "conversation-model",
                ArcIcons.Sparkles,
                modelText.Length > 0 ? modelText : MobileLangResources.Get(MobileLangResourceKind.ConversationModel),
                () => State.SetSheet(ComposerSheet.Model)));
        }

        var mode = LabelOf(choices.Permissions, choices.Permission) ?? LabelOf(choices.Modes, choices.Mode);
        if (choices.Modes.Count > 0 || choices.Permissions.Count > 0)
        {
            chips.Add(BuildChip(
                "conversation-mode",
                ArcIcons.Shield,
                mode ?? MobileLangResources.Get(MobileLangResourceKind.ConversationMode),
                () => State.SetSheet(ComposerSheet.Mode)));
        }

        return new Div { Class = "mob-choice-chips", Children = chips };
    }

    private static string? LabelOf(IReadOnlyList<ConversationOption> options, string? id) =>
        options.Count == 0 || string.IsNullOrEmpty(id) ? null : options.FirstOrDefault(o => o.Id == id)?.Label ?? id;

    private static Div BuildChip(string testId, AwAUI.Svg.SvgDocument icon, string text, Action click)
    {
        var chip = new Div
        {
            Key = testId,
            Class = "mob-option-chip",
            Children = [new Svg(icon) { Class = "mob-inline-icon" }, new Text(text) { Class = "mob-one-line" }],
            OnClick = _ => click(),
        };
        chip.Attributes["role"] = "button";
        chip.Attributes["data-testid"] = testId;
        return chip;
    }

    /// <summary>The queue and the task list: a line each, of which one at a time is open.</summary>
    private void AddTrays(List<Node> target)
    {
        var details = State.Details;
        if (details.Tasks.Count > 0)
        {
            var done = details.Tasks.Count(static t => t.IsCompleted);
            var current = details.Tasks.FirstOrDefault(static t => t.IsInProgress) ?? details.Tasks.FirstOrDefault(static t => !t.IsCompleted);
            var headline = current is null
                ? MobileLangResources.Get(MobileLangResourceKind.ConversationTaskCompletedAll)
                : current.IsInProgress && !string.IsNullOrWhiteSpace(current.ActiveForm) ? current.ActiveForm : current.Title;
            target.Add(BuildTrayHeader(ComposerTray.Tasks, "conversation-tasks", ArcIcons.ListTodo, $"{done}/{details.Tasks.Count} · {headline}"));
            if (State.Tray == ComposerTray.Tasks)
            {
                target.Add(new Div
                {
                    Class = "mob-tray-body",
                    Children =
                    [
                        .. details.Tasks.Select(static t => ConversationTaskRow.Build(
                            t.Title,
                            t.Status,
                            t.BlockedBy is { Count: > 0 } blockers && !t.IsCompleted
                                ? MobileLangResources.Format(MobileLangResourceKind.ConversationTaskBlockedBy, string.Join(", ", blockers))
                                : null)),
                    ],
                });
            }
        }

        if (details.QueuedCount == 0) return;
        target.Add(BuildTrayHeader(
            ComposerTray.Queue,
            "conversation-queue",
            ArcIcons.Clock,
            MobileLangResources.Format(MobileLangResourceKind.ConversationQueued, details.QueuedCount)));
        if (State.Tray != ComposerTray.Queue) return;

        var rows = new NodeList();
        for (var i = 0; i < details.Queue.Count; i++) rows.Add(BuildQueued(details.Queue, i));
        rows.Add(details.Queue.Count == 0
            ? new Text(MobileLangResources.Get(MobileLangResourceKind.ConversationQueueLegacyHint)) { Class = "mob-card-muted" }
            : new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.ConversationQueueClear),
                Variant = MobileButtonVariant.Plain,
                Destructive = true,
                OnClick = _ => State.SetSheet(ComposerSheet.ClearQueue),
            });
        target.Add(new Div { Class = "mob-tray-body", Children = rows });
    }

    private Div BuildTrayHeader(ComposerTray tray, string testId, AwAUI.Svg.SvgDocument icon, string text)
    {
        var isOpen = State.Tray == tray;
        var header = new Div
        {
            Class = "mob-step-row",
            Children =
            [
                new Svg(icon) { Class = "mob-inline-icon" },
                new Text(text) { Class = "mob-col mob-one-line" },
                new Svg(isOpen ? ArcIcons.ChevronDown : ArcIcons.ChevronUp) { Class = "mob-inline-icon" },
            ],
            OnClick = _ => State.ToggleTray(tray),
        };
        header.Attributes["role"] = "button";
        header.Attributes["aria-expanded"] = isOpen ? "true" : "false";
        header.Attributes["data-testid"] = testId;
        return header;
    }

    private Div BuildQueued(IReadOnlyList<ConversationQueuedPrompt> queue, int index)
    {
        var prompt = queue[index];
        var text = string.IsNullOrWhiteSpace(prompt.Text) ? string.Join(", ", prompt.Attachments.Select(Path.GetFileName)) : prompt.Text;
        var row = new Div
        {
            Key = prompt.Id,
            Class = "mob-queued",
            Children =
            [
                new Text(text) { Class = "mob-three-lines" },
                new Div
                {
                    Class = "mob-queued-actions",
                    Children =
                    [
                        BuildSmallButton(ArcIcons.Zap, MobileLangResourceKind.ConversationSendNow, () => OnManageQueue(AcpQueueActions.SendNow, prompt)),
                        BuildSmallButton(ArcIcons.ChevronUp, MobileLangResourceKind.ConversationQueueMoveUp, () => OnManageQueue(AcpQueueActions.MoveUp, prompt), index == 0),
                        BuildSmallButton(ArcIcons.ChevronDown, MobileLangResourceKind.ConversationQueueMoveDown, () => OnManageQueue(AcpQueueActions.MoveDown, prompt), index == queue.Count - 1),
                        BuildSmallButton(ArcIcons.Pencil, MobileLangResourceKind.ConversationQueueEdit, () => OnEditQueued(prompt)),
                        BuildSmallButton(ArcIcons.Trash2, MobileLangResourceKind.ConversationQueueRemove, () => OnManageQueue(AcpQueueActions.Remove, prompt)),
                    ],
                },
            ],
        };
        row.Attributes["data-testid"] = $"queued-{prompt.Id}";
        return row;
    }

    private Node BuildStopButton()
    {
        var btn = new IconButton
        {
            Icon = ArcIcons.Square,
            Variant = IconButtonVariant.Tinted,
            Disabled = State.IsCancelling,
            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationStop),
            Class = "mob-stop-btn",
            OnClick = _ => OnCancel(),
        };
        var wrap = new Div { Children = [btn] };
        wrap.Attributes["data-testid"] = "conversation-cancel-btn";
        return wrap;
    }
}
