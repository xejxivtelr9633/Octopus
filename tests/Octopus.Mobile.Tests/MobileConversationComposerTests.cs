using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>What the conversation page does besides showing text: follow the end, attach, choose, queue and fold.</summary>
public sealed class MobileConversationComposerTests
{
    // The smallest PNG: enough for the format check, and it needs no shrinking.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [Fact]
    public void Timeline_OpensAtTheEnd_AndStaysThereWhileContentGrows()
    {
        using var test = new OpenConversation(Messages(40));
        Assert.Equal(0, test.FromEnd, 1.0);
        Assert.True(test.Scroll.MaxOffset.Y > 200);

        test.Entries.Add(Message(40, lines: 12));
        test.Changed();
        Assert.Equal(0, test.FromEnd, 1.0);

        // Growing inside the last entry, as a streamed reply does.
        test.Entries[^1] = test.Entries[^1] with { Markdown = test.Entries[^1].Markdown + string.Concat(Enumerable.Repeat("\nmore", 20)) };
        test.Changed();
        Assert.Equal(0, test.FromEnd, 1.0);
        Assert.Null(test.Find("conversation-jump-to-end"));
    }

    [Fact]
    public void ScrollingUp_StopsFollowing_UntilTheReaderComesBack()
    {
        using var test = new OpenConversation(Messages(40));
        test.Wheel(up: true);
        var reading = test.Scroll.OffsetY;
        Assert.True(test.FromEnd > TimelineFollower.ResumeDistance);
        Assert.NotNull(test.Find("conversation-jump-to-end"));

        test.Entries.Add(Message(40, lines: 8));
        test.Changed();
        Assert.Equal(reading, test.Scroll.OffsetY, 1.0);

        test.Tap("conversation-jump-to-end");
        Assert.Equal(0, test.FromEnd, 1.0);
        Assert.Null(test.Find("conversation-jump-to-end"));

        test.Entries.Add(Message(41));
        test.Changed();
        Assert.Equal(0, test.FromEnd, 1.0);
    }

    [Fact]
    public void ScrollingBackToTheEnd_ResumesFollowing()
    {
        using var test = new OpenConversation(Messages(40));
        test.Wheel(up: true);
        Assert.False(test.Page.Follower.IsFollowing);

        for (var i = 0; i < 6; i++) test.Wheel(up: false);

        Assert.True(test.Page.Follower.IsFollowing);
        test.Entries.Add(Message(40, lines: 8));
        test.Changed();
        Assert.Equal(0, test.FromEnd, 1.0);
    }

    [Fact]
    public void Sending_ReturnsToTheEnd()
    {
        using var test = new OpenConversation(Messages(40));
        test.Wheel(up: true);
        test.Page.Draft = "go on";
        test.Page.SendDraft();
        test.Pump();
        Assert.Equal(0, test.FromEnd, 1.0);
    }

    [Fact]
    public void FollowingALongSession_DoesNotLayOutMoreAndMore()
    {
        using var test = new OpenConversation(Messages(20));
        for (var i = 20; i < 120; i++)
        {
            test.Entries.Add(Message(i));
            if (i % 10 == 9) test.Changed();
        }

        Assert.InRange(test.Bubbles, 1, ConversationPage.InitialVisibleEntries + ConversationPage.LoadEarlierBatchSize);
        Assert.Equal(0, test.FromEnd, 1.0);
    }

    [Fact]
    public void EarlierEntriesFromTheHost_AppearAbove_WithoutMovingTheReader()
    {
        using var test = new OpenConversation(Messages(12));
        test.Session.Workspace.EarlierEntries[test.Gui.Id] = [.. Enumerable.Range(100, 10).Select(static i => Message(i))];
        test.Session.Workspace.SetConversationDetails(test.Gui, new ConversationDetails { HasEarlier = true });
        test.Pump();
        Assert.NotNull(test.Find("conversation-load-earlier-host"));
        test.Scroll.JumpTo(0, 0);
        test.Pump();
        var before = test.TopOf("message 3.");

        test.Run(test.Page.LoadEarlierFromHostAsync());
        test.Pump();

        Assert.Contains("message 100.", test.Text, StringComparison.Ordinal);
        Assert.Null(test.Find("conversation-load-earlier-host"));
        Assert.InRange(test.TopOf("message 3."), before - 60, before + 60);
    }

