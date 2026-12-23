using System.Text;
using Octopus.Cli.Terminal;
using Octopus.Core.Terminals;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Terminal;

namespace Octopus.Cli.Commands;

internal static class RemoteCommands
{
    public static async Task<int> RunHostsAsync(CliContext ctx, CancellationToken ct)
    {
        await ctx.Relay.LoadAsync().ConfigureAwait(false);
        var pairedStore = new PairedPeerStore(Path.Combine(ctx.Identity.Folder, "hosts.json"));
        var byId = new Dictionary<string, HostEntryOutput>(StringComparer.Ordinal);

        foreach (var peer in pairedStore.Peers)
        {
            byId[peer.Id] = new HostEntryOutput(
                peer.Id,
                peer.Name,
                peer.Kind.ToString().ToLowerInvariant(),
                Online: false,
                Paired: true,
                Platform: null,
                AppVersion: null,
                LastSeenAt: peer.LastSeenAt);
        }

        var endpoint = await ctx.Relay.GetAsync(cancellationToken: ct).ConfigureAwait(false);
        if (endpoint is not null)
        {
            try
            {
                var devices = await RelayAccountClient.ListDevicesAsync(endpoint, ct).ConfigureAwait(false);
                foreach (var d in devices)
                {
                    var paired = byId.ContainsKey(d.Id);
                    byId[d.Id] = new HostEntryOutput(
                        d.Id,
                        d.Name,
                        d.Kind,
                        d.Online,
                        paired,
                        d.Platform,
                        AppVersion: null,
                        d.LastSeenAt);
                }
            }
            catch (RelayException ex)
            {
                ctx.Output.Warn($"Could not fetch account devices from relay: {ex.Message}");
            }
        }

        var results = byId.Values
            .OrderByDescending(static h => h.Online)
            .ThenBy(static h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(results, CliJsonContext.Default.HostEntryOutputArray);
        }
        else if (results.Length == 0)
        {
            ctx.Output.Info("No hosts found. Sign in with 'octopus login' or pair a host.");
        }
        else
        {
            ctx.Output.WriteTable(
                ["NAME", "DEVICE ID", "KIND", "ONLINE", "PAIRED", "PLATFORM"],
                [.. results.Select(static h => new[] { h.Name, h.DeviceId, h.Kind, h.Online ? "yes" : "no", h.Paired ? "yes" : "no", h.Platform ?? "-" })]);
        }

        return CliExitCodes.Success;
    }

