using System.Diagnostics;
using System.Runtime.InteropServices;
using Octopus.Cli.Control;
using Octopus.Cli.Runtime;
using Octopus.Cli.Service;

namespace Octopus.Cli.Commands;

internal static class DaemonCommands
{
    public static async Task<int> RunDaemonGroupAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        return sub switch
        {
            "run" => await RunForegroundAsync(ctx, ct).ConfigureAwait(false),
            "status" => await StatusAsync(ctx, ct).ConfigureAwait(false),
            "stop" => await StopAsync(ctx, ct).ConfigureAwait(false),
            _ => UsageError(ctx, $"Unknown daemon subcommand: {sub} (expected run|status|stop)"),
        };
    }

    public static async Task<int> RunServiceGroupAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        if (sub == "status")
        {
            var status = await ServiceManager.GetStatusAsync(ct).ConfigureAwait(false);
            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(status, CliJsonContext.Default.ServiceStatusOutput);
            }
            else
            {
                ctx.Output.Info($"Platform:  {status.Platform}");
                ctx.Output.Info($"Service:   {status.ServiceName}");
                ctx.Output.Info($"Installed: {(status.Installed ? "yes" : "no")}");
                ctx.Output.Info($"Running:   {(status.Running ? "yes" : "no")} ({status.Detail})");
            }
            return CliExitCodes.Success;
        }

        var (ok, message) = sub switch
        {
            "install" => await ServiceManager.InstallAsync(ctx.Global.DataDirectory, ct).ConfigureAwait(false),
            "uninstall" => await ServiceManager.UninstallAsync(ct).ConfigureAwait(false),
            "start" => await ServiceManager.StartAsync(ct).ConfigureAwait(false),
            "stop" => await ServiceManager.StopAsync(ct).ConfigureAwait(false),
            "restart" => await ServiceManager.RestartAsync(ct).ConfigureAwait(false),
            _ => (false, $"Unknown service subcommand: {sub} (expected install|uninstall|start|stop|restart|status)"),
        };

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(ok, message), CliJsonContext.Default.SimpleOkOutput);
        }
        else if (ok)
        {
            ctx.Output.Ok(message);
        }
        else
        {
            ctx.Output.Error(message);
        }
        return ok ? CliExitCodes.Success : CliExitCodes.Error;
    }

    private static async Task<int> RunForegroundAsync(CliContext ctx, CancellationToken ct)
    {
        if (!CliLockGuard.TryAcquire(ctx.Paths.DataDirectory, out var lockGuard, out var holder))
        {
            var who = holder?.Role == CliLockGuard.DesktopRole
                ? $"Octopus Desktop (PID {holder.Pid?.ToString() ?? "unknown"})"
                : $"another Octopus daemon (PID {holder?.Pid?.ToString() ?? "unknown"})";
            ctx.Output.Error($"Data directory '{ctx.Paths.DataDirectory}' is locked by {who}. Close it first or set --data-dir.");
            return CliExitCodes.LockHeld;
        }

        using var _ = lockGuard;
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        using var sigTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; stopCts.Cancel(); });
        using var sigInt = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGINT, s => { s.Cancel = true; stopCts.Cancel(); });

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopCts.Cancel();
        };

        var cliConfig = new CliConfigStore(ctx.Paths.DataDirectory).Load();
        await ctx.HostRuntime.SetTrustAccountDevicesAsync(cliConfig.TrustAccountDevices, stopCts.Token).ConfigureAwait(false);
        await ctx.HostWorkspace.InitializeAsync(stopCts.Token).ConfigureAwait(false);
        await ctx.HostRuntime.ApplyAsync(stopCts.Token).ConfigureAwait(false);

        await using var control = new ControlServer(
            ctx.Paths.DataDirectory,
            (req, reqCt) => HandleControlRequestAsync(ctx, req, stopCts, reqCt));
        control.Start();

        var identity = await ctx.Identity.GetAsync().ConfigureAwait(false);
        Console.WriteLine($"[octopus] daemon ready pid={Environment.ProcessId} version={CliBuildInfo.VersionString} deviceId={identity.Id} name=\"{ctx.HostRuntime.DeviceName}\" relay={ctx.HostRuntime.RelayState?.ToString() ?? "off"} lan={(ctx.HostRuntime.LanEnabled ? ctx.HostRuntime.LanPort.ToString() : "off")}");

        try
        {
            await ctx.Relay.KeepFreshAsync(TimeSpan.FromHours(12), stopCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Console.WriteLine("[octopus] shutting down daemon...");
        ctx.Settings.Flush();
        await ctx.HostRuntime.DisposeAsync().ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private static async Task<int> StatusAsync(CliContext ctx, CancellationToken ct)
    {
        var resp = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("status"), cancellationToken: ct).ConfigureAwait(false);
        DaemonStatusPayload status;
        if (resp is { Ok: true, Status: { } live })
        {
            status = live;
        }
        else
        {
            await ctx.Relay.LoadAsync().ConfigureAwait(false);
            var usable = await ctx.Relay.IsUsableAsync().ConfigureAwait(false);
            var id = await ctx.Identity.GetAsync().ConfigureAwait(false);
            status = new DaemonStatusPayload(
                Running: false,
                Pid: null,
                Version: CliBuildInfo.VersionString,
                Target: CliBuildInfo.UpdateTarget,
                DeviceId: id.Id,
                DeviceName: ctx.HostRuntime.DeviceName,
                SignedIn: usable,
                AccountName: ctx.Relay.Account?.Name,
                AccountEmail: ctx.Relay.Account?.Email,
                RelayUrl: ctx.Relay.Url,
                RelayState: "stopped",
                RelayError: null,
                LanEnabled: ctx.Settings.Current.Remote.LanEnabled,
                LanPort: ctx.HostRuntime.LanPort,
                ListenError: null,
                SessionCount: 0,
                ActiveSessionCount: 0,
                ConnectedDevices: 0,
                WorkingSetBytes: 0);
        }

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(status, CliJsonContext.Default.DaemonStatusPayload);
        }
        else
        {
            ctx.Output.Info($"Daemon:     {(status.Running ? $"running (PID {status.Pid})" : "stopped")}");
            ctx.Output.Info($"Version:    v{status.Version} ({status.Target})");
            ctx.Output.Info($"Device:     {status.DeviceName} ({status.DeviceId})");
            ctx.Output.Info($"Account:    {(status.SignedIn ? $"{status.AccountName ?? status.AccountEmail}" : "not signed in")}");
            ctx.Output.Info($"Relay:      {status.RelayState} ({status.RelayUrl}){(status.RelayError is null ? "" : $" [{status.RelayError}]")}");
            ctx.Output.Info($"LAN:        {(status.LanEnabled ? $"on (port {status.LanPort})" : "off")}");
            if (status.Running)
            {
                ctx.Output.Info($"Sessions:   {status.ActiveSessionCount} active / {status.SessionCount} total");
                ctx.Output.Info($"Connected:  {status.ConnectedDevices} device(s)");
                ctx.Output.Info($"Memory:     {status.WorkingSetBytes / (1024.0 * 1024.0):0.0} MB RSS");
            }
        }

        return CliExitCodes.Success;
    }

    private static async Task<int> StopAsync(CliContext ctx, CancellationToken ct)
    {
        var resp = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("stop"), cancellationToken: ct).ConfigureAwait(false);
        if (resp is not { Ok: true })
        {
            ctx.Output.Info("Daemon is not running.");
            return CliExitCodes.Success;
        }

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(true, "Daemon stopping."), CliJsonContext.Default.SimpleOkOutput);
        }
        else
        {
            ctx.Output.Ok("Sent stop signal to running daemon.");
        }
        return CliExitCodes.Success;
    }

    private static async Task<ControlResponse> HandleControlRequestAsync(
        CliContext ctx,
        ControlRequest request,
        CancellationTokenSource stopCts,
        CancellationToken ct)
    {
        switch (request.Method)
        {
            case "status":
            {
                var id = await ctx.Identity.GetAsync().ConfigureAwait(false);
                var usable = await ctx.Relay.IsUsableAsync().ConfigureAwait(false);
                var status = new DaemonStatusPayload(
                    Running: true,
                    Pid: Environment.ProcessId,
                    Version: CliBuildInfo.VersionString,
                    Target: CliBuildInfo.UpdateTarget,
                    DeviceId: id.Id,
                    DeviceName: ctx.HostRuntime.DeviceName,
                    SignedIn: usable,
                    AccountName: ctx.Relay.Account?.Name,
                    AccountEmail: ctx.Relay.Account?.Email,
                    RelayUrl: ctx.Relay.Url,
                    RelayState: ctx.HostRuntime.RelayState?.ToString() ?? "off",
                    RelayError: ctx.HostRuntime.RelayError,
                    LanEnabled: ctx.HostRuntime.LanEnabled,
                    LanPort: ctx.HostRuntime.LanPort,
                    ListenError: ctx.HostRuntime.ListenError,
                    SessionCount: ctx.HostWorkspace.SessionCount,
                    ActiveSessionCount: ctx.HostWorkspace.ActiveSessionCount,
                    ConnectedDevices: ctx.HostRuntime.Service?.Connections.Count ?? 0,
                    WorkingSetBytes: Process.GetCurrentProcess().WorkingSet64);
                return new ControlResponse(true, Status: status);
            }

            case "stop":
                _ = Task.Run(() => stopCts.Cancel());
                return new ControlResponse(true, Message: "Stopping daemon.");

            case "login.notify":
                ctx.Settings.Load();
                await ctx.HostRuntime.ApplyAsync(ct).ConfigureAwait(false);
                return new ControlResponse(true, Message: "Reloaded relay state.");

            case "password.get":
                return new ControlResponse(true, Password: new ControlPasswordResult(await ctx.HostRuntime.GetAccessPasswordAsync(ct).ConfigureAwait(false)));

            case "password.reset":
                return new ControlResponse(true, Password: new ControlPasswordResult(await ctx.HostRuntime.ResetAccessPasswordAsync(revokeExisting: true, ct).ConfigureAwait(false)));

            case "password.set":
                return new ControlResponse(true, Password: new ControlPasswordResult(await ctx.HostRuntime.SetAccessPasswordAsync(request.Arg1 ?? "", revokeExisting: true, ct).ConfigureAwait(false)));

            case "lan.set":
                ctx.Settings.Update(s => s.Remote.LanEnabled = request.Flag);
                ctx.Settings.Flush();
                await ctx.HostRuntime.ApplyAsync(ct).ConfigureAwait(false);
                return new ControlResponse(true, Message: request.Flag ? $"LAN listening enabled on port {ctx.HostRuntime.LanPort}." : "LAN listening disabled.");

            case "trust-account.set":
                await ctx.HostRuntime.SetTrustAccountDevicesAsync(request.Flag, ct).ConfigureAwait(false);
                return new ControlResponse(true, Message: request.Flag ? "trust-account enabled." : "trust-account disabled.");

            case "pair.open":
            {
                var duration = TimeSpan.FromMinutes(5);
                var link = await ctx.HostRuntime.OpenPairingLinkAsync(duration, ct).ConfigureAwait(false);
                return new ControlResponse(true, Pair: new ControlPairResult(link, DateTimeOffset.UtcNow + duration));
            }

            case "devices.list":
            {
                var service = await ctx.HostRuntime.EnsureServiceAsync(ct).ConfigureAwait(false);
                var connectedIds = service.Connections.Select(static c => c.DeviceId).ToHashSet(StringComparer.Ordinal);
                var entries = (ctx.HostRuntime.Devices?.Peers ?? [])
                    .Select(p => new ControlDeviceEntry(p.Id, p.Name, p.Kind.ToString().ToLowerInvariant(), connectedIds.Contains(p.Id), p.PairedAt, p.LastSeenAt ?? p.PairedAt))
                    .ToArray();
                return new ControlResponse(true, Devices: entries);
            }

            case "devices.revoke":
            {
                if (string.IsNullOrWhiteSpace(request.Arg1))
                {
                    return new ControlResponse(false, Error: "Device id is required.");
                }
                var service = await ctx.HostRuntime.EnsureServiceAsync(ct).ConfigureAwait(false);
                await service.RevokeAsync(request.Arg1).ConfigureAwait(false);
                return new ControlResponse(true, Message: $"Revoked device {request.Arg1}.");
            }

            default:
                return new ControlResponse(false, Error: $"Unknown control method: {request.Method}");
        }
    }

    private static int UsageError(CliContext ctx, string message)
    {
        ctx.Output.Error(message);
        return CliExitCodes.Usage;
    }
}