    [Fact]
    public void PickedPicture_IsUploaded_NamedInTheText_AndSent()
    {
        using var test = new OpenConversation(Messages(1));
        test.Pick("shot.png", Png);
        test.Run(test.Page.AttachAsync(isImage: true));
        test.Pump();

        var attachment = Assert.Single(test.Page.Composer.Attachments);
        Assert.Contains("#" + attachment.Name, test.Page.Draft, StringComparison.Ordinal);
        Assert.NotNull(test.Find("conversation-attachments"));
        Assert.Null(test.Page.Composer.UploadText);
        Assert.Equal(Png, Assert.Single(test.Session.Workspace.Uploads).Data);

        test.Page.SendDraft();
        test.Pump();
        Assert.Equal(["/tmp/octopus/shot.png"], Assert.Single(test.Session.Workspace.SentMessages).Attachments);
        Assert.Empty(test.Page.Composer.Attachments);
        Assert.Contains("shot.png", test.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovingAPicture_TakesItsNameOutOfTheText()
    {
        using var test = new OpenConversation(Messages(1));
        test.Page.Draft = "compare";
        test.Pick("a.png", Png);
        test.Run(test.Page.AttachAsync(isImage: true));
        test.Pick("b.png", Png);
        test.Run(test.Page.AttachAsync(isImage: true));
        var names = test.Page.Composer.Attachments.Select(static a => a.Name).ToList();
        Assert.Equal(2, names.Distinct().Count());

        test.Page.Composer.RemoveAttachment(test.Page.Composer.Attachments[0]);

        Assert.Equal($"compare #{names[1]} ", test.Page.Draft);
    }

    [Fact]
    public void FailedSend_GivesTheMessageBack_WithItsAttachments()
    {
        using var test = new OpenConversation(Messages(1));
        test.Pick("notes.txt", "hello"u8.ToArray());
        test.Run(test.Page.AttachAsync(isImage: false));
        test.Page.Draft = "read this @Cla";
        test.Pump();
        test.Page.ApplySuggestion("@Claude");
        test.Page.StageQuote("a quote");
        test.Session.Workspace.NextConversationError = new IOException("connection lost");

        test.Page.SendDraft();
        test.Pump();

        Assert.Equal("read this @Claude ", test.Page.Draft);
        Assert.Equal("a quote", test.Page.Composer.StagedQuote);
        Assert.Equal("notes.txt", Assert.Single(test.Page.Composer.Attachments).Name);
        Assert.Contains("connection lost", test.Find("conversation-notice")!.TextContent, StringComparison.Ordinal);
        Assert.True(test.Page.Composer.CanSend);

        // Retrying after recovery still sends the restored mention.
        test.Page.SendDraft();
        test.Pump();
        Assert.Equal("@Claude", Assert.Single(Assert.Single(test.Session.Workspace.SentMessages).Mentions!).Text);
    }

    [Fact]
    public void UnusableFiles_AreRefusedWithAReason()
    {
        using var test = new OpenConversation(Messages(1));
        test.Pick("photo.heic", new byte[64]);
        test.Run(test.Page.AttachAsync(isImage: true));
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.UploadUnreadable), test.Page.Composer.Notice);

        test.Pick("big.bin", new byte[RemoteMethods.UploadMaxBytes + 1]);
        test.Run(test.Page.AttachAsync(isImage: false));
        Assert.Equal(MobileLangResources.Format(MobileLangResourceKind.ConversationFileTooLarge, 20), test.Page.Composer.Notice);

        Assert.Empty(test.Session.Workspace.Uploads);
        Assert.Null(test.Page.Composer.UploadText);
    }

