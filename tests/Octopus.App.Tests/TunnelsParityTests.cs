using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TunnelsParityTests
{
    [Fact]
    public void TunnelRow_formats_titles_routes_addresses_messages_and_logs()
    {
        var localSpec = new TunnelSpec
        {
            Id = "tun-local",
            Kind = TunnelKind.Local,
            BindAddress = "127.0.0.1",
            ListenPort = 5173,
            TargetHost = "localhost",
            TargetPort = 5173,
        };
        var run = new TunnelRun(localSpec.Id);
        var localRow = new AwTunnelRow(localSpec, run, host: "prod-web");

        Assert.Equal(AppLangResources.Format(AppLangResourceKind.TunnelsNameLocal, ":5173"), localRow.Title);
        Assert.Equal("localhost:5173", localRow.Address);
        Assert.Equal("http://localhost:5173", localRow.LocalPreviewUrl);
        Assert.DoesNotContain("127.0.0.1", localRow.Route, StringComparison.Ordinal);
        Assert.Null(localRow.Message);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.TunnelsLogEmpty), localRow.LogText);

        run.Assign(new TunnelStatus(TunnelState.Waiting));
        Assert.True(localRow.IsOn);
        Assert.True(localRow.IsBusy);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.TunnelsStatusWaiting, "prod-web"), localRow.Message);

        run.Assign(new TunnelStatus(TunnelState.Running, Warning: TunnelWarning.TargetUnreachable));
        Assert.True(localRow.IsRunning);
        Assert.True(localRow.IsWarning);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.TunnelsWarnTarget), localRow.Message);

        run.Assign(new TunnelStatus(TunnelState.Failed, Failure: TunnelFailure.LocalPortInUse));
        Assert.True(localRow.IsFailed);
        Assert.False(localRow.IsOn);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.TunnelsFailLocalPort, 5173), localRow.Message);

        run.AppendLog("ssh: bind failed");
        Assert.Equal("ssh: bind failed", localRow.LogText);

        var remoteSpec = new TunnelSpec
        {
            Id = "tun-remote",
            Name = "Webhook",
            Kind = TunnelKind.Remote,
            BindAddress = "0.0.0.0",
            ListenPort = 9000,
            TargetHost = "127.0.0.1",
            TargetPort = 3000,
        };
        var remoteRow = new AwTunnelRow(remoteSpec, host: "prod-web");
        Assert.Equal("Webhook", remoteRow.Title);
        Assert.Null(remoteRow.LocalPreviewUrl);
        Assert.Equal("localhost:9000", remoteRow.Address);
        Assert.Contains("0.0.0.0", remoteRow.Route, StringComparison.Ordinal);
    }

    [Fact]
    public void TunnelsPanelView_renders_empty_state_menus_and_log_toggle()
    {
        using var session = AwTestApp.Fresh();
        var added = 0;
        var startedAll = 0;
        var stoppedAll = 0;
        AwTunnelRow? toggled = null;
        string? previewed = null;
        AwTunnelRow? copied = null;
        AwTunnelRow? edited = null;
        AwTunnelRow? deleted = null;

        var emptyPanel = new AwTunnelsPanelView
        {
            Host = "staging-box",
            OnAddTunnel = () => added++,
            OnStartAllTunnels = () => startedAll++,
            OnStopAllTunnels = () => stoppedAll++,
        };

        using (var h = session.MountNode(emptyPanel, new Size(340, 480)))
        {
            var text = CollectText(h.Root.RootElement);
            Assert.Contains("staging-box", text, StringComparison.Ordinal);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.TunnelsEmptyTitle), text, StringComparison.Ordinal);
            h.ClickAttribute("data-slot", "tunnels-add-btn");
            Assert.Equal(1, added);

            var panelMenu = emptyPanel.BuildPanelMenu();
            panelMenu.Single(i => i.Id == "tunnels-start-all").OnClick?.Invoke();
            panelMenu.Single(i => i.Id == "tunnels-stop-all").OnClick?.Invoke();
            Assert.Equal(1, startedAll);
            Assert.Equal(1, stoppedAll);
        }

        var localRun = new TunnelRun("tun-1");
        localRun.Assign(new TunnelStatus(TunnelState.Running));
        localRun.AppendLog("Forwarding ready");
        var localRow = new AwTunnelRow(
            new TunnelSpec
            {
                Id = "tun-1",
                Name = "Frontend",
                Kind = TunnelKind.Local,
                BindAddress = "127.0.0.1",
                ListenPort = 5173,
                TargetHost = "localhost",
                TargetPort = 5173,
            },
            localRun,
            "staging-box");

        var remoteRow = new AwTunnelRow(
            new TunnelSpec
            {
                Id = "tun-2",
                Name = "Callback",
                Kind = TunnelKind.Remote,
                BindAddress = "127.0.0.1",
                ListenPort = 8080,
                TargetHost = "localhost",
                TargetPort = 3000,
            },
            host: "staging-box");

        var panel = new AwTunnelsPanelView
        {
            Host = "staging-box",
            Tunnels = [localRow, remoteRow],
            OnToggleTunnel = r => toggled = r,
            OnOpenPreviewUrl = u => previewed = u,
            OnCopyAddress = r => copied = r,
            OnEditTunnel = r => edited = r,
            OnDeleteTunnel = r => deleted = r,
        };

        using (var h = session.MountNode(panel, new Size(340, 480)))
        {
            var localMenu = panel.BuildRowMenu(localRow);
            Assert.Contains(localMenu, i => i.Id == "tunnel-preview");
            Assert.Contains(localMenu, i => i.Id == "tunnel-open");
            localMenu.Single(i => i.Id == "tunnel-preview").OnClick?.Invoke();
            localMenu.Single(i => i.Id == "tunnel-copy").OnClick?.Invoke();
            localMenu.Single(i => i.Id == "tunnel-edit").OnClick?.Invoke();
            localMenu.Single(i => i.Id == "tunnel-delete").OnClick?.Invoke();
            Assert.Equal("http://localhost:5173", previewed);
            Assert.Same(localRow, copied);
            Assert.Same(localRow, edited);
            Assert.Same(localRow, deleted);

            var remoteMenu = panel.BuildRowMenu(remoteRow);
            Assert.DoesNotContain(remoteMenu, i => i.Id == "tunnel-preview");
            Assert.DoesNotContain(remoteMenu, i => i.Id == "tunnel-open");

            Assert.Null(h.FindByAttribute("data-slot", "tunnel-log"));
            localMenu.Single(i => i.Id == "tunnel-log").OnClick?.Invoke();
            session.PumpFrames(2);
            var logEl = h.FindByAttribute("data-slot", "tunnel-log");
            Assert.NotNull(logEl);
            Assert.Contains("Forwarding ready", CollectText(logEl!), StringComparison.Ordinal);

            h.ClickAttribute("data-action", "tunnel-toggle");
            Assert.Same(localRow, toggled);
        }
    }

    [Fact]
    public async Task Runtime_tunnels_support_add_expose_reprompt_edit_delete_and_bulk_control()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeTunnels = new FakeTunnelService();
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            services => services.Replace(ServiceDescriptor.Singleton<ITunnelService>(fakeTunnels)));

        var runtime = host.Runtime;
        runtime.ProjectService.AddProject("/srv/api", "Remote API", sshHost: "prod-api", activate: true);

        // 1. Add tunnel with non-loopback bind address triggers expose confirmation; declining re-opens form.
        var exposedSpec = new TunnelSpec
        {
            Id = "tun-exposed",
            Name = "Public Dev",
            Kind = TunnelKind.Local,
            BindAddress = "0.0.0.0",
            ListenPort = 5173,
            TargetHost = "localhost",
            TargetPort = 5173,
        };
        var addTask = runtime.AddTunnelAsync(ct);
        Assert.Equal(AwDialogKind.TunnelForm, runtime.Dialogs.ActiveKind);
        runtime.Dialogs.Complete(exposedSpec);

        // Expose confirmation appears; decline to return to form with the typed values preserved.
        await WaitForDialogAsync(runtime.Dialogs, AwDialogKind.Confirm, ct);
        var confirmReq = Assert.IsType<AwConfirmDialogRequest>(runtime.Dialogs.ActivePayload);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.TunnelExposeTitle), confirmReq.Title);
        Assert.Contains("0.0.0.0", confirmReq.Message, StringComparison.Ordinal);
        runtime.Dialogs.Complete(false);

        await WaitForDialogAsync(runtime.Dialogs, AwDialogKind.TunnelForm, ct);
        var repromptReq = Assert.IsType<AwTunnelFormRequest>(runtime.Dialogs.ActivePayload);
        Assert.Same(exposedSpec, repromptReq.Initial);
        runtime.Dialogs.Complete(exposedSpec);
        await WaitForDialogAsync(runtime.Dialogs, AwDialogKind.Confirm, ct);
        runtime.Dialogs.Complete(true);

        var added = await addTask;
        Assert.NotNull(added);
        Assert.Contains("tun-exposed", fakeTunnels.StartedIds);
        var row = Assert.Single(runtime.ExplorerState.Tunnels);
        Assert.Equal("Public Dev", row.Title);
        Assert.True(row.IsRunning);

        // 2. Editing preserves IsLogOpen when the spec is replaced.
        row.IsLogOpen = true;
        var editedSpec = new TunnelSpec
        {
            Id = row.Spec.Id,
            Name = "Renamed Dev",
            Kind = TunnelKind.Local,
            BindAddress = "127.0.0.1",
            ListenPort = 5174,
            TargetHost = "localhost",
            TargetPort = 5173,
        };
        var editTask = runtime.EditTunnelAsync(row, ct);
        Assert.Equal(AwDialogKind.TunnelForm, runtime.Dialogs.ActiveKind);
        runtime.Dialogs.Complete(editedSpec);
        await editTask;

        var updatedRow = Assert.Single(runtime.ExplorerState.Tunnels);
        Assert.Equal("Renamed Dev", updatedRow.Title);
        Assert.True(updatedRow.IsLogOpen);

        // 3. StopAll / StartAll control active runs without restarting already-running ones.
        runtime.StopAllTunnels();
        Assert.False(updatedRow.IsOn);
        var startCountBefore = fakeTunnels.StartedIds.Count;
        runtime.StartAllTunnels();
        Assert.True(updatedRow.IsRunning);
        Assert.Equal(startCountBefore + 1, fakeTunnels.StartedIds.Count);
        runtime.StartAllTunnels();
        Assert.Equal(startCountBefore + 1, fakeTunnels.StartedIds.Count);

        // 4. Delete confirms with formatted tunnel title (no raw {0}) and removes the tunnel.
        var deleteTask = runtime.DeleteTunnelAsync(updatedRow, ct);
        Assert.Equal(AwDialogKind.Confirm, runtime.Dialogs.ActiveKind);
        var deleteConfirm = Assert.IsType<AwConfirmDialogRequest>(runtime.Dialogs.ActivePayload);
        Assert.Contains("Renamed Dev", deleteConfirm.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("{0}", deleteConfirm.Message, StringComparison.Ordinal);
        runtime.Dialogs.Complete(true);

        Assert.True(await deleteTask);
        Assert.Empty(runtime.ExplorerState.Tunnels);
        Assert.Contains(updatedRow.Spec.Id, fakeTunnels.StoppedIds);
    }

    private static async Task WaitForDialogAsync(AwDialogCoordinator dialogs, AwDialogKind expected, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (dialogs.ActiveKind != expected && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5, ct);
        }

        Assert.Equal(expected, dialogs.ActiveKind);
    }

    private static string CollectText(Element element)
    {
        var parts = new List<string>();
        Visit(element);
        return string.Join(' ', parts);

        void Visit(Element current)
        {
            if (current is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                parts.Add(te.Content);
            }

            foreach (var child in current.Children)
            {
                Visit(child);
            }
        }
    }

    private sealed class FakeTunnelService : ITunnelService
    {
        private readonly Dictionary<string, TunnelRun> _runs = new(StringComparer.Ordinal);

        public event EventHandler<string>? Changed;

        public List<string> StartedIds { get; } = [];

        public List<string> StoppedIds { get; } = [];

        public TunnelRun RunOf(string tunnelId)
        {
            if (!_runs.TryGetValue(tunnelId, out var run))
            {
                run = new TunnelRun(tunnelId);
                _runs[tunnelId] = run;
            }

            return run;
        }

        public void Start(Project project, TunnelSpec tunnel)
        {
            StartedIds.Add(tunnel.Id);
            RunOf(tunnel.Id).Assign(new TunnelStatus(TunnelState.Running));
            Changed?.Invoke(this, tunnel.Id);
        }

        public void Stop(string tunnelId)
        {
            StoppedIds.Add(tunnelId);
            RunOf(tunnelId).Assign(TunnelStatus.Stopped);
            Changed?.Invoke(this, tunnelId);
        }

        public void StopAll()
        {
            foreach (var id in _runs.Keys.ToList())
            {
                Stop(id);
            }
        }

        public void Initialize()
        {
        }

        public void Dispose()
        {
        }
    }
}
