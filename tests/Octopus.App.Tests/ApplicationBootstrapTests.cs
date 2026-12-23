using AwA.Arc.Fonts;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ApplicationBootstrapTests
{
    [Fact]
    public void OctopusAwApplication_starts_under_DesktopApplicationLifetime_and_mounts_shell()
    {
        using var session = AwTestApp.Fresh();

        var exitCode = session.RunDesktop(ctx =>
        {
            Assert.NotNull(ctx.Lifetime.MainWindow);
            Assert.Equal("Octopus", ctx.Lifetime.MainWindow!.Options.Title);
            Assert.NotNull(ctx.Application.ThemeService);
            Assert.NotNull(ctx.Application.PlatformServices);

            var shellElement = FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-shell");
            Assert.NotNull(shellElement);
            Assert.NotNull(FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-topbar"));
            Assert.NotNull(FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-rail"));
            Assert.NotNull(FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-workspace"));
            Assert.True(ctx.MainHost.Root.FrameNumber > 0);
        });

        Assert.Equal(0, exitCode);
        Assert.Null(Application.Current);
    }

    [Fact]
    public void OctopusAwApplication_starts_under_SingleViewApplicationLifetime_and_mounts_shell()
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.AttachSingleView(initialDark: true);

        Assert.NotNull(handle.Application.ThemeService);
        Assert.True(handle.Application.ThemeService!.IsDark);
        Assert.Equal("dark", handle.Root.RootElement.GetAttribute("data-arc-theme"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "octopus-shell"));
        Assert.True(handle.Root.FrameNumber > 0);
    }

    [Fact]
    public async Task Platform_service_adapters_work_against_HeadlessPlatform_test_doubles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var services = session.PlatformServices;

        // Dispatcher
        Assert.True(services.Dispatcher.CheckAccess());
        var ran = false;
        await services.Dispatcher.InvokeAsync(() => ran = true, ct);
        Assert.True(ran);

        // Clipboard
        Assert.True(services.Clipboard.IsSupported);
        Assert.True(await services.Clipboard.SetTextAsync("hello awaui", ct));
        Assert.Equal("hello awaui", await services.Clipboard.GetTextAsync(ct));

        // Storage picker
        Assert.True(services.StoragePicker.IsSupported);
        session.Platform.HeadlessStorageProvider.EnqueueOpenFile(new HeadlessStorageFile("sample.txt", "octopus"));
        var picked = await services.StoragePicker.OpenFileAsync(new FilePickerOptions { Title = "Pick" }, ct);
        Assert.NotNull(picked);
        Assert.Equal("sample.txt", picked!.Name);

        // Launcher
        Assert.True(services.Launcher.IsSupported);
        var uri = new Uri("https://octoterm.si/");
        Assert.True(services.Launcher.CanLaunchUri(uri));
        Assert.True(await services.Launcher.LaunchUriAsync(uri, ct));
        Assert.Single(session.Platform.HeadlessLauncher.LaunchUriCalls, uri);

        // Tray
        Assert.True(services.Tray.IsSupported);
        Assert.True(services.Tray.Show(toolTip: "Octopus"));
        Assert.True(services.Tray.IsVisible);
        services.Tray.Hide();
        Assert.False(services.Tray.IsVisible);

        // Notifications
        Assert.True(services.Notifications.IsSupported);
        var id = await services.Notifications.ShowAsync("Build", "Passed", "notif-1", ct);
        Assert.Equal("notif-1", id);
        Assert.Single(session.Platform.HeadlessNotifications.ActiveNotifications);
    }

    [Fact]
    public void TempAppPaths_is_isolated_outside_real_user_octopus_folder()
    {
        using var session = AwTestApp.Fresh();
        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(session.Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
        Assert.False(session.Paths.Home.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ShouldStartInTray_opens_main_window_immediately_after_update_unless_background_flag_passed()
    {
        var settings = new AppSettingsModel
        {
            Tray = new TraySettings { Enabled = true, CloseToTray = true },
            Startup = new StartupSettings { StartInTray = true },
        };

        Assert.True(OctopusAwApplication.ShouldStartInTray([], settings, justUpdated: false));
        Assert.False(OctopusAwApplication.ShouldStartInTray([], settings, justUpdated: true));
        Assert.True(OctopusAwApplication.ShouldStartInTray(["--background"], settings, justUpdated: true));
    }

    [Fact]
    public void StartInTray_skips_initial_window_flash_and_reopen_handler_opens_and_restores_window()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseToTray = true;
            s.Startup.StartInTray = true;
        });
        var reopen = new FakeAppReopenHandler();

        var application = new OctopusAwApplication(
            settings: settings,
            platform: null,
            shellFactory: _ => new Div(),
            shutdownMode: ShutdownMode.OnLastWindowClose)
        {
            AppReopenHandlerOverride = reopen,
            IsHeadlessOverride = false,
        };

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose);

        var verified = false;
        platform.Dispatcher.Post(() =>
        {
            try
            {
                var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);

                // Tray attached without constructing or flashing a main window.
                Assert.True(application.IsTrayAttached);
                Assert.Null(desktop.MainWindow);
                Assert.Equal(ShutdownMode.OnExplicitShutdown, desktop.ShutdownMode);
                Assert.True(reopen.IsAttached);

                // Dock click / Finder reopen lazily creates and shows the main window.
                reopen.Trigger();
                platform.RunFrame();

                Assert.NotNull(desktop.MainWindow);
                Assert.True(desktop.MainWindow!.IsVisible);

                // Hiding the window to tray and triggering OS reopen brings it back.
                desktop.MainWindow.Hide();
                Assert.False(desktop.MainWindow.IsVisible);

                reopen.Trigger();
                platform.RunFrame();
                Assert.True(desktop.MainWindow.IsVisible);

                verified = true;
            }
            finally
            {
                application.RequestExplicitQuit(0);
            }
        });

        var exitCode = builder.RunApplication(application, []);
        Assert.Equal(0, exitCode);
        Assert.True(verified);
        Assert.False(reopen.IsAttached);
    }

    private sealed class FakeAppReopenHandler : IAppReopenHandler
    {
        private Action? _callback;

        public bool IsAttached => _callback is not null;

        public IDisposable Attach(Action onReopen)
        {
            _callback = onReopen;
            return new DetachHandle(this);
        }

        public void Trigger() => _callback?.Invoke();

        private sealed class DetachHandle(FakeAppReopenHandler owner) : IDisposable
        {
            public void Dispose() => owner._callback = null;
        }
    }

    private static Element? FindByAttribute(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