    [Fact]
    public void FailedUpload_SaysWhy_AndLeavesTheComposerUsable()
    {
        using var test = new OpenConversation(Messages(1));
        test.Pick("a.png", Png);
        test.Session.Workspace.NextConversationError = new IOException("connection lost");

        test.Run(test.Page.AttachAsync(isImage: true));

        Assert.Contains("connection lost", test.Page.Composer.Notice, StringComparison.Ordinal);
        Assert.Null(test.Page.Composer.UploadText);
        Assert.Empty(test.Page.Composer.Attachments);
        Assert.Empty(test.Page.Draft);
    }

    [Fact]
    public void Tasks_ShowTheCurrentOne_AndOpenOneTrayAtATime()
    {
        using var test = new OpenConversation(Messages(1));
        test.Session.Workspace.SetConversationDetails(test.Gui, new ConversationDetails
        {
            QueuedCount = 2,
            Tasks = [new("1", "Read", "completed"), new("2", "Fix", "in_progress", "Fixing"), new("3", "Test", "pending", BlockedBy: ["2"])],
        });
        test.Pump();
        Assert.Contains("1/3 · Fixing", test.Find("conversation-tasks")!.TextContent, StringComparison.Ordinal);

        test.Tap("conversation-tasks");
        var composer = test.Find("conversation-composer")!;
        Assert.Contains(MobileLangResources.Format(MobileLangResourceKind.ConversationTaskBlockedBy, "2"), composer.TextContent, StringComparison.Ordinal);

        // An older host sends only the number, so there is nothing to manage.
        test.Tap("conversation-queue");
        Assert.DoesNotContain("Test", composer.TextContent, StringComparison.Ordinal);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.ConversationQueueLegacyHint), composer.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void PictureTheHostCannotRead_GoesThroughThePlatformCodec()
    {
        using var test = new OpenConversation(Messages(1));
        MobileHost.ShrinkImage = static (_, edge) => edge == ConversationAttachments.MaxEdge ? [1, 2, 3] : null;
        test.Pick("photo.heic", new byte[64]);

        test.Run(test.Page.AttachAsync(isImage: true));

        var (name, data) = Assert.Single(test.Session.Workspace.Uploads);
        Assert.Equal("photo.jpg", name);
        Assert.Equal([1, 2, 3], data);
    }

    [Fact]
    public void ModelAndMode_AreChosenFromASheet()
    {
        using var test = new OpenConversation(Messages(1));
        test.Tap("conversation-model");
        test.Tap("option-model-sonnet");
        Assert.Equal("sonnet", test.Details.Choices.Model);
        Assert.Contains("Sonnet", test.Find("conversation-model")!.TextContent, StringComparison.Ordinal);
        Assert.Null(test.Find("conversation-options"));

        test.Tap("conversation-model");
        test.Tap("option-effort-high");
        Assert.Equal("high", test.Details.Choices.Effort);

        test.Tap("conversation-mode");
        Assert.Null(test.Find("option-model-opus"));
        test.Tap("option-mode-plan");
        Assert.Equal("plan", test.Details.Choices.Mode);
    }

    [Fact]
    public void AHugeModelList_IsNotLaidOutWhole()
    {
        using var test = new OpenConversation(Messages(1));
        test.Session.Workspace.SetConversationDetails(test.Gui, new ConversationDetails
        {
            Choices = new ConversationChoices
            {
                Models = [.. Enumerable.Range(0, 400).Select(static i => new ConversationOption($"m{i}", $"Model {i}"))],
                Model = "m399",
            },
        });
        test.Pump();

        test.Tap("conversation-model");

        Assert.NotNull(test.Find("option-model-m399"));
        Assert.Null(test.Find($"option-model-m{ConversationSheets.MaxListedModels}"));
    }

