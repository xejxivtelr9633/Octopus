using System.ComponentModel;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// Mobile AI conversation stream, kept at its newest message while the reader is there:
/// - Attaches/detaches live ACP streams in <see cref="OnMount"/>/<see cref="OnUnmount"/>.
/// - Renders assistant turns via <see cref="AwA.Arc.Markdown"/> + <see cref="StreamMark.Mermaid.MermaidPlugin"/>.
/// - Displays collapsible tool steps, inline approval cards (#410-safe 2-column buttons), and interactive
///   <c>AskUserQuestion</c> option cards, plus a Stop/Cancel button during active turns.
/// - Composer supports <c>@</c> mention autocomplete (<c>MentionText</c>), <c>/</c> slash commands
///   (<c>SlashCommandText</c>), quoted excerpts (<c>QuoteText</c>), and async hold-to-talk voice bar.
/// </summary>
public sealed class ConversationPage : AwAUI.UI.Component
{
    /// <summary>A long conversation opens on its newest entries; the rest is laid out only when asked for.</summary>
    internal const int InitialVisibleEntries = 18;
    internal const int LoadEarlierBatchSize = 24;
    private const int MentionTargetsLifetimeMs = 20_000;
    private const int WorkspaceFilesLifetimeMs = 30_000;

    private readonly ConversationComposerState _composer = new();
    private readonly Ref<Element> _timeline = new();
    private readonly TimelineFollower _follower;
    private string? _firstVisibleId;
    private int _visibleCount = InitialVisibleEntries;
    private int _languageRevision;
    private int _invalidateQueued;
    private bool _loadingEarlier;
    private bool _loadingMentionTargets;
    private long? _mentionTargetsAt;
    private bool _loadingWorkspaceFiles;
    private long? _workspaceFilesAt;
    private bool _refreshingMentionSources;
    private bool _attaching;
    private string? _attachError;
    private CancellationTokenSource? _lifecycleCts;

    public ConversationPage()
    {
        _follower = new TimelineFollower(
            () => _timeline.Current?.Parent?.ScrollController,
            () => _composer.SetShowJumpToEnd(!_follower!.IsFollowing));
    }

    public required RemoteSession Session { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public MobileVoiceService? Voice { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string Draft
    {
        get => _composer.Draft;
        set => _composer.SetDraft(value);
    }

    public bool IsVoiceMode
    {
        get => _composer.IsVoiceMode;
        set => _composer.SetVoiceMode(value);
    }

    internal ConversationComposerState Composer => _composer;
    internal TimelineFollower Follower => _follower;

    public IReadOnlyList<string> ActiveAutocompleteSuggestions =>
        [.. _composer.ComputeSuggestions().Select(static s => s.Text)];

    protected override void OnMount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        workspace.Changed += OnChanged;
        workspace.ConversationChanged += OnConversationChanged;
        _composer.Changed += OnComposerChanged;
        Session.PropertyChanged += OnSessionPropertyChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;

        if (Root is { } root) _follower.Attach(root);
        _composer.SetDetails(workspace.GetConversationDetails(Session));
        _lifecycleCts = new CancellationTokenSource();
        _ = OpenConversationAsync(workspace, _lifecycleCts.Token);
    }

    protected override void OnUnmount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        workspace.Changed -= OnChanged;
        workspace.ConversationChanged -= OnConversationChanged;
        _composer.Changed -= OnComposerChanged;
        Session.PropertyChanged -= OnSessionPropertyChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        _follower.Detach();

        var cts = Interlocked.Exchange(ref _lifecycleCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            cts.Dispose();
        }

        _ = DetachQuietlyAsync(workspace);
    }

    private void OnChanged()
    {
        if (Interlocked.Exchange(ref _invalidateQueued, 1) != 0) return;
        MobileUiDispatcher.Post(() =>
        {
            Volatile.Write(ref _invalidateQueued, 0);
            if (!IsMounted) return;
            _composer.SetDetails((Workspace ?? MobileHost.Workspace).GetConversationDetails(Session));
            Invalidate();
        });
    }

    private void OnConversationChanged(RemoteSession session)
    {
        if (string.Equals(session.Id, Session.Id, StringComparison.Ordinal)) OnChanged();
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The header shows only these. Summary changes with every streamed word.
        if (e.PropertyName is nameof(RemoteSession.Title) or nameof(RemoteSession.Subtitle)) OnChanged();
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void OnLanguageChanged(object? sender, string language)
    {
        _languageRevision++;
        if (IsMounted) Invalidate();
    }

    private async Task OpenConversationAsync(IRemoteWorkspace workspace, CancellationToken ct)
    {
        _attaching = true;
        _attachError = null;
        if (IsMounted) Invalidate();

        try
        {
            await workspace.AttachConversationAsync(Session, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _attaching = false;
                _attachError = null;
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _attaching = false;
                _attachError = ex.Message;
                Invalidate();
            });
        }
    }

