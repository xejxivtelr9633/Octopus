using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Account;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Shell;
using Octopus.Platform;
using Octopus.Remote.Tests;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Top-bar account capsule, centered sign-in dialog, and signed-in dropdown menu (Scheme B).</summary>
public sealed class AccountSignInTests
{
    private sealed class RecordingOpener : IFileOpener
    {
        public List<string> Urls { get; } = [];
        public void Open(string path) { }
        public void Reveal(string path) { }
        public bool OpenUrl(string url) { Urls.Add(url); return true; }
    }

    private sealed class RecordingNavigator : ISettingsNavigator
    {
        public List<string?> Opened { get; } = [];
        public void OpenSettings(string? section = null) => Opened.Add(section);
    }

    private static async Task Wait(Task task, int milliseconds = 15_000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        await task;
    }

    private static async Task Until(Func<bool> done, string what, int milliseconds = 15_000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(done(), what);
    }

    [AvaloniaFact]
    public async Task Capsule_opens_modal_signs_in_auto_enables_relay_and_manages_account_menu()
    {
        await using var relay = new FakeRelay();
        var access = AppHost.Get<RelayAccess>();
        access.PollInterval = TimeSpan.FromMilliseconds(30);
        var runtime = AppHost.Get<RemoteHostRuntime>();
        var settings = AppHost.Get<ISettingsStore>();
        var opener = new RecordingOpener();
        var navigator = new RecordingNavigator();

        using var vm = new AccountViewModel(settings, access, runtime, navigator, opener);
        var menuOpens = 0;
        var menuCloses = 0;
        vm.MenuRequested += (_, _) => menuOpens++;
        vm.MenuCloseRequested += (_, _) => menuCloses++;

        // Signed-out defaults: official octoterm.si address, capsule shows "登录".
        Assert.False(vm.IsSignedIn);
        Assert.True(vm.ShowSignedOutCapsule);
        Assert.Equal("https://octoterm.si", vm.OfficialServerAddress);
        Assert.Equal("登录", vm.CapsuleLabel);
        Assert.Contains("octoterm.si", vm.PrimaryActionText);

        // Clicking capsule when signed out opens centered modal (not popover menu).
        vm.ActivateCapsuleCommand.Execute(null);
        Assert.True(vm.IsSignInDialogOpen);
        Assert.Equal(0, menuOpens);

        // Switch to custom server (FakeRelay) and start sign-in.
        vm.ToggleCustomServerCommand.Execute(null);
        Assert.True(vm.ShowCustomServer);
        vm.CustomServerUrl = relay.Url;
        vm.StartSignInCommand.Execute(null);

        await Until(() => vm.UserCode is not null, "device code is displayed");
        Assert.True(vm.IsSigningIn);
        Assert.Matches("^[B-Z]{4}-[B-Z]{4}$", vm.UserCode!);
        Assert.Contains(vm.UserCode!, vm.CapsuleLabel);
        Assert.Equal([$"{relay.Url}/device?code={vm.UserCode}"], opener.Urls);

        // Approve in browser -> signed in, modal auto-closes, relay host auto-enabled & online!
        Assert.True(relay.Approve(vm.UserCode!));
        await Wait(vm.SignInTask);

        Assert.True(vm.IsSignedIn);
        Assert.False(vm.IsSignInDialogOpen);
        Assert.True(vm.RelayHostEnabled);
        Assert.Equal("Ada", vm.AccountName);
        Assert.Equal("A", vm.AccountInitial);
        await Until(() => vm.IsRelayOnline, "host connects to relay automatically after sign-in");

        // Clicking capsule while signed in requests the dropdown menu (not modal).
        vm.ActivateCapsuleCommand.Execute(null);
        Assert.Equal(1, menuOpens);
        Assert.False(vm.IsSignInDialogOpen);

        // Opening web account management and remote settings work and close the menu.
        vm.OpenAccountWebCommand.Execute(null);
        Assert.EndsWith("/account", opener.Urls.Last());
        vm.OpenRemoteSettingsCommand.Execute(null);
        Assert.Equal(["remote"], navigator.Opened);
        Assert.Equal(2, menuCloses);

        // Turning off relay toggle disconnects host while staying signed in.
        vm.RelayHostEnabled = false;
        await Wait(vm.AppliedTask);
        await Until(() => !vm.IsRelayOnline, "relay disconnects when toggled off");
        Assert.True(vm.IsSignedIn);
        Assert.True(vm.IsRelayOff);

        // Signing out resets capsule back to signed-out state.
        vm.SignOutCommand.Execute(null);
        await Wait(vm.AppliedTask);
        Assert.False(vm.IsSignedIn);
        Assert.True(vm.ShowSignedOutCapsule);
        Assert.Equal("登录", vm.CapsuleLabel);
    }