    [Fact]
    public void Queue_CanBeReordered_Edited_AndCleared()
    {
        using var test = new OpenConversation(Messages(1));
        test.Session.Workspace.SetConversationDetails(test.Gui, new ConversationDetails
        {
            QueuedCount = 3,
            Queue = [new("a", "first", []), new("b", "second", ["/tmp/x/notes.txt"]), new("c", "third", [])],
        });
        test.Pump();
        Assert.Null(test.Find("queued-a"));
        test.Tap("conversation-queue");
        Assert.NotNull(test.Find("queued-a"));

        test.Run(test.Page.ManageQueueAsync(AcpQueueActions.MoveUp, test.Details.Queue[1]));
        Assert.Equal(["b", "a", "c"], test.Details.Queue.Select(static q => q.Id));

        test.Page.Draft = "already typing";
        test.Run(test.Page.EditQueuedAsync(test.Details.Queue[0]));
        Assert.Equal("already typing\nsecond", test.Page.Draft);
        Assert.Equal("/tmp/x/notes.txt", Assert.Single(test.Page.Composer.Attachments).RemotePath);
        Assert.Equal(["a", "c"], test.Details.Queue.Select(static q => q.Id));

        test.Run(test.Page.ManageQueueAsync(AcpQueueActions.Clear, null));
        test.Pump();
        Assert.Null(test.Find("conversation-queue"));
    }

    [Fact]
    public void WhileATurnRuns_TheMessageCanSkipTheQueue()
    {
        using var test = new OpenConversation(Messages(1));
        test.Gui.Activity = SessionActivity.Working;
        test.Pump();
        Assert.Null(test.Find("conversation-send-now"));

        test.Page.Draft = "stop, do this";
        test.Pump();
        test.Tap("conversation-send-now");

        Assert.True(Assert.Single(test.Session.Workspace.SentMessages).Immediate);
    }

    [Fact]
    public void PickedMention_GoesOutWithTheMessage()
    {
        using var test = new OpenConversation(Messages(1));
        test.Page.Draft = "ask @Cla";
        test.Pump();
        test.Tap("conversation-autocomplete");
        Assert.StartsWith("ask @Claude ", test.Page.Draft, StringComparison.Ordinal);

        test.Page.Draft += "to review, not @nobody";
        test.Page.SendDraft();
        test.Pump();

        var mention = Assert.Single(Assert.Single(test.Session.Workspace.SentMessages).Mentions!);
        Assert.Equal(("agent", "@Claude"), (mention.Kind, mention.Text));
        Assert.Contains(test.Gui.Project.Host.Agents, a => a.Id == mention.TargetId);
    }

    [Fact]
    public void AMentionEditedAway_IsNotSent()
    {
        using var test = new OpenConversation(Messages(1));
        test.Page.Draft = "@Cla";
        test.Page.ApplySuggestion("@Claude");
        test.Page.Draft = "@Claud help";

        test.Page.SendDraft();

        Assert.Empty(Assert.Single(test.Session.Workspace.SentMessages).Mentions!);
    }

    [Fact]
    public void SessionsWithTheSameName_KeepTheirOwnTargets()
    {
        var composer = new ConversationComposerState();
        composer.SetMentionTargets(
        [
            new ConversationMentionTarget("session", "s1", "Codex", "Fix"),
            new ConversationMentionTarget("session", "s2", "Codex", "Fix"),
        ]);
        composer.SetDraft("@fix");
        composer.ApplySuggestion(composer.ComputeSuggestions()[0]);
        composer.SetDraft(composer.Draft + "and @fix");
        composer.ApplySuggestion(composer.ComputeSuggestions()[1]);

        var taken = composer.TakeMessage();

        Assert.NotNull(taken);
        Assert.Equal(["s1", "s2"], taken.Mentions.Select(static m => m.TargetId));
        Assert.All(taken.Mentions, m => Assert.Contains(m.Text, taken.Text, StringComparison.Ordinal));
        Assert.NotEqual(taken.Mentions[0].Text, taken.Mentions[1].Text);

        // A failed send puts the message back; sending it again must reach the same two.
        composer.Restore(taken);
        Assert.Equal(["s1", "s2"], composer.TakeMessage()!.Mentions.Select(static m => m.TargetId));
    }

