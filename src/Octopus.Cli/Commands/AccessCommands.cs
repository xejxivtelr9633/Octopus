using Octopus.Cli.Control;
using Octopus.Remote.Security;

namespace Octopus.Cli.Commands;

internal static class AccessCommands
{
    public static async Task<int> RunPasswordAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "show";
        switch (sub)
        {
            case "show":
            {
                var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("password.get"), cancellationToken: ct).ConfigureAwait(false);
                var password = live is { Ok: true, Password: { } p }
                    ? p.Password
                    : await ctx.HostRuntime.GetAccessPasswordAsync(ct).ConfigureAwait(false);
                if (ctx.Output.IsJson)
                {
                    ctx.Output.WriteJson(new ControlPasswordResult(password), CliJsonContext.Default.ControlPasswordResult);
                }
                else
                {
                    Console.WriteLine(password);
                }
                return CliExitCodes.Success;
            }

            case "reset":
            {
                var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("password.reset"), cancellationToken: ct).ConfigureAwait(false);
                var password = live is { Ok: true, Password: { } p }
                    ? p.Password
                    : await ctx.HostRuntime.ResetAccessPasswordAsync(revokeExisting: true, ct).ConfigureAwait(false);
                if (ctx.Output.IsJson)
                {
                    ctx.Output.WriteJson(new ControlPasswordResult(password), CliJsonContext.Default.ControlPasswordResult);
                }
                else
                {
                    ctx.Output.Ok($"New access password: {password}");
                }
                return CliExitCodes.Success;
            }

            case "set":
            {
                if (args.Length < 2)
                {
                    ctx.Output.Error("Usage: octopus password set <8-char-password>");
                    return CliExitCodes.Usage;
                }
                var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("password.set", args[1]), cancellationToken: ct).ConfigureAwait(false);
                string password;
                if (live is { Ok: true, Password: { } p })
                {
                    password = p.Password;
                }
                else if (live is { Ok: false })
                {
                    ctx.Output.Error(live.Error ?? "Failed to set access password.");
                    return CliExitCodes.Error;
                }
                else
                {
                    try
                    {
                        password = await ctx.HostRuntime.SetAccessPasswordAsync(args[1], revokeExisting: true, ct).ConfigureAwait(false);
                    }
                    catch (ArgumentException ex)
                    {
                        ctx.Output.Error(ex.Message);
                        return CliExitCodes.Usage;
                    }
                }

                if (ctx.Output.IsJson)
                {
                    ctx.Output.WriteJson(new ControlPasswordResult(password), CliJsonContext.Default.ControlPasswordResult);
                }
                else
                {
                    ctx.Output.Ok($"Access password updated: {password}");
                }
                return CliExitCodes.Success;
            }

            default:
                ctx.Output.Error($"Unknown password subcommand: {sub} (expected show|reset|set)");
                return CliExitCodes.Usage;
        }
    }

    public static async Task<int> RunLanAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0].ToLowerInvariant() is not ("on" or "off"))
        {
            ctx.Output.Error("Usage: octopus lan on|off");
            return CliExitCodes.Usage;
        }

        var enable = args[0].Equals("on", StringComparison.OrdinalIgnoreCase);
        var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("lan.set", Flag: enable), cancellationToken: ct).ConfigureAwait(false);
        if (live is not { Ok: true })
        {
            ctx.Settings.Update(s => s.Remote.LanEnabled = enable);
            ctx.Settings.Flush();
        }

        var message = live?.Message ?? (enable ? $"LAN listening enabled on port {ctx.HostRuntime.LanPort}." : "LAN listening disabled.");
        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(true, message), CliJsonContext.Default.SimpleOkOutput);
        }
        else
        {
            ctx.Output.Ok(message);
        }
        return CliExitCodes.Success;
    }

    public static async Task<int> RunPairAsync(CliContext ctx, CancellationToken ct)
    {
        var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("pair.open"), cancellationToken: ct).ConfigureAwait(false);
        if (live is not { Ok: true, Pair: { } pair })
        {
            ctx.Output.Error(live?.Error ?? "Daemon is not running. Start it first with 'octopus service start' or 'octopus daemon run'.");
            return CliExitCodes.Error;
        }

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(pair, CliJsonContext.Default.ControlPairResult);
        }
        else
        {
            ctx.Output.Ok("Pairing window open for 5 minutes:");
            Console.WriteLine($"  {pair.PairingLink}");
        }
        return CliExitCodes.Success;
    }

    public static async Task<int> RunDevicesAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        if (sub == "list")
        {
            var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("devices.list"), cancellationToken: ct).ConfigureAwait(false);
            PairedDeviceOutput[] entries;
            if (live is { Ok: true, Devices: { } d })
            {
                entries = [.. d.Select(static x => new PairedDeviceOutput(x.DeviceId, x.Name, x.Kind, x.Connected, x.PairedAt, x.LastSeenAt))];
            }
            else
            {
                var store = new PairedPeerStore(Path.Combine(ctx.Identity.Folder, "devices.json"));
                entries = [.. store.Peers.Select(static p => new PairedDeviceOutput(p.Id, p.Name, p.Kind.ToString().ToLowerInvariant(), false, p.PairedAt, p.LastSeenAt ?? p.PairedAt))];
            }

            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(entries, CliJsonContext.Default.PairedDeviceOutputArray);
            }
            else if (entries.Length == 0)
            {
                ctx.Output.Info("No paired devices.");
            }
            else
            {
                ctx.Output.WriteTable(
                    ["DEVICE ID", "NAME", "KIND", "CONNECTED", "LAST SEEN"],
                    [.. entries.Select(static e => new[] { e.DeviceId, e.Name, e.Kind, e.Connected ? "yes" : "no", e.LastSeenAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") })]);
            }
            return CliExitCodes.Success;
        }

        if (sub == "revoke")
        {
            if (args.Length < 2)
            {
                ctx.Output.Error("Usage: octopus devices revoke <device-id>");
                return CliExitCodes.Usage;
            }
            var targetId = args[1];
            var live = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("devices.revoke", targetId), cancellationToken: ct).ConfigureAwait(false);
            if (live is not { Ok: true })
            {
                var store = new PairedPeerStore(Path.Combine(ctx.Identity.Folder, "devices.json"));
                store.Remove(targetId);
            }

            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(new SimpleOkOutput(true, $"Revoked {targetId}."), CliJsonContext.Default.SimpleOkOutput);
            }
            else
            {
                ctx.Output.Ok($"Revoked device {targetId}.");
            }
            return CliExitCodes.Success;
        }

        ctx.Output.Error($"Unknown devices subcommand: {sub} (expected list|revoke)");
        return CliExitCodes.Usage;
    }

    public static async Task<int> RunConfigAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || !string.Equals(args[0], "trust-account", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Output.Error("Usage: octopus config trust-account [on|off]");
            return CliExitCodes.Usage;
        }

        var store = new Runtime.CliConfigStore(ctx.Paths.DataDirectory);
        var model = store.Load();
        if (args.Length == 1)
        {
            var state = model.TrustAccountDevices ? "on" : "off";
            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(new SimpleOkOutput(true, $"trust-account={state}"), CliJsonContext.Default.SimpleOkOutput);
            }
            else
            {
                ctx.Output.Info($"trust-account: {state}");
            }
            return CliExitCodes.Success;
        }

        if (args[1].ToLowerInvariant() is not ("on" or "off"))
        {
            ctx.Output.Error("Usage: octopus config trust-account on|off");
            return CliExitCodes.Usage;
        }

        var enabled = args[1].Equals("on", StringComparison.OrdinalIgnoreCase);
        model.TrustAccountDevices = enabled;
        store.Save(model);

        _ = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("trust-account.set", Flag: enabled), cancellationToken: ct).ConfigureAwait(false);

        if (enabled && !ctx.Output.IsJson)
        {
            ctx.Output.Warn("Security warning: enabling trust-account lets ANY device signed in to your account access this machine without the 8-character access password.");
        }

        var msg = enabled ? "trust-account enabled." : "trust-account disabled (access password or pairing required).";
        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(true, msg), CliJsonContext.Default.SimpleOkOutput);
        }
        else
        {
            ctx.Output.Ok(msg);
        }
        return CliExitCodes.Success;
    }
}
