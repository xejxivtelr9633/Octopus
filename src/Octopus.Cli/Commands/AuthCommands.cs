using Octopus.Cli.Control;
using Octopus.Remote.Relay;

namespace Octopus.Cli.Commands;

internal static class AuthCommands
{
    public static async Task<int> LoginAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        string? deviceName = null;
        string? serverUrl = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--device-name" && i + 1 < args.Length)
            {
                deviceName = args[++i];
            }
            else if (args[i].StartsWith("--device-name=", StringComparison.Ordinal))
            {
                deviceName = args[i]["--device-name=".Length..];
            }
            else if (args[i] == "--server" && i + 1 < args.Length)
            {
                serverUrl = args[++i];
            }
            else if (args[i].StartsWith("--server=", StringComparison.Ordinal))
            {
                serverUrl = args[i]["--server=".Length..];
            }
            else
            {
                ctx.Output.Error($"Unknown option for login: {args[i]}");
                return CliExitCodes.Usage;
            }
        }

        if (!string.IsNullOrWhiteSpace(serverUrl))
        {
            await ctx.Relay.SetUrlAsync(serverUrl).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            ctx.Settings.Update(s => s.Remote.DeviceName = deviceName.Trim());
            ctx.Settings.Flush();
        }

        var effectiveName = ctx.HostRuntime.DeviceName;
        await ctx.Relay.LoadAsync().ConfigureAwait(false);

        RelayDeviceLogin login;
        try
        {
            login = await ctx.Relay.BeginSignInAsync(effectiveName, ct).ConfigureAwait(false);
        }
        catch (RelayException ex)
        {
            ctx.Output.Error($"Could not start sign-in at {ctx.Relay.Url}: {ex.Message}");
            return CliExitCodes.Error;
        }

        if (!ctx.Output.IsJson)
        {
            Console.WriteLine();
            Console.WriteLine($"  Open in browser:  {login.VerificationUri}");
            Console.WriteLine($"  Enter code:       {login.UserCode}");
            if (login.VerificationUriComplete is not null)
            {
                Console.WriteLine($"  Direct link:      {login.VerificationUriComplete}");
            }
            Console.WriteLine();
            ctx.Output.Info("Waiting for browser confirmation...");
        }

        RelaySignInResult result;
        try
        {
            result = await ctx.Relay.CompleteSignInAsync(login, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ctx.Output.Error("Sign-in cancelled.");
            return CliExitCodes.Error;
        }
        catch (RelayException ex)
        {
            ctx.Output.Error($"Sign-in failed: {ex.Message}");
            return CliExitCodes.Error;
        }

        if (result != RelaySignInResult.SignedIn)
        {
            ctx.Output.Error($"Sign-in did not succeed ({result}).");
            return CliExitCodes.Error;
        }

        ctx.Settings.Update(s => s.Remote.RelayHostEnabled = true);
        ctx.Settings.Flush();

        var password = await ctx.HostRuntime.GetAccessPasswordAsync(ct).ConfigureAwait(false);
        var notify = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("login.notify"), cancellationToken: ct).ConfigureAwait(false);

        if (ctx.Output.IsJson)
        {
            var id = await ctx.Identity.GetAsync().ConfigureAwait(false);
            ctx.Output.WriteJson(
                new WhoAmIOutput(
                    true,
                    ctx.Relay.Account?.Id,
                    ctx.Relay.Account?.Name,
                    ctx.Relay.Account?.Email,
                    id.Id,
                    effectiveName,
                    ctx.Relay.Url),
                CliJsonContext.Default.WhoAmIOutput);
        }
        else
        {
            ctx.Output.Ok($"Signed in as {ctx.Relay.Account?.Name ?? ctx.Relay.Account?.Email ?? ctx.Relay.Account?.Id} ({ctx.Relay.Url})");
            ctx.Output.Info($"  Device name:      {effectiveName}");
            ctx.Output.Info($"  Access password:  {password}  (shown once; run 'octopus password show' anytime)");
            if (notify is { Ok: true })
            {
                ctx.Output.Ok("Notified running daemon to connect to relay.");
            }
            else
            {
                ctx.Output.Info("Daemon is not currently running. Start it with 'octopus service start' or 'octopus daemon run'.");
            }
        }

        return CliExitCodes.Success;
    }

    public static async Task<int> LogoutAsync(CliContext ctx, CancellationToken ct)
    {
        await ctx.Relay.LoadAsync().ConfigureAwait(false);
        await ctx.Relay.SignOutAsync().ConfigureAwait(false);
        ctx.Settings.Update(s => s.Remote.RelayHostEnabled = false);
        ctx.Settings.Flush();

        _ = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("login.notify"), cancellationToken: ct).ConfigureAwait(false);

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(true, "Signed out."), CliJsonContext.Default.SimpleOkOutput);
        }
        else
        {
            ctx.Output.Ok("Signed out. Local projects and data were kept.");
        }
        return CliExitCodes.Success;
    }

    public static async Task<int> WhoAmIAsync(CliContext ctx, CancellationToken ct)
    {
        await ctx.Relay.LoadAsync().ConfigureAwait(false);
        var usable = await ctx.Relay.IsUsableAsync().ConfigureAwait(false);
        var identity = await ctx.Identity.GetAsync().ConfigureAwait(false);

        var output = new WhoAmIOutput(
            usable,
            ctx.Relay.Account?.Id,
            ctx.Relay.Account?.Name,
            ctx.Relay.Account?.Email,
            identity.Id,
            ctx.HostRuntime.DeviceName,
            ctx.Relay.Url);

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(output, CliJsonContext.Default.WhoAmIOutput);
        }
        else if (!usable)
        {
            ctx.Output.Info($"Not signed in (server: {ctx.Relay.Url})");
            ctx.Output.Info($"  Device ID:   {identity.Id}");
            ctx.Output.Info($"  Device name: {ctx.HostRuntime.DeviceName}");
            ctx.Output.Info("Run 'octopus login' to sign in.");
        }
        else
        {
            ctx.Output.Info($"Account:     {output.AccountName ?? "-"} ({output.Email ?? output.AccountId})");
            ctx.Output.Info($"Device ID:   {output.DeviceId}");
            ctx.Output.Info($"Device name: {output.DeviceName}");
            ctx.Output.Info($"Server:      {output.ServerUrl}");
        }

        return CliExitCodes.Success;
    }
}
