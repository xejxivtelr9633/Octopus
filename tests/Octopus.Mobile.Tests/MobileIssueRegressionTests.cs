using AwAUI;
using AwAUI.Platform;
using Octopus.Core.Agents;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileIssueRegressionTests
{
    [Fact]
    public async Task DevicesTabView_RemoveHostAsync_RemovesStaleCloudHostFromWorkspace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var staleCloud = new RemoteHost("cloud:old-machine", "Old Cloud Host", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "old-machine",
        };
        session.Workspace.Hosts.Clear();
        session.Workspace.Hosts.Add(staleCloud);

        var view = new DevicesTabView { Workspace = session.Workspace };
        using var mounted = session.MountNode(view);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        Assert.Single(session.Workspace.Hosts);
        await session.Workspace.RemoveHostAsync(staleCloud, ct);
        Assert.Empty(session.Workspace.Hosts);
    }

    [Fact]
    public async Task DemoWorkspace_ClearBotChatAsync_EmptiesHomeConversation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);

        var bot = session.Workspace.Hosts[0].Bots[0];
        Assert.NotEmpty(bot.Sessions);
        var homeSession = bot.Sessions[0];
        await session.Workspace.SendConversationMessageAsync(homeSession, "remember this", cancellationToken: ct);
        Assert.NotEmpty(session.Workspace.GetConversationEntries(homeSession));

        await session.Workspace.ClearBotChatAsync(bot, homeSession, ct);

        Assert.Empty(session.Workspace.GetConversationEntries(homeSession));
    }

    [Fact]
    public async Task BotDetailPage_SettingsTab_AllowsSelectingProviderAndShowsProviderInModelList()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var host = session.Workspace.Hosts[0];
        var bot = host.Bots[0];
        var page = new BotDetailPage
        {
            Bot = bot,
            InitialTab = BotDetailTab.Settings,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page);
        await page.LoadBotConfigOptionsAsync(ct);
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-agent-picker"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-picker"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-config-card"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-list"));

        await page.SelectProviderAsync(AgentBackendRefs.Provider("openrouter"), ct);
        await page.SelectModelAsync("gpt-5.4", ct);

        Assert.Equal("provider:openrouter", bot.BackendRef);
        Assert.Equal("gpt-5.4", bot.Model);
    }

    [Fact]
    public async Task BotDetailPage_SettingsTab_SwitchesAgentAndUpdatesCompatibleProvidersAndModelsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("zh-CN");

        var host = session.Workspace.Hosts[0];
        var bot = host.Bots[0];
        Assert.Equal("claude", bot.AgentId);

        var page = new BotDetailPage
        {
            Bot = bot,
            InitialTab = BotDetailTab.Settings,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page, size: new Size(390, 844));
        await page.LoadBotConfigOptionsAsync(ct);
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        // Both installed host agents are selectable.
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-agent-option-claude"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-agent-option-codex"));

        // Under claude, only Anthropic-compatible providers are listed; OpenAI Responses providers are hidden.
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-option-cowork"));
        Assert.Null(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-option-openai-gateway"));

        await page.SelectProviderAsync(AgentBackendRefs.Provider("cowork"), ct);
        await page.SelectModelAsync("claude-opus-4-6", ct);
        Assert.Equal("provider:cowork", bot.BackendRef);
        Assert.Equal("claude-opus-4-6", bot.Model);

        // Switch the bot's agent from claude to codex: stale provider & model clear, and compatible providers follow codex.
        await page.SelectAgentAsync("codex", ct);
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        Assert.Equal("codex", bot.AgentId);
        Assert.Null(bot.BackendRef);
        Assert.Null(bot.Model);

        Assert.Null(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-option-cowork"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-option-openai-gateway"));

        var modelList = MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-list");
        Assert.NotNull(modelList);
        var modelTexts = string.Join(
            " ",
            MobileAwTestSession.EnumerateElements(modelList)
                .OfType<AwAUI.UI.TextElement>()
                .Select(static t => t.Content ?? string.Empty));
        Assert.Contains("gpt-5.4", modelTexts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("claude-opus-4-6", modelTexts, StringComparison.OrdinalIgnoreCase);

        await page.SelectProviderAsync(AgentBackendRefs.Provider("openai-gateway"), ct);
        Assert.Equal("provider:openai-gateway", bot.BackendRef);
    }

    [Fact]
    public void MainTabsPage_AccountTab_TouchTapOpensListItemAndTouchDragScrollsBody()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 620));

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.SelectTab(MainTabsPage.TabAccountId);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        Assert.NotNull(bodyEl);
        Assert.True(bodyEl.ScrollController.MaxOffset.Y > 0, $"Expected scrollable Account tab body, got MaxOffsetY={bodyEl.ScrollController.MaxOffset.Y}");

        // Touch-scroll upward inside the Account tab body.
        var scrollX = bodyEl.BoundingRect.Left + (bodyEl.BoundingRect.Width * 0.5f);
        var startY = bodyEl.BoundingRect.Top + (bodyEl.BoundingRect.Height * 0.7f);
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 1, new Point(scrollX, startY),
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 1, new Point(scrollX, startY - 40),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(26)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 1, new Point(scrollX, startY - 120),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(42)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 1, new Point(scrollX, startY - 120),
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(58)));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.True(bodyEl.ScrollController.OffsetY > 0, $"Expected Account tab to scroll on touch drag, got OffsetY={bodyEl.ScrollController.OffsetY}");

        // Reset scroll so the Notifications row is within the visible viewport and verify a real touch tap navigates.
        var notifRow = MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-notifications-row");
        Assert.NotNull(notifRow);
        var targetScrollY = Math.Max(0, notifRow.BoundingRect.Top - bodyEl.BoundingRect.Top - 80);
        bodyEl.ScrollController.JumpTo(0, targetScrollY);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        var rect = notifRow.BoundingRect;
        var tapPoint = new Point(rect.Left + (rect.Width * 0.5f), rect.Top + (rect.Height * 0.5f));
        var hit = phone.Host.Pipeline.HitTest(tapPoint);
        Assert.NotNull(hit);

        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 2, tapPoint,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(100)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 2, tapPoint,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(120)));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.True(
            phone.Shell.TopPage is NotificationsPage,
            $"Expected NotificationsPage after tapping ({tapPoint.X:F1},{tapPoint.Y:F1}) [body={bodyEl.BoundingRect}, row={rect}, hit={hit.Tag}.{hit.ClassName} slot={hit.GetAttribute("data-slot")}], got {phone.Shell.TopPage?.GetType().Name}");
    }

    [Fact]
    public void MainTabs_ActivityAndBots_BackgroundWorkspaceChanged_MarshalsFrameRequestToUiThread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var uiThreadId = Environment.CurrentManagedThreadId;
        var offThreadFrameRequests = 0;
        phone.Root.FrameRequested += _ =>
        {
            if (Environment.CurrentManagedThreadId != uiThreadId)
            {
                Interlocked.Increment(ref offThreadFrameRequests);
            }
        };

        // Activity tab is active by default; trigger Workspace.Changed from a dedicated background thread.
        RunOnBackgroundThread(() => _ = session.Workspace.RefreshAsync(ct));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        // Switch to Bots tab and repeat from a dedicated background thread.
        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.SelectTab(MainTabsPage.TabBotsId);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        RunOnBackgroundThread(() => _ = session.Workspace.RefreshAsync(ct));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.Equal(0, Volatile.Read(ref offThreadFrameRequests));
    }

    [Fact]
    public void WelcomePage_UseLocalOnly_ResetRoot_MeSettingsRowTapNavigatesToSettingsPage()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: false);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        Assert.IsType<WelcomePage>(phone.Shell.TopPage);

        // Transition from WelcomePage to MainTabsPage via Local mode (triggers MobileAwShell.ResetRoot).
        session.Account.UseLocalOnly();
        session.PumpFrames(4);
        phone.Host.RunFrame();

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        Assert.IsType<MainTabsPage>(phone.Shell.TopPage);

        // Tap the Me tab (index 3) in the floating GlassTabBar.
        var glassTabs = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .Where(static e => string.Equals(e.GetAttribute("data-slot"), "arc-glass-tab-bar-tab", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(4, glassTabs.Count);
        TapElement(phone, glassTabs[3], pointerId: 10);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.Equal(MainTabsPage.TabAccountId, mainTabs.ActiveTabId);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-tab-view"));

        // Scroll Settings row into view if needed, then tap it with a real touch down/up.
        var settingsRow = MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-settings-row");
        Assert.NotNull(settingsRow);
        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        if (bodyEl is not null && settingsRow.BoundingRect.Bottom > bodyEl.BoundingRect.Bottom)
        {
            var targetScrollY = Math.Max(0, settingsRow.BoundingRect.Top - bodyEl.BoundingRect.Top - 80);
            bodyEl.ScrollController.JumpTo(0, targetScrollY);
            session.PumpFrames(2);
            phone.Host.RunFrame();
        }

        TapElement(phone, settingsRow, pointerId: 11);
        session.PumpFrames(4);
        phone.Host.RunFrame();

        Assert.IsType<SettingsPage>(phone.Shell.TopPage);
    }

    [Fact]
    public void MainTabsPage_FloatingBottomTabbar_RepeatedTouchSwitchesStayInSync()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        (string Id, int Index)[] sequence =
        [
            (MainTabsPage.TabBotsId, 1),
            (MainTabsPage.TabHostsId, 2),
            (MainTabsPage.TabAccountId, 3),
            (MainTabsPage.TabActivityId, 0),
            (MainTabsPage.TabAccountId, 3),
            (MainTabsPage.TabBotsId, 1),
            (MainTabsPage.TabActivityId, 0),
        ];

        for (var i = 0; i < sequence.Length; i++)
        {
            var (expectedTab, tabIndex) = sequence[i];
            var glassTabs = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
                .Where(static e => string.Equals(e.GetAttribute("data-slot"), "arc-glass-tab-bar-tab", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(4, glassTabs.Count);
            TapElement(phone, glassTabs[tabIndex], pointerId: 20 + i);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            Assert.Equal(expectedTab, mainTabs.ActiveTabId);
            var updatedTabs = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
                .Where(static e => string.Equals(e.GetAttribute("data-slot"), "arc-glass-tab-bar-tab", StringComparison.Ordinal))
                .ToList();
            Assert.Equal("true", updatedTabs[tabIndex].GetAttribute("data-selected"));

            var expectedViewId = expectedTab switch
            {
                MainTabsPage.TabBotsId => "bots-tab-view",
                MainTabsPage.TabHostsId => "devices-tab-view",
                MainTabsPage.TabAccountId => "account-tab-view",
                _ => "activity-tab-view",
            };
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, expectedViewId));
        }
    }

    [Fact]
    public void MainTabsPage_SearchSheet_BackdropTapDismissesOverlay()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.OpenQuickSearch();
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.True(mainTabs.IsSearchOpen);

        var scrim = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-sheet-scrim", StringComparison.Ordinal));
        Assert.NotNull(scrim);

        // Tap the top portion of the backdrop scrim (above the 85vh sheet panel).
        var tapPoint = new Point(scrim.BoundingRect.Left + (scrim.BoundingRect.Width * 0.5f), 40f);
        var hit = phone.Host.Pipeline.HitTest(tapPoint);
        Assert.NotNull(hit);
        Assert.Equal("arc-mobile-sheet-scrim", hit.GetAttribute("data-slot"));

        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 31, tapPoint,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(300)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 31, tapPoint,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(320)));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.False(mainTabs.IsSearchOpen);
    }

    [Fact]
    public void MainTabsPage_SafeAreaUpdate_OffsetsHeaderBelowStatusBar()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        session.Bridge.SafeArea.UpdateSafeArea(new Thickness(0, 48.8, 0, 24));
        session.PumpFrames(4);
        phone.Host.RunFrame();

        var pageEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page", StringComparison.Ordinal));
        var pageHeader = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-header", StringComparison.Ordinal));
        var header = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => e.ClassName.Contains("mob-header", StringComparison.Ordinal));
        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        Assert.NotNull(header);
        Assert.True(
            header.BoundingRect.Top >= 48f,
            $"Expected .mob-header below 48.8px SafeAreaTop, got Top={header.BoundingRect.Top:F1} (pageRect={pageEl?.BoundingRect}, pageHeaderRect={pageHeader?.BoundingRect}, bodyRect={bodyEl?.BoundingRect}, pageHeaderStyle='{pageHeader?.InlineStyle}')");
    }

    [Fact]
    public void BotDetailPage_SoulEditor_ScrollsOnTouchDragAndWheelForLongMultilineAndWrappedContent()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("zh-CN");

        var host = session.Workspace.Hosts[0];
        var bot = host.Bots[0];
        var longSoul = string.Join(
            '\n',
            Enumerable.Range(1, 30).Select(i => $"## Section {i}\n这是一个很长的 SOUL.md 段落，用来验证移动端在窄屏自动换行与多行场景下都可以在输入框内顺畅滚动，不会被裁剪或锁死。"));
        bot.SoulMarkdown = longSoul;

        var page = new BotDetailPage
        {
            Bot = bot,
            InitialTab = BotDetailTab.Home,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page, size: new Size(390, 844));
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        var scrollBox = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "mob-textarea-scroll", StringComparison.Ordinal));
        var inputEl = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "mob-textarea-input", StringComparison.Ordinal));
        Assert.NotNull(scrollBox);
        Assert.NotNull(inputEl);
        Assert.True(
            inputEl.BoundingRect.Height > scrollBox.BoundingRect.Height + 100f,
            $"Expected inner textarea to grow to full wrapped content height ({inputEl.BoundingRect.Height:F1}px > {scrollBox.BoundingRect.Height:F1}px).");
        Assert.True(
            scrollBox.ScrollController.MaxOffset.Y > 100,
            $"Expected SOUL.md editor scroll container to have vertical overflow, got MaxOffsetY={scrollBox.ScrollController.MaxOffset.Y:F1}");

        // Touch-drag upward starting directly inside the SOUL.md textarea.
        var centerX = scrollBox.BoundingRect.Left + (scrollBox.BoundingRect.Width * 0.5f);
        var startY = scrollBox.BoundingRect.Top + (scrollBox.BoundingRect.Height * 0.7f);
        var hit = mounted.Host.Pipeline.HitTest(new Point(centerX, startY));
        Assert.Same(inputEl, hit);

        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 51, new Point(centerX, startY),
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 51, new Point(centerX, startY - 40),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(26)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 51, new Point(centerX, startY - 140),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(42)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 51, new Point(centerX, startY - 140),
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(58)));
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        var offsetAfterTouch = scrollBox.ScrollController.OffsetY;
        Assert.True(
            offsetAfterTouch > 50,
            $"Expected SOUL.md editor to scroll on touch drag, got OffsetY={offsetAfterTouch:F1} (MaxOffsetY={scrollBox.ScrollController.MaxOffset.Y:F1})");

        // Editing the draft while scrolled must preserve the scroll container's offset.
        page.DocumentDraft = longSoul + "\n## Appended Line";
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        Assert.True(
            scrollBox.ScrollController.OffsetY >= offsetAfterTouch - 1,
            $"Expected scroll offset to stay preserved after edit, before={offsetAfterTouch:F1}, after={scrollBox.ScrollController.OffsetY:F1}");

        // Mouse wheel over the textarea also scrolls smoothly.
        var offsetBeforeWheel = scrollBox.ScrollController.OffsetY;
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Wheel, PointerType.Mouse, 0, new Point(centerX, startY),
            PointerButtons.None, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(120),
            wheelDeltaY: -3f));
        session.PumpFrames(10);
        mounted.Host.RunFrame();

        Assert.True(
            scrollBox.ScrollController.OffsetY > offsetBeforeWheel,
            $"Expected wheel scroll to advance SOUL.md editor, before={offsetBeforeWheel:F1}, after={scrollBox.ScrollController.OffsetY:F1}");

        // Once scrolled to the bottom of SOUL.md, dragging upward chains cleanly to the outer Page body.
        var bodyEl = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        Assert.NotNull(bodyEl);
        scrollBox.ScrollController.JumpTo(0, scrollBox.ScrollController.MaxOffset.Y);
        session.PumpFrames(2);
        mounted.Host.RunFrame();

        var pageOffsetBefore = bodyEl.ScrollController.OffsetY;
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 52, new Point(centerX, startY),
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(200)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 52, new Point(centerX, startY - 40),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(216)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 52, new Point(centerX, startY - 120),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(232)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 52, new Point(centerX, startY - 120),
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(248)));
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        if (bodyEl.ScrollController.MaxOffset.Y > 0)
        {
            Assert.True(
                bodyEl.ScrollController.OffsetY > pageOffsetBefore,
                $"Expected touch drag at textarea bottom to chain to outer page scroll, before={pageOffsetBefore:F1}, after={bodyEl.ScrollController.OffsetY:F1}");
        }
    }

    [Fact]
    public void BotDetailPage_SoulEditor_LongSingleParagraphWithoutNewlinesWrapsAndScrolls()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);

        var host = session.Workspace.Hosts[0];
        var bot = host.Bots[0];
        // A single paragraph with zero '\n' characters: under default field-sizing: fixed this measured as 1 line tall
        // and clipped everything beyond the box height with no way to scroll.
        bot.SoulMarkdown = string.Concat(Enumerable.Repeat("负责巡检构建日志、分析测试失败并输出中文修复建议，确保移动端长段落无换行符时也能完整排版并滚动。", 20));

        var page = new BotDetailPage
        {
            Bot = bot,
            InitialTab = BotDetailTab.Home,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page, size: new Size(390, 844));
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        var scrollBox = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "mob-textarea-scroll", StringComparison.Ordinal));
        var inputEl = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "mob-textarea-input", StringComparison.Ordinal));
        Assert.NotNull(scrollBox);
        Assert.NotNull(inputEl);
        Assert.True(
            scrollBox.ScrollController.MaxOffset.Y > 100,
            $"Expected soft-wrapped single-paragraph SOUL.md to overflow scroll box, got MaxOffsetY={scrollBox.ScrollController.MaxOffset.Y:F1}, inputH={inputEl.BoundingRect.Height:F1}, boxH={scrollBox.BoundingRect.Height:F1}");

        // Also verify short/empty content keeps full box width and no spurious scrollbar.
        page.DocumentDraft = "Hi";
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        Assert.True(
            inputEl.BoundingRect.Width >= scrollBox.BoundingRect.Width - 4f,
            $"Expected short SOUL.md textarea to span full scroll box width ({inputEl.BoundingRect.Width:F1} vs {scrollBox.BoundingRect.Width:F1}).");
        Assert.True(
            scrollBox.ScrollController.MaxOffset.Y <= 1,
            $"Expected short SOUL.md not to overflow scroll box, got MaxOffsetY={scrollBox.ScrollController.MaxOffset.Y:F1}");

        // Also verify soft-keyboard inset propagation on BotDetailPage.
        session.Bridge.SafeArea.UpdateKeyboardInset(300);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        var pageEl = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page", StringComparison.Ordinal));
        Assert.NotNull(pageEl);
        Assert.Equal("300", pageEl.GetAttribute("data-keyboard-inset"));
    }

    private static void TapElement(MobileSingleViewHandle phone, AwAUI.UI.Element element, long pointerId)
    {
        var rect = element.BoundingRect;
        var point = new Point(rect.Left + (rect.Width * 0.5f), rect.Top + (rect.Height * 0.5f));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(pointerId * 50)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds((pointerId * 50) + 20)));
    }

    private static void RunOnBackgroundThread(Action work)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        if (failure is not null)
        {
            throw failure;
        }
    }
}