    private async Task DetachQuietlyAsync(IRemoteWorkspace workspace)
    {
        try
        {
            await workspace.DetachConversationAsync(Session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
        }
    }

    private async Task CancelTurnAsync(IRemoteWorkspace workspace)
    {
        if (_composer.IsCancelling) return;
        _composer.SetCancelling(true);

        try
        {
            await workspace.CancelConversationAsync(Session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _attachError = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
        finally
        {
            MobileUiDispatcher.Post(() => _composer.SetCancelling(false));
        }
    }

    public void StageQuote(string selection) => _composer.StageQuote(selection);

    public void ApplySuggestion(string suggestion)
    {
        if (_composer.ComputeSuggestions().FirstOrDefault(s => s.Text == suggestion) is { } match) _composer.ApplySuggestion(match);
    }

    /// <summary>Sessions, remote machines, and workspace files come and go, so refresh them when an <c>@</c> is typed.</summary>
    private void OnComposerChanged()
    {
        if (!_composer.IsMentioning || _refreshingMentionSources) return;
        _refreshingMentionSources = true;
        try
        {
            var workspace = Workspace ?? MobileHost.Workspace;
            var ct = _lifecycleCts?.Token ?? CancellationToken.None;
            var now = Environment.TickCount64;

            _composer.SetCrossHostMentionTargets(ConversationMentionService.BuildCrossHostTargets(Session, workspace.Hosts));

            if (!_loadingMentionTargets && (_mentionTargetsAt is not { } at || now - at >= MentionTargetsLifetimeMs))
            {
                _loadingMentionTargets = true;
                _ = LoadMentionTargetsAsync(workspace, ct);
            }

            if (!_loadingWorkspaceFiles && (_workspaceFilesAt is not { } filesAt || now - filesAt >= WorkspaceFilesLifetimeMs))
            {
                _loadingWorkspaceFiles = true;
                _composer.SetLoadingMentionFiles(true);
                _ = LoadWorkspaceFilesAsync(workspace, ct);
            }
        }
        finally
        {
            _refreshingMentionSources = false;
        }
    }

    private void UpdateMentionSources(Action update)
    {
        var previous = _refreshingMentionSources;
        _refreshingMentionSources = true;
        try
        {
            update();
        }
        finally
        {
            _refreshingMentionSources = previous;
        }
    }

    private async Task LoadMentionTargetsAsync(IRemoteWorkspace workspace, CancellationToken ct)
    {
        try
        {
            var targets = await workspace.ListMentionTargetsAsync(Session, ct).ConfigureAwait(false);
            MobileUiDispatcher.Post(() => UpdateMentionSources(() =>
            {
                _loadingMentionTargets = false;
                if (!IsMounted || ct.IsCancellationRequested) return;
                _mentionTargetsAt = Environment.TickCount64;
                _composer.SetMentionTargets(ConversationMentionService.EnrichHostTargets(targets, workspace.Hosts));
            }));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            // Typing @ while temporarily disconnected should not surface an error banner; leave the timestamp unset so it retries next time.
            MobileUiDispatcher.Post(() => _loadingMentionTargets = false);
        }
    }

    private async Task LoadWorkspaceFilesAsync(IRemoteWorkspace workspace, CancellationToken ct)
    {
        try
        {
            var files = await ConversationMentionService.ScanWorkspaceFilesAsync(workspace, Session.Project, ct).ConfigureAwait(false);
            MobileUiDispatcher.Post(() => UpdateMentionSources(() =>
            {
                _loadingWorkspaceFiles = false;
                if (IsMounted && !ct.IsCancellationRequested)
                {
                    _workspaceFilesAt = Environment.TickCount64;
                    _composer.SetWorkspaceFileTargets(files);
                }

                _composer.SetLoadingMentionFiles(false);
            }));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException or NotSupportedException)
        {
            MobileUiDispatcher.Post(() => UpdateMentionSources(() =>
            {
                _loadingWorkspaceFiles = false;
                _composer.SetLoadingMentionFiles(false);
            }));
        }
    }

    public void SendDraft() => SendDraft(immediate: false);

    internal void SendDraft(bool immediate)
    {
        if (_composer.TakeMessage() is not { } message) return;
        _follower.FollowNow();
        _ = SendMessageSafeAsync(Workspace ?? MobileHost.Workspace, message, immediate);
    }

    internal void LoadEarlier()
    {
        _visibleCount += LoadEarlierBatchSize;
        _firstVisibleId = null;
        _follower.StopFollowing();
        if (!IsMounted) return;

        // The button sits at the very top, where the framework does not anchor scrolling: keep the distance to the end instead.
        if (_timeline.Current?.Parent?.ScrollController is { } scroll)
        {
            var fromEnd = scroll.MaxOffset.Y - scroll.OffsetY;
            Root?.RequestAfterLayout(() => _follower.Move(() => scroll.JumpTo(scroll.OffsetX, Math.Max(0, scroll.MaxOffset.Y - fromEnd))));
        }

        Invalidate();
    }

    /// <summary>Fetches entries the phone does not have yet, then shows them like the ones it kept back.</summary>
    internal async Task LoadEarlierFromHostAsync()
    {
        if (_loadingEarlier) return;
        _loadingEarlier = true;
        _follower.StopFollowing();
        if (IsMounted) Invalidate();
        var workspace = Workspace ?? MobileHost.Workspace;
        var ct = _lifecycleCts?.Token ?? CancellationToken.None;
        var added = false;
        await RunSafeAsync(async () => added = await workspace.LoadEarlierConversationEntriesAsync(Session, ct).ConfigureAwait(false)).ConfigureAwait(false);
        MobileUiDispatcher.Post(() =>
        {
            _loadingEarlier = false;
            if (!IsMounted) return;
            if (added) LoadEarlier();
            else Invalidate();
        });
    }

    /// <summary>Runs a request to the host; a failure becomes a line above the input instead of getting lost.</summary>
    private async Task<bool> RunSafeAsync(Func<Task> call, Func<Exception, string>? describe = null)
    {
        try
        {
            await call().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_lifecycleCts is null or { IsCancellationRequested: true })
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException
            or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
        {
            MobileUiDispatcher.Post(() => _composer.SetNotice(describe?.Invoke(ex) ?? ex.Message));
        }

        return false;
    }

    internal async Task AttachAsync(bool isImage)
    {
        if (_composer.UploadText is not null) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        var ct = _lifecycleCts?.Token ?? CancellationToken.None;
        var asImage = isImage;
        await RunSafeAsync(
            async () =>
            {
                var picked = isImage
                    ? await ConversationAttachments.PickImageAsync(ct).ConfigureAwait(false)
                    : await ConversationAttachments.PickFileAsync(ct).ConfigureAwait(false);
                if (picked is null) return;

                asImage = isImage || ConversationAttachments.IsImage(picked);
                ShowUploadProgress(asImage, 0);
                var ready = await Task.Run(() => ConversationAttachments.Prepare(picked, asImage), ct).ConfigureAwait(false);
                var progress = new InlineProgress(share => ShowUploadProgress(asImage, share));
                var path = await workspace.UploadConversationAttachmentAsync(Session, ready.Name, ready.Data, progress, ct).ConfigureAwait(false);
                MobileUiDispatcher.Post(() => _composer.AddAttachment(ready.Name, path, asImage));
            },
            ex => ex switch
            {
                AttachmentTooLargeException => MobileLangResources.Format(
                    asImage ? MobileLangResourceKind.UploadTooLarge : MobileLangResourceKind.ConversationFileTooLarge,
                    RemoteMethods.UploadMaxBytes / (1024 * 1024)),
                InvalidDataException => MobileLangResources.Get(MobileLangResourceKind.UploadUnreadable),
                _ => MobileLangResources.Format(
                    asImage ? MobileLangResourceKind.UploadFailed : MobileLangResourceKind.ConversationFileFailed,
                    ex.Message),
            }).ConfigureAwait(false);
        MobileUiDispatcher.Post(() => _composer.SetUploadText(null));
    }

    private void ShowUploadProgress(bool isImage, double share)
    {
        var text = MobileLangResources.Format(
            isImage ? MobileLangResourceKind.UploadProgress : MobileLangResourceKind.ConversationFileUploading,
            (int)Math.Round(share * 100));
        MobileUiDispatcher.Post(() => _composer.SetUploadText(text));
    }

    // Progress<T> posts on its own, so a late report could bring the line back after the upload ended.
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private void SetOption(string kind, string value, string? configId)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _ = RunSafeAsync(() => workspace.SetConversationOptionAsync(Session, kind, value, configId));
    }

    internal async Task ManageQueueAsync(string action, ConversationQueuedPrompt? prompt)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        await RunSafeAsync(() => workspace.ManageConversationQueueAsync(Session, action, prompt?.Id)).ConfigureAwait(false);
    }

    /// <summary>Takes a message off the host's queue and puts it back into the composer.</summary>
    internal async Task EditQueuedAsync(ConversationQueuedPrompt prompt)
    {
        var workspace = Workspace ?? MobileHost.Workspace;

        // Only once the host let go of it; otherwise it would be sent twice.
        if (await RunSafeAsync(() => workspace.ManageConversationQueueAsync(Session, AcpQueueActions.Remove, prompt.Id)).ConfigureAwait(false))
        {
            MobileUiDispatcher.Post(() => _composer.RestoreQueued(prompt));
        }
    }

    /// <summary>
    /// The first entry stays put while new ones arrive, so nothing disappears under a reader. The window is taken from the
    /// end again only when that entry is gone or the reader asked for more.
    /// </summary>
    private int ResolveFirstVisible(IReadOnlyList<ConversationEntry> entries)
    {
        // Following a long session would otherwise lay out more and more of it. At the end nobody sees the top go.
        if (_follower.IsFollowing && _visibleCount > InitialVisibleEntries + LoadEarlierBatchSize)
        {
            _visibleCount = InitialVisibleEntries;
            _firstVisibleId = null;
        }

        if (_firstVisibleId is not null)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (!string.Equals(entries[i].Id, _firstVisibleId, StringComparison.Ordinal)) continue;
                _visibleCount = Math.Max(InitialVisibleEntries, entries.Count - i);
                return i;
            }
        }