    [AvaloniaFact]
    public async Task Revoked_device_switches_capsule_to_sign_in_again_state()
    {
        await using var relay = new FakeRelay();
        var access = AppHost.Get<RelayAccess>();
        access.PollInterval = TimeSpan.FromMilliseconds(30);
        var runtime = AppHost.Get<RemoteHostRuntime>();
        var settings = AppHost.Get<ISettingsStore>();

        using var vm = new AccountViewModel(settings, access, runtime, new RecordingNavigator(), new RecordingOpener());
        vm.CustomServerUrl = relay.Url;
        vm.StartSignInCommand.Execute(null);
        await Until(() => vm.UserCode is not null, "device code shown");
        Assert.True(relay.Approve(vm.UserCode!));
        await Wait(vm.SignInTask);
        await Until(() => vm.IsRelayOnline, "host online");

        relay.SignOut(runtime.Service!.Identity.Id);
        await Until(() => vm.ShowEndedCapsule, "capsule enters ended state");
        Assert.True(vm.SignInEnded);
        Assert.Equal("重新登录", vm.CapsuleLabel);
    }

    [AvaloniaFact]
    public async Task Picture_is_chosen_uploaded_shown_and_removed_from_the_account_menu()
    {
        await using var relay = new FakeRelay();
        var access = AppHost.Get<RelayAccess>();
        access.PollInterval = TimeSpan.FromMilliseconds(30);
        var picker = new FakePickerService();
        using var vm = new AccountViewModel(AppHost.Get<ISettingsStore>(), access, AppHost.Get<RemoteHostRuntime>(), new RecordingNavigator(), new RecordingOpener(), pickers: picker);
        vm.ActivateCapsuleCommand.Execute(null);
        vm.ToggleCustomServerCommand.Execute(null);
        vm.CustomServerUrl = relay.Url;
        vm.StartSignInCommand.Execute(null);
        await Until(() => vm.UserCode is not null, "device code is displayed");
        Assert.True(relay.Approve(vm.UserCode!));
        await Wait(vm.SignInTask);
        Assert.True(vm.IsSignedIn);

        // No picture yet: the logo shows, and there is nothing to remove.
        Assert.False(vm.HasAvatar);
        Assert.True(vm.ShowLogoAvatar);
        Assert.False(vm.IsUploadedAvatar);
        Assert.False(vm.CanRemoveAvatar);

        var dir = Directory.CreateTempSubdirectory("octopus-avatar-").FullName;
        try
        {
            // A picture is chosen in the system picker and sent; its address replaces the logo at once.
            var png = Path.Combine(dir, "me.png");
            await File.WriteAllBytesAsync(png, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4]);
            picker.Image = png;
            await Wait(vm.ChangeAvatarCommand.ExecuteAsync(null));
            Assert.Null(vm.AvatarError);
            Assert.False(vm.AvatarBusy);
            Assert.True(vm.IsUploadedAvatar);
            Assert.True(vm.CanRemoveAvatar);
            Assert.StartsWith(relay.Url + "/api/avatars/", access.Account!.AvatarUrl);
            Assert.NotNull(relay.AvatarOf("ada"));

            // Over 2 MB: turned down on this computer, nothing is sent and nothing changes.
            var before = relay.AvatarOf("ada");
            var big = Path.Combine(dir, "big.png");
            await File.WriteAllBytesAsync(big, new byte[2 * 1024 * 1024 + 1]);
            picker.Image = big;
            await Wait(vm.ChangeAvatarCommand.ExecuteAsync(null));
            Assert.True(vm.HasAvatarError);
            Assert.Contains("2 MB", vm.AvatarError);
            Assert.Equal(before, relay.AvatarOf("ada"));

            // Not a picture: the relay's refusal is shown in words; a later good pick clears the message.
            var text = Path.Combine(dir, "note.png");
            await File.WriteAllTextAsync(text, "just some text, not a picture");
            picker.Image = text;
            await Wait(vm.ChangeAvatarCommand.ExecuteAsync(null));
            Assert.True(vm.HasAvatarError);
            Assert.Equal(before, relay.AvatarOf("ada"));
            picker.Image = png;
            await Wait(vm.ChangeAvatarCommand.ExecuteAsync(null));
            Assert.False(vm.HasAvatarError);

            // Cancelling the picker changes nothing.
            var kept = relay.AvatarOf("ada");
            picker.Image = null;
            await Wait(vm.ChangeAvatarCommand.ExecuteAsync(null));
            Assert.Equal(kept, relay.AvatarOf("ada"));

            await Wait(vm.RemoveAvatarCommand.ExecuteAsync(null));
            Assert.False(vm.IsUploadedAvatar);
            Assert.Null(relay.AvatarOf("ada"));
            Assert.Null(access.Account!.AvatarUrl);
            Assert.True(vm.ShowLogoAvatar);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void Shell_hosts_account_capsule_and_escape_closes_sign_in_modal()
    {
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var capsule = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "AccountCapsuleButton");
        Assert.NotNull(capsule);
        // The dialog is built the first time it opens, not with the window.
        Assert.Empty(window.GetVisualDescendants().OfType<AccountSignInOverlay>());

        var shellView = Assert.IsType<ShellView>(window.Content);
        var shell = Assert.IsType<ShellViewModel>(shellView.DataContext);
        Assert.NotNull(capsule!.Command);
        capsule.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(shell.Account.IsSignInDialogOpen);
        var modal = window.GetVisualDescendants().OfType<AccountSignInOverlay>().FirstOrDefault(v => v.Name == "AccountSignInModal");
        Assert.NotNull(modal);
        Assert.True(modal!.IsVisible);

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(modal.IsVisible);

        window.Close();
    }

