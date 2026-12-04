using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotGroupApprovalTests
{
    [AvaloniaFact]
    public void LongApproval_CanBeReadAndAcceptedByTouchOnAShortScreen()
    {
        using var phone = new Phone();
        var host = new RemoteHost("host", "Test computer", HostLink.Lan, isPaired: true);
        var group = new RemoteBotGroup(host, "review", "Report review") { PendingApprovalCount = 2 };
        host.BotGroups.Add(group);
        var longApproval = new RemoteBotGroupApproval
        {
            GroupId = group.Id,
            ApprovalId = "report",
            BotName = "Report bot",
            Title = "Review report --input " + new string('a', 240),
            Detail = string.Join('\n', Enumerable.Range(1, 22).Select(n => $"Report section {n}: inputs and expected output.")),
            WarningMessage = "Check the selected report before continuing.",
            Options = [new("deny", "Cancel review"), new("later", "Review later"), new("allow", "Approve this report", "allow_once")],
        };
        var workspace = new ApprovalWorkspace(group, longApproval);
        var shell = new MobileShell(workspace, phone.Account);
        phone.Window.Width = 320;
        phone.Window.Height = 568;
        phone.Window.Content = shell;
        shell.ShowBotGroup(group);
        var page = Assert.IsType<BotGroupDetailPage>(shell.Top);
        var vm = Assert.IsType<BotGroupDetailViewModel>(page.DataContext);
        var composer = page.FindControl<Control>("GroupComposerField")!;
        var transcript = page.FindControl<ScrollViewer>("TranscriptScroll")!;
        Assert.True(Phone.Until(() => composer.Bounds.Height > 0));
        var composerBottom = composer.TranslatePoint(new Point(0, composer.Bounds.Height), phone.Window)!.Value.Y;
        Assert.InRange(composerBottom, 1, phone.Window.ClientSize.Height);
        var scroll = Assert.IsType<ScrollViewer>(page.FindControl<ScrollViewer>("ApprovalScroll"));
        Assert.True(Phone.Until(() => scroll.Viewport.Height > 0 && scroll.ScrollBarMaximum.Y > 0));
        var fullHeight = scroll.Viewport.Height;
        phone.Window.Height = 480;
        Assert.True(Phone.Until(() => scroll.Viewport.Height > 0 && scroll.Viewport.Height < fullHeight));
        Assert.True(transcript.Bounds.Height > 0);
        composerBottom = composer.TranslatePoint(new Point(0, composer.Bounds.Height), phone.Window)!.Value.Y;
        Assert.InRange(composerBottom, 1, phone.Window.ClientSize.Height);

        var title = Assert.Single(scroll.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == longApproval.Title);
        Assert.InRange(title.Bounds.Width, 1, scroll.Viewport.Width);
        Assert.True(title.Bounds.Height > 2 * title.FontSize);
        var detail = Assert.Single(scroll.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == longApproval.Detail);
        Assert.True(detail.Bounds.Height > scroll.Viewport.Height);
        var allow = Assert.Single(scroll.GetVisualDescendants().OfType<Button>(), b =>
            b.DataContext is BotGroupApprovalOptionViewModel { OptionId: "allow" });
        Point? HitTarget()
        {
            var center = allow.TranslatePoint(new Point(allow.Bounds.Width / 2, allow.Bounds.Height / 2), phone.Window);
            var hit = center is { } p ? phone.Window.InputHitTest(p) as Visual : null;
            return hit == allow || hit?.GetVisualAncestors().Contains(allow) == true ? center : null;
        }

        Assert.Null(HitTarget());
        for (var i = 0; i < 60 && HitTarget() is null; i++)
        {
            var start = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height * .82), phone.Window)!.Value;
            var end = start - new Point(0, scroll.Bounds.Height * .64);
            using var finger = phone.Window.TouchBegin(start);
            phone.Window.TouchMove(finger, start - new Point(0, 12));
            Phone.Pump();
            phone.Window.TouchMove(finger, end);
            Phone.Pump();
            phone.Window.TouchEnd(finger, end);
            Phone.Pump();
        }
        Assert.True(scroll.Offset.Y > 0);
        var target = HitTarget();
        Assert.NotNull(target);
        using var tap = phone.Window.TouchBegin(target.Value);
        phone.Window.TouchEnd(tap, target.Value);

        Assert.True(Phone.Until(() => vm.PendingApprovals.Count == 1));
        Assert.Equal((group.Id, "report", "allow"), Assert.Single(workspace.Responses));
        Assert.Equal("other", Assert.Single(vm.PendingApprovals).Approval.ApprovalId);
        Assert.True(vm.HasPendingApprovals);
    }

    private sealed class ApprovalWorkspace(RemoteBotGroup group, RemoteBotGroupApproval longApproval) : IRemoteWorkspace
    {
        private readonly List<RemoteBotGroupApproval> _pending =
        [
            new() { GroupId = group.Id, ApprovalId = "other", BotName = "Editor", Title = "Review summary", Options = [new("skip", "Skip")] },
            longApproval,
        ];

        public List<(string Group, string Approval, string? Option)> Responses { get; } = [];

        public Task<RemoteBotGroupRoomSnapshot> ReadBotGroupRoomAsync(RemoteBotGroup group, string? threadId, long? beforeSequence,
            int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteBotGroupRoomSnapshot(group, threadId, [], [.. _pending], false));

        public Task RespondBotGroupApprovalAsync(RemoteBotGroup group, string approvalId, string? optionId, CancellationToken cancellationToken)
        {
            Responses.Add((group.Id, approvalId, optionId));
            _pending.RemoveAll(a => a.ApprovalId == approvalId);
            group.PendingApprovalCount = _pending.Count;
            return Task.CompletedTask;
        }

        public ObservableCollection<RemoteHost> Hosts { get; } = [group.Host];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => throw new NotSupportedException();
        public Task ReleaseSizeAsync(RemoteSession session) => throw new NotSupportedException();
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
    }
}