    public static async Task<int> RunCloudAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        await ctx.Relay.LoadAsync().ConfigureAwait(false);
        var endpoint = await ctx.Relay.GetAsync(cancellationToken: ct).ConfigureAwait(false);
        if (endpoint is null)
        {
            ctx.Output.Error("Not signed in. Run 'octopus login' first.");
            return CliExitCodes.Error;
        }

        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        try
        {
            switch (sub)
            {
                case "list":
                case "status":
                {
                    var result = await RelayCloudClient.ListMachinesAsync(endpoint, ct).ConfigureAwait(false);
                    if (result is null || !result.Enabled)
                    {
                        ctx.Output.Info("Octopus Cloud is not enabled on this server.");
                        return CliExitCodes.Success;
                    }

                    var machines = result.Machines
                        .Select(static m => new CloudMachineOutput(
                            m.Id, m.Name, m.State, m.Stage, m.Online, m.DeviceId,
                            m.Plan.Name, m.ImageVersion, m.Usage.TotalTrafficBytes, m.Usage.TrafficLimitBytes))
                        .ToArray();

                    if (ctx.Output.IsJson)
                    {
                        ctx.Output.WriteJson(machines, CliJsonContext.Default.CloudMachineOutputArray);
                    }
                    else if (machines.Length == 0)
                    {
                        ctx.Output.Info("No cloud machines provisioned.");
                    }
                    else
                    {
                        ctx.Output.WriteTable(
                            ["NAME", "ID", "STATE", "ONLINE", "PLAN", "TRAFFIC"],
                            [.. machines.Select(static m => new[]
                            {
                                m.Name,
                                m.Id,
                                m.State,
                                m.Online ? "yes" : "no",
                                m.PlanName,
                                $"{m.TotalTrafficBytes / (1024.0 * 1024.0 * 1024.0):0.00}/{m.TrafficLimitBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB",
                            })]);
                    }
                    return CliExitCodes.Success;
                }

                case "start":
                case "stop":
                {
                    var target = args.Length > 1 ? args[1] : null;
                    var machine = await ResolveCloudMachineAsync(endpoint, target, ct).ConfigureAwait(false);
                    if (machine is null)
                    {
                        ctx.Output.Error(target is null ? "No cloud machine found." : $"Cloud machine not found: {target}");
                        return CliExitCodes.Error;
                    }

                    var updated = sub == "start"
                        ? await RelayCloudClient.StartMachineAsync(endpoint, machine.Id, ct).ConfigureAwait(false)
                        : await RelayCloudClient.StopMachineAsync(endpoint, machine.Id, ct).ConfigureAwait(false);

                    if (ctx.Output.IsJson)
                    {
                        ctx.Output.WriteJson(new SimpleOkOutput(true, $"{updated.Name}: {updated.State}"), CliJsonContext.Default.SimpleOkOutput);
                    }
                    else
                    {
                        ctx.Output.Ok($"Cloud machine '{updated.Name}' ({updated.Id}) -> {updated.State} ({updated.Stage})");
                    }
                    return CliExitCodes.Success;
                }

                default:
                    ctx.Output.Error($"Unknown cloud subcommand: {sub} (expected list|status|start|stop)");
                    return CliExitCodes.Usage;
            }
        }
        catch (RelayException ex)
        {
            ctx.Output.Error($"Cloud request failed: {ex.Message}");
            return CliExitCodes.Error;
        }
    }

    public static async Task<int> RunAttachAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length == 0)
        {
            ctx.Output.Error("Usage: octopus attach <host-name-or-id> [project-name-or-id]");
            return CliExitCodes.Usage;
        }

        var hostQuery = args[0];
        var projectFilter = args.Length > 1 ? args[1] : null;

        var client = await ConnectToHostAsync(ctx, hostQuery, ct).ConfigureAwait(false);
        if (client is null) return CliExitCodes.Error;

        try
        {
            var projects = await client.ListProjectsAsync(ct).ConfigureAwait(false);
            if (projects.Count == 0)
            {
                ctx.Output.Error("Remote host has no projects.");
                return CliExitCodes.Error;
            }

            var project = string.IsNullOrWhiteSpace(projectFilter)
                ? projects[0]
                : projects.FirstOrDefault(p =>
                    string.Equals(p.Id, projectFilter, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Name, projectFilter, StringComparison.OrdinalIgnoreCase))
                    ?? projects[0];

            var items = await client.ListItemsAsync(project.Id, ct).ConfigureAwait(false);
            var item = items.FirstOrDefault(static i => i.Kind == ItemKinds.Terminal)
                ?? await client.CreateItemAsync(new CreateItemMessage { ProjectId = project.Id, Kind = ItemKinds.Terminal, Title = "CLI Terminal" }, ct).ConfigureAwait(false);

            var (cols, rows) = ConsoleRawMode.GetWindowSize();
            var terminalFactory = client.OpenTerminal(item.Id);
            await using var terminal = terminalFactory.Start(new LaunchSpec("", [], null, new Dictionary<string, string>()), cols, rows);

            ctx.Output.Info($"Attached to {hostQuery} :: {project.Name} / {item.Title} (detach with Ctrl+] then d)");

            using var raw = ConsoleRawMode.Enter();
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var outputTask = PumpRemoteOutputAsync(terminal, sessionCts.Token);
            var resizeTask = WatchResizeAsync(terminal, cols, rows, sessionCts.Token);
            var inputTask = PumpLocalInputAsync(terminal, sessionCts);

            await Task.WhenAny(outputTask, inputTask).ConfigureAwait(false);
            await sessionCts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(outputTask, resizeTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            return CliExitCodes.Success;
        }
        finally
        {
            await ctx.ClientConnections.DisconnectAllAsync().ConfigureAwait(false);
        }
    }

    public static async Task<int> RunExecAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length < 2)
        {
            ctx.Output.Error("Usage: octopus exec <host-name-or-id> -- <command...>");
            return CliExitCodes.Usage;
        }

        var hostQuery = args[0];
        var sepIndex = Array.IndexOf(args, "--", 1);
        var cmdArgs = sepIndex >= 0 ? args[(sepIndex + 1)..] : args[1..];
        if (cmdArgs.Length == 0)
        {
            ctx.Output.Error("Missing command to execute.");
            return CliExitCodes.Usage;
        }

        var client = await ConnectToHostAsync(ctx, hostQuery, ct).ConfigureAwait(false);
        if (client is null) return CliExitCodes.Error;

        try
        {
            var projects = await client.ListProjectsAsync(ct).ConfigureAwait(false);
            if (projects.Count == 0)
            {
                ctx.Output.Error("Remote host has no projects.");
                return CliExitCodes.Error;
            }

            var item = await client.CreateItemAsync(new CreateItemMessage { ProjectId = projects[0].Id, Kind = ItemKinds.Terminal, Title = "cli-exec" }, ct).ConfigureAwait(false);
            try
            {
                var factory = client.OpenTerminal(item.Id);
                await using var terminal = factory.Start(new LaunchSpec("", [], null, new Dictionary<string, string>()), 120, 36);
                var commandLine = string.Join(' ', cmdArgs.Select(QuotePosixArg)) + "; exit\n";

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var stdout = Console.OpenStandardOutput();
                var sent = false;

                await foreach (var chunk in terminal.ReadOutputAsync(cts.Token).ConfigureAwait(false))
                {
                    if (!sent)
                    {
                        sent = true;
                        await terminal.WriteAsync(Encoding.UTF8.GetBytes(commandLine), cts.Token).ConfigureAwait(false);
                    }
                    if (!chunk.IsEmpty)
                    {
                        await stdout.WriteAsync(chunk, cts.Token).ConfigureAwait(false);
                        await stdout.FlushAsync(cts.Token).ConfigureAwait(false);
                    }
                }

                return CliExitCodes.Success;
            }
            finally
            {
                try { await client.RemoveItemAsync(item.Id, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            await ctx.ClientConnections.DisconnectAllAsync().ConfigureAwait(false);
        }
    }

    private static async Task<RemoteHostClient?> ConnectToHostAsync(CliContext ctx, string query, CancellationToken ct)
    {
        await ctx.Relay.LoadAsync().ConfigureAwait(false);
        var connections = ctx.ClientConnections;

        // 1. Check already paired hosts
        var paired = connections.Hosts.Peers.FirstOrDefault(h =>
            string.Equals(h.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(h.Name, query, StringComparison.OrdinalIgnoreCase));
        if (paired is not null)
        {
            return await connections.ConnectAsync(paired.Id).WaitAsync(ct).ConfigureAwait(false);
        }

        // 2. Look up among signed-in account devices (including cloud machines)
        var endpoint = await ctx.Relay.GetAsync(cancellationToken: ct).ConfigureAwait(false);
        if (endpoint is null)
        {
            ctx.Output.Error($"Host '{query}' is not paired and you are not signed in.");
            return null;
        }

        var devices = await RelayAccountClient.ListDevicesAsync(endpoint, ct).ConfigureAwait(false);
        var match = devices.FirstOrDefault(d =>
            string.Equals(d.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.Name, query, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            ctx.Output.Error($"Host not found: {query}");
            return null;
        }

        if (string.Equals(match.Kind, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            return await connections.ConnectCloudAsync(match.Id, ct).ConfigureAwait(false);
        }

        // 3. Prompt for 8-character access password (design/16)
        if (Console.IsInputRedirected)
        {
            ctx.Output.Error($"Host '{match.Name}' requires its 8-character access password in an interactive terminal.");
            return null;
        }

        Console.Error.Write($"Access password for {match.Name}: ");
        var password = ReadSecretLine();
        if (string.IsNullOrWhiteSpace(password))
        {
            ctx.Output.Error("Access password cancelled.");
            return null;
        }

        await connections.AccessWithPasswordAsync(match.Id, password, ct).ConfigureAwait(false);
        return await connections.ConnectAsync(match.Id).WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task PumpRemoteOutputAsync(ITerminalConnection terminal, CancellationToken ct)
    {
        var stdout = Console.OpenStandardOutput();
        await foreach (var chunk in terminal.ReadOutputAsync(ct).ConfigureAwait(false))
        {
            if (chunk.IsEmpty)
            {
                if (terminal is ITerminalMirrorConnection mirror)
                {
                    _ = mirror.TakeEvent();
                }
                continue;
            }
            await stdout.WriteAsync(chunk, ct).ConfigureAwait(false);
            await stdout.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task PumpLocalInputAsync(ITerminalConnection terminal, CancellationTokenSource cts)
    {
        var stdin = Console.OpenStandardInput();
        var buffer = new byte[1024];
        var sawEscape = false;

        while (!cts.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await stdin.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (read <= 0) break;

            // Escape sequence: Ctrl+] (0x1D) followed by 'd' detaches cleanly without killing the remote session.
            if (read == 1 && buffer[0] == 0x1D)
            {
                sawEscape = true;
                continue;
            }
            if (sawEscape)
            {
                sawEscape = false;
                if (read == 1 && buffer[0] is (byte)'d' or (byte)'D')
                {
                    await cts.CancelAsync().ConfigureAwait(false);
                    break;
                }
                await terminal.WriteAsync(new byte[] { 0x1D }, cts.Token).ConfigureAwait(false);
            }

            await terminal.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
        }
    }

    private static async Task WatchResizeAsync(ITerminalConnection terminal, int initialCols, int initialRows, CancellationToken ct)
    {
        var lastCols = initialCols;
        var lastRows = initialRows;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            var (cols, rows) = ConsoleRawMode.GetWindowSize();
            if (cols != lastCols || rows != lastRows)
            {
                lastCols = cols;
                lastRows = rows;
                try { await terminal.ResizeAsync(cols, rows, 0, 0).ConfigureAwait(false); } catch { }
            }
        }
    }

    private static async Task<CloudMachineInfo?> ResolveCloudMachineAsync(RelayEndpoint endpoint, string? query, CancellationToken ct)
    {
        var list = await RelayCloudClient.ListMachinesAsync(endpoint, ct).ConfigureAwait(false);
        if (list is null || list.Machines.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(query)) return list.Machines[0];
        return list.Machines.FirstOrDefault(m =>
            string.Equals(m.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Name, query, StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadSecretLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return sb.ToString();
            }
            if (key.Key == ConsoleKey.Backspace && sb.Length > 0)
            {
                sb.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
            }
        }
    }

    private static string QuotePosixArg(string arg) =>
        "'" + arg.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