        var first = Math.Max(0, entries.Count - _visibleCount);
        _firstVisibleId = entries.Count > 0 ? entries[first].Id : null;
        return first;
    }

    private async Task SendMessageSafeAsync(IRemoteWorkspace workspace, TakenMessage taken, bool immediate)
    {
        _composer.SetSending(true);
        var ct = _lifecycleCts?.Token ?? CancellationToken.None;
        var anyDelivered = false;
        DirectDispatchResult? dispatch = null;

        if (taken.DirectMentions.Count > 0)
        {
            dispatch = await ConversationMentionService.DispatchDirectMentionsAsync(workspace, Session, taken, ct).ConfigureAwait(false);
            anyDelivered = dispatch.Dispatched.Count > 0;
        }

        var sentToHost = true;
        if (taken.SendToCurrentHost)
        {
            var message = new ConversationMessage(taken.Text, [.. taken.Attachments.Select(static a => a.RemotePath)], immediate, taken.Mentions);
            sentToHost = await RunSafeAsync(() => workspace.SendConversationMessageAsync(Session, message, ct)).ConfigureAwait(false);
            anyDelivered |= sentToHost;
        }

        MobileUiDispatcher.Post(() =>
        {
            _composer.SetSending(false);
            if (dispatch is { Dispatched.Count: > 0 })
            {
                _composer.SetDispatchedTask(dispatch.Dispatched[^1], dispatch.Summary);
            }

            if (dispatch is { Errors.Count: > 0 })
            {
                _composer.SetNotice(string.Join("\n", dispatch.Errors));
            }

            if (!anyDelivered && (!sentToHost || dispatch is { Errors.Count: > 0 }))
            {
                _composer.Restore(taken);
            }
        });
    }

    private void OpenDispatchedSession()
    {
        if (_composer.LastDispatchedTask is not { Session: { } session }) return;
        _composer.ClearDispatchedTask();
        Navigator?.ShowConversation(session);
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var voice = Voice ?? MobileHost.Voice;
        var entries = workspace.GetConversationEntries(Session);

        var timelineNodes = new List<Node>();
        if (_attachError is not null)
        {
            timelineNodes.Add(new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(_attachError) { Class = "mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.ConversationReconnect),
                        Icon = ArcIcons.RefreshCw,
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev =>
                        {
                            var token = _lifecycleCts?.Token ?? CancellationToken.None;
                            _ = OpenConversationAsync(workspace, token);
                        },
                    },
                ],
            });
        }

        if (entries.Count == 0)
        {
            var emptyText = _attaching
                ? MobileLangResources.Get(MobileLangResourceKind.WorkspaceTaskLoading)
                : MobileLangResources.Get(MobileLangResourceKind.ConversationEmpty);
            timelineNodes.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(emptyText) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var first = ResolveFirstVisible(entries);
            if (first > 0)
            {
                var earlier = new Div
                {
                    Key = "load-earlier",
                    Children =
                    [
                        new MobileButton
                        {
                            Label = MobileLangResources.Format(MobileLangResourceKind.ConversationLoadEarlierVisible, first),
                            Variant = MobileButtonVariant.Plain,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = _ => LoadEarlier(),
                        },
                    ],
                };
                earlier.Attributes["data-testid"] = "conversation-load-earlier";
                timelineNodes.Add(earlier);
            }

            else if (_composer.Details.HasEarlier)
            {
                var older = new Div
                {
                    Key = "load-earlier",
                    Children =
                    [
                        new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.ConversationLoadEarlier),
                            Variant = MobileButtonVariant.Plain,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            IsLoading = _loadingEarlier,
                            Disabled = _loadingEarlier,
                            OnClick = ev => { _ = LoadEarlierFromHostAsync(); },
                        },
                    ],
                };
                older.Attributes["data-testid"] = "conversation-load-earlier-host";
                timelineNodes.Add(older);
            }

            for (var i = first; i < entries.Count; i++)
            {
                timelineNodes.Add(new ConversationEntryView
                {
                    Key = entries[i].Id,
                    Entry = entries[i],
                    Workspace = workspace,
                    LanguageRevision = _languageRevision,
                    OnAnswer = (entryId, answers, freeText) => _ = AnswerQuestionSafeAsync(workspace, entryId, answers, freeText),
                });
            }
        }

        var composer = new ConversationComposerView
        {
            Key = "composer",
            State = _composer,
            Session = Session,
            Voice = voice,
            LanguageRevision = _languageRevision,
            OnSend = SendDraft,
            OnJumpToEnd = _follower.FollowNow,
            OnManageQueue = (action, prompt) => _ = ManageQueueAsync(action, prompt),
            OnEditQueued = prompt => _ = EditQueuedAsync(prompt),
            OnOpenDispatched = OpenDispatchedSession,
            OnCancel = () => _ = CancelTurnAsync(workspace),
            OnToggleVoice = () => ToggleHoldToTalk(voice),
        };

        return new Page
        {
            Title = Session.Title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Session.Title,
                Subtitle = $"{Session.Project.Name} · {Session.Subtitle ?? Session.AgentId}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new Div
                {
                    Class = "mob-header-actions",
                    Children = BuildHeaderActions(),
                },
            },
            Footer = composer,
            Overlay = new ConversationSheets
            {
                Key = "sheets",
                State = _composer,
                LanguageRevision = _languageRevision,
                OnAttach = isImage => _ = AttachAsync(isImage),
                OnSetOption = SetOption,
                OnClearQueue = () => _ = ManageQueueAsync(AcpQueueActions.Clear, null),
            },
            Children = [new Div { Class = "mob-body", Ref = _timeline, Children = [.. timelineNodes] }],
        };
    }

    private NodeList BuildHeaderActions()
    {
        var actions = new NodeList();
        if (Session.Project.Host.IsCloud)
        {
            actions.Add(new IconButton
            {
                Icon = ArcIcons.Monitor,
                Variant = IconButtonVariant.Plain,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopTitle),
                OnClick = _ => Navigator?.ShowCloudDesktop(Session.Project.Host),
            });
        }

        actions.Add(new IconButton
        {
            Icon = ArcIcons.Terminal,
            Variant = IconButtonVariant.Plain,
            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Terminal),
            OnClick = _ => Navigator?.ShowTerminal(Session),
        });
        actions.Add(new IconButton
        {
            Icon = ArcIcons.Ellipsis,
            Variant = IconButtonVariant.Plain,
            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationMode),
            OnClick = _ => Navigator?.ShowSessionDetails(Session),
        });
        return actions;
    }

    private async Task AnswerQuestionSafeAsync(
        IRemoteWorkspace workspace,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText)
    {
        try
        {
            await workspace.AnswerQuestionAsync(Session, entryId, answers, freeText).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _attachError = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    private void ToggleHoldToTalk(MobileVoiceService voice)
    {
        if (voice.State == VoiceCaptureState.Listening)
        {
            _ = FinishHoldToTalkAsync(voice);
        }
        else
        {
            voice.BeginHoldToTalk();
            _composer.NotifyChanged();
        }
    }

    private async Task FinishHoldToTalkAsync(MobileVoiceService voice)
    {
        var ct = _lifecycleCts?.Token ?? CancellationToken.None;
        try
        {
            var text = await voice.FinishHoldToTalkAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _composer.SetDraft(string.IsNullOrWhiteSpace(text)
                    ? _composer.Draft
                    : string.IsNullOrEmpty(_composer.Draft) ? text : _composer.Draft + " " + text);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                _attachError = ex.Message;
                Invalidate();
            });
        }
    }
}