    [Fact]
    public async Task Protocol_activation_parses_and_forwards_auth_done_uri()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(Octopus.App.Services.ProtocolActivation.TryParseProtocolUri(["--foo", "https://octoterm.si"]));
        var parsed = Octopus.App.Services.ProtocolActivation.TryParseProtocolUri(["--flag", "octopus://auth-done"]);
        Assert.NotNull(parsed);
        Assert.Equal("octopus", parsed!.Scheme);
        Assert.Equal("auth-done", parsed.Host);

        var pipe = "oct-t-" + Guid.NewGuid().ToString("N")[..8];
        var received = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = Octopus.App.Services.ProtocolActivation.StartServer(uri => received.TrySetResult(uri), pipe);

        // Give the background listener a brief moment to create the pipe before connecting.
        var delivered = false;
        for (var i = 0; i < 10 && !delivered; i++)
        {
            delivered = Octopus.App.Services.ProtocolActivation.TryForwardToRunningInstance(parsed, pipe, timeoutMs: 200);
            if (!delivered) await Task.Delay(25, ct);
        }

        Assert.True(delivered);
        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("octopus", got.Scheme);
        Assert.Equal("auth-done", got.Host);
    }

    [AvaloniaFact]
    public async Task Pasting_a_self_hosted_relay_setup_link_signs_in_without_opening_browser()
    {
        await using var relay = new FakeRelay { SelfHostedAccessKey = "ork_desktop_self_hosted_01234567" };
        var access = AppHost.Get<RelayAccess>();
        var runtime = AppHost.Get<RemoteHostRuntime>();
        var settings = AppHost.Get<ISettingsStore>();
        var opener = new RecordingOpener();

        using var vm = new AccountViewModel(settings, access, runtime, new RecordingNavigator(), opener);
        vm.ActivateCapsuleCommand.Execute(null);
        vm.ToggleCustomServerCommand.Execute(null);

        // Paste octopus://relay?... link -> auto-splits into URL + Access Key.
        vm.CustomServerUrl = $"octopus://relay?v=1&url={Uri.EscapeDataString(relay.Url)}&key={Uri.EscapeDataString(relay.SelfHostedAccessKey)}";
        Assert.Equal(relay.Url, vm.CustomServerUrl);
        Assert.Equal(relay.SelfHostedAccessKey, vm.CustomAccessKey);

        vm.StartSignInCommand.Execute(null);
        await Wait(vm.SignInTask);

        Assert.True(vm.IsSignedIn);
        Assert.False(vm.IsSignInDialogOpen);
        Assert.Equal("", vm.CustomAccessKey); // never retained in UI after sign-in
        Assert.Empty(opener.Urls); // browser was never opened
        await Until(() => vm.IsRelayOnline, "host connects to self-hosted relay automatically");
    }
}