    [Fact]
    public void DeviceAgentMention_UsesSingleAtSign_AndKeepsDeviceTargetId()
    {
        var composer = new ConversationComposerState();
        composer.SetMentionTargets(
        [
            new ConversationMentionTarget("device-agent", "host-2/claude", "@MacBook/Claude", AgentId: "claude", Subtitle: "MacBook"),
        ]);
        composer.SetDraft("ask @mac");
        composer.ApplySuggestion(Assert.Single(composer.ComputeSuggestions()));

        var taken = composer.TakeMessage();

        Assert.NotNull(taken);
        var mention = Assert.Single(taken.Mentions);
        Assert.Equal(("device-agent", "host-2/claude", "@MacBook/Claude", "claude"), (mention.Kind, mention.TargetId, mention.Text, mention.AgentId));
    }

    [Fact]
    public void QuickMentionButton_AppendsAtSign_AndOpensMultiCategoryPicker()
    {
        using var test = new OpenConversation(Messages(1));
        test.Page.Draft = "check";
        test.Pump();

        test.Tap("conversation-mention-btn");

        Assert.Equal("check @", test.Page.Draft);
        Assert.NotNull(test.Find("conversation-autocomplete"));
        Assert.NotNull(test.Find("mention-cat-all"));
        Assert.NotNull(test.Find("mention-cat-devices"));
        Assert.NotNull(test.Find("mention-cat-agents"));
        Assert.NotNull(test.Find("mention-cat-sessions"));
        Assert.NotNull(test.Find("mention-cat-files"));
        Assert.NotNull(test.Find("mention-cat-skills"));
    }

    [Fact]
    public void MentionWorkspaceFile_AttachesFile_AndRemovesQueryFromDraft()
    {
        using var test = new OpenConversation(Messages(1));
        test.Page.Draft = "inspect @README";
        test.Pump();

        test.Tap("mention-cat-files");
        test.Tap("mention-item-0");

        Assert.Equal("inspect ", test.Page.Draft);
        var attached = Assert.Single(test.Page.Composer.Attachments);
        Assert.Equal("README.md", attached.Name);
        Assert.False(attached.IsImage);

        // Picking the same workspace file again does not duplicate the attachment.
        test.Page.Draft = "inspect @README";
        test.Pump();
        test.Tap("mention-cat-files");
        test.Tap("mention-item-0");
        Assert.Single(test.Page.Composer.Attachments);
    }

    [Fact]
    public void SkillTrigger_WorksFromDollarSigil_AndAtMentionPicker()
    {
        using var test = new OpenConversation(Messages(1));

        // Mid-sentence $ trigger offers skills only (never non-skill slash commands).
        test.Page.Draft = "please $";
        test.Pump();
        Assert.Contains("$tdd", test.Page.ActiveAutocompleteSuggestions);
        Assert.DoesNotContain("/plan", test.Page.ActiveAutocompleteSuggestions);
        test.Page.ApplySuggestion("$tdd");
        Assert.Equal("please $tdd ", test.Page.Draft);

        // Skills also appear in the @ mention picker under Skills and are never sent as collab mentions.
        test.Page.Draft = "run @td";
        test.Pump();
        test.Tap("mention-cat-skills");
        test.Tap("mention-item-0");
        Assert.Equal("run $tdd ", test.Page.Draft);

        test.Page.SendDraft();
        test.Pump();
        var sent = Assert.Single(test.Session.Workspace.SentMessages);
        Assert.Equal("run $tdd", sent.Text);
        Assert.Empty(sent.Mentions!);
    }

    [Fact]
    public void CrossDeviceDirectMention_DispatchesDirectly_AndOpensCreatedSession()
    {
        using var test = new OpenConversation(Messages(1));
        var station = test.Session.Workspace.Hosts.Single(static h => h.Id == "station");
        var stationProject = station.Projects[0];
        var sessionsBefore = stationProject.Sessions.Count;
        var currentEntriesBefore = test.Entries.Count;

        test.Page.Draft = "@工作站";
        test.Pump();
        test.Tap("mention-cat-devices");
        test.Tap("mention-item-0");
        Assert.StartsWith("@工作站/Codex ", test.Page.Draft, StringComparison.Ordinal);
        Assert.NotNull(test.Find("conversation-direct-dispatch"));

        test.Page.Draft += "run migrations";
        test.Page.SendDraft();
        test.Pump();

        // Direct-only dispatch skips the current conversation and starts a GUI session on the remote host with the single token stripped.
        Assert.Equal(currentEntriesBefore, test.Entries.Count);
        Assert.Equal(sessionsBefore + 1, stationProject.Sessions.Count);
        var created = stationProject.Sessions[0];
        Assert.Equal("run migrations", created.Title);
        Assert.Equal("codex", created.AgentId);

        Assert.NotNull(test.Find("conversation-dispatched"));
        test.Tap("conversation-dispatched-open");
        var opened = Assert.IsType<ConversationPage>(test.Phone.Shell.TopPage);
        Assert.Equal(created.Id, opened.Session.Id);
    }

    [Fact]
    public void CrossDeviceMixedMention_DispatchesRemoteSession_AndSendsToCurrentHost()
    {
        using var test = new OpenConversation(Messages(1));
        var station = test.Session.Workspace.Hosts.Single(static h => h.Id == "station");
        var remoteSession = station.Projects[0].Sessions[0];
        var remoteEntriesBefore = test.Session.Workspace.GetConversationEntries(remoteSession).Count;
        var currentEntriesBefore = test.Entries.Count;

        test.Page.Draft = "@升级数据库";
        test.Pump();
        test.Tap("mention-cat-sessions");
        test.Tap("mention-item-0");
        test.Page.Draft += "and @Cla";
        test.Pump();
        test.Tap("mention-cat-agents");
        test.Tap("mention-item-0");

        var banner = test.Find("conversation-direct-dispatch");
        Assert.NotNull(banner);
        Assert.Contains(
            MobileLangResources.Get(MobileLangResourceKind.MentionDirectDispatchMixedBanner),
            banner.TextContent,
            StringComparison.Ordinal);

        test.Page.SendDraft();
        test.Pump();

        Assert.True(test.Session.Workspace.GetConversationEntries(remoteSession).Count > remoteEntriesBefore);
        Assert.True(test.Entries.Count > currentEntriesBefore);
        Assert.Contains(
            test.Session.Workspace.SentMessages,
            m => m.Mentions?.Any(static x => x.Kind == "agent" && x.Text == "@Claude") == true);
    }

    [Fact]
    public void CrossDeviceDirectMention_WithoutRemoteProject_RestoresDraftAndShowsNotice()
    {
        using var test = new OpenConversation(Messages(1));
        var emptyHost = new RemoteHost("empty-box", "Empty Box", HostLink.Lan, isPaired: true)
        {
            Agents = [new AgentOption("codex", "Codex", "X", "#10A37F", [], [], SupportsAcp: true, DefaultGui: true)],
        };
        test.Session.Workspace.Hosts.Add(emptyHost);

        test.Page.Draft = "@Empty";
        test.Pump();
        test.Tap("mention-cat-devices");
        test.Tap("mention-item-0");
        test.Page.Draft += "check health";

        test.Page.SendDraft();
        test.Pump();

        Assert.Contains("@Empty Box/Codex", test.Page.Draft, StringComparison.Ordinal);
        Assert.Contains("check health", test.Page.Draft, StringComparison.Ordinal);
        Assert.Contains(
            MobileLangResources.Format(MobileLangResourceKind.MentionDispatchNoProject, "Empty Box"),
            test.Find("conversation-notice")!.TextContent,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EditingAQueuedMessage_KeepsWhomItAddresses()
    {
        using var test = new OpenConversation(Messages(1));
        test.Page.Draft = "@Cla";
        test.Page.ApplySuggestion("@Claude");
        test.Page.SendDraft();
        test.Pump();

        test.Run(test.Page.EditQueuedAsync(new ConversationQueuedPrompt("q", "@Claude and more", [])));
        test.Page.SendDraft();

        Assert.Equal("@Claude", Assert.Single(test.Session.Workspace.SentMessages[^1].Mentions!).Text);
    }

    [Fact]
    public void ToolCalls_ShowTheirOutput_WhenTapped()
    {
        var step = new ConversationStep("Execute", "dotnet test") { Kind = "execute", ExitCode = 1, Output = "boom: 3 failed", Diff = ["-old", "+new"] };
        using var test = new OpenConversation(
        [
            Turn("t", isStreaming: false, new ConversationBlock("think", ConversationBlockKind.Thought, "a plan\nwith a second line"), Step("s", step)),
        ]);
        Assert.Contains("a plan", test.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("second line", test.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", test.Text, StringComparison.Ordinal);

        test.Tap("fold-s");
        test.Tap("fold-think");

        Assert.Contains("boom: 3 failed", test.Text, StringComparison.Ordinal);
        Assert.Contains("+new", test.Text, StringComparison.Ordinal);
        Assert.Contains("second line", test.Text, StringComparison.Ordinal);

        // What the reader opened stays open when the entry changes.
        test.Entries[0] = test.Entries[0] with { ErrorText = "limit reached" };
        test.Changed();
        Assert.Contains("boom: 3 failed", test.Text, StringComparison.Ordinal);
        Assert.Contains("limit reached", test.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ALongRunOfWork_IsOpenWhileItRuns_AndFoldedAfterwards()
    {
        var steps = Enumerable.Range(0, 20).Select(static i => Step($"s{i}", new ConversationStep("Read", $"file{i}.cs") { Kind = "read" })).ToArray();
        using var test = new OpenConversation([Turn("t", isStreaming: true, steps)]);
        Assert.Contains("file19.cs", test.Text, StringComparison.Ordinal);

        test.Entries[0] = test.Entries[0] with { IsStreaming = false };
        test.Changed();
        Assert.DoesNotContain("file19.cs", test.Text, StringComparison.Ordinal);

        test.Tap("fold-work:s0");
        Assert.Contains("file19.cs", test.Text, StringComparison.Ordinal);
    }

    private static ConversationEntry[] Messages(int count) => [.. Enumerable.Range(0, count).Select(static i => Message(i))];

    private static ConversationEntry Message(int index, int lines = 1) =>
        new($"u-{index}", IsUser: true, $"message {index}." + string.Concat(Enumerable.Repeat("\nline", lines - 1)), DateTimeOffset.UtcNow);

    private static ConversationEntry Turn(string id, bool isStreaming, params ConversationBlock[] blocks) =>
        new(id, IsUser: false, string.Empty, DateTimeOffset.UtcNow) { Blocks = blocks, IsStreaming = isStreaming };

    private static ConversationBlock Step(string id, ConversationStep step) => new(id, ConversationBlockKind.Step, Step: step);

    private sealed class OpenConversation : IDisposable
    {
        private long _pointer;

        public OpenConversation(IEnumerable<ConversationEntry> content)
        {
            Session = MobileAwTestApp.Fresh(signedIn: true);
            Phone = Session.LaunchPhone();
            Gui = Session.Workspace.Hosts[0].Projects[0].Sessions[0];
            Gui.Activity = SessionActivity.Idle;
            Entries = (List<ConversationEntry>)Session.Workspace.GetConversationEntries(Gui);
            Entries.Clear();
            Entries.AddRange(content);
            Phone.Shell.ShowConversation(Gui);
            Pump();
            Page = Assert.IsType<ConversationPage>(Phone.Shell.TopPage);
        }

        public MobileAwTestSession Session { get; }
        public MobileSingleViewHandle Phone { get; }
        public ConversationPage Page { get; }
        public RemoteSession Gui { get; }
        public List<ConversationEntry> Entries { get; }
        public ConversationDetails Details => Session.Workspace.GetConversationDetails(Gui);

        public Element Body => MobileAwTestSession.EnumerateElements(Phone.Root.RootElement)
            .Last(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));

        public string Text => Body.TextContent ?? string.Empty;
        public ScrollController Scroll => Body.ScrollController!;
        public double FromEnd => Scroll.MaxOffset.Y - Scroll.OffsetY;
        public int Bubbles => BubbleElements.Count();

        private IEnumerable<Element> BubbleElements => MobileAwTestSession.EnumerateElements(Body)
            .Where(static e => (e.ClassName ?? string.Empty).Contains("mob-user-bubble", StringComparison.Ordinal));

        public double TopOf(string text) =>
            BubbleElements.Single(e => (e.TextContent ?? string.Empty).Contains(text, StringComparison.Ordinal)).GetBoundingClientRect().Top;

        public Element? Find(string testId) => MobileAwTestSession.FindByTestId(Phone.Root.RootElement, testId);

        public void Changed()
        {
            _ = Session.Workspace.RefreshAsync();
            Pump();
        }

        public void Pump()
        {
            for (var i = 0; i < 3; i++)
            {
                Session.PumpFrames(2);
                Phone.Host.RunFrame();
            }
        }

        /// <summary>
        /// Waits on this thread. Awaiting would resume the test on a pool thread, where pumping frames never ends.
        /// </summary>
        public void Run(Task task)
        {
            Assert.True(Session.PumpUntil(() => task.IsCompleted, maxFrames: 1000, Phone.Host));
            task.GetAwaiter().GetResult();
            Pump();
        }

        public void Pick(string name, byte[] data) =>
            Session.Platform.HeadlessStorageProvider.EnqueueOpenFile(new HeadlessStorageFile(name, data));

        public void Wheel(bool up)
        {
            var rect = Body.GetBoundingClientRect();
            Phone.Window.WheelNotches(new Point(rect.Left + (rect.Width / 2), rect.Top + (rect.Height / 2)), up ? -3 : 3);

            // Wheel scrolling glides on the wall clock.
            Session.PumpUntil(() => !Scroll.IsScrolling, maxFrames: 200, Phone.Host);
            Pump();
        }

        public void Tap(string testId)
        {
            var element = Find(testId) ?? throw new InvalidOperationException($"No element '{testId}'.");
            var target = MobileAwTestSession.EnumerateElements(element).FirstOrDefault(static e => e.Tag == "button") ?? element;
            var rect = target.BoundingRect;
            var point = new Point(rect.Left + (rect.Width / 2), rect.Top + (rect.Height / 2));
            _pointer++;
            Phone.Root.Input.DispatchPointer(new RawPointerEvent(
                RawPointerEventType.Down, PointerType.Touch, _pointer, point,
                PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(_pointer * 1000)));
            Phone.Root.Input.DispatchPointer(new RawPointerEvent(
                RawPointerEventType.Up, PointerType.Touch, _pointer, point,
                PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds((_pointer * 1000) + 20)));
            Pump();
        }

        public void Dispose()
        {
            Phone.Dispose();
            Session.Dispose();
        }
    }
}
