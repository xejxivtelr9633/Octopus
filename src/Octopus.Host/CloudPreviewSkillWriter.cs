using Octopus.App.Remote;
using Octopus.Remote.Relay;

namespace Octopus.Host;

/// <summary>
/// Renders the <c>octopus-preview</c> system skill into the agent skill directories of the cloud machine's home
/// (<c>~/.agents/skills</c>, <c>~/.claude/skills</c>, <c>~/.codex/skills</c>, <c>~/.cursor/skills</c>) on every boot
/// (design/cloud/01 §6.2.4). Values come from <c>GET /v1/cloud/machines/{id}</c> rather than container env, so a
/// preview domain change reaches hibernated machines on their next wake without recreating them. Overwrites what it
/// wrote before; when the server has no preview domain configured it removes its stale copies instead. Never throws
/// and never blocks host startup.
/// </summary>
internal static class CloudPreviewSkillWriter
{
    private const string SkillName = "octopus-preview";

    private static readonly string[] TargetRoots = [".agents", ".claude", ".codex", ".cursor"];

    public static async Task WriteWithRetryAsync(RelayAccess relay, string? machineId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(machineId))
        {
            return;
        }

        var delay = TimeSpan.FromSeconds(2);
        for (var attempt = 1; attempt <= 6 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                var endpoint = await relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (endpoint is null)
                {
                    return; // Not signed in (any more): nothing to fetch with, nothing to write.
                }

                var machine = await RelayAccountClient.GetCloudMachineAsync(endpoint, machineId, cancellationToken).ConfigureAwait(false);
                Write(machine?.Preview);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is RelayException or IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[octopus-host] preview skill write attempt {attempt} failed: {ex.Message}");
                if (attempt < 6)
                {
                    try
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
                }
            }
        }
    }

    private static void Write(RelayCloudMachinePreview? preview)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = "/home/octo";
        }

        var template = preview?.OriginTemplate;
        var valid = !string.IsNullOrWhiteSpace(template) && template.Contains("{port}", StringComparison.Ordinal);

        foreach (var root in TargetRoots)
        {
            var dir = Path.Combine(home, root, "skills", SkillName);
            try
            {
                if (!valid)
                {
                    RemoveStale(dir);
                    continue;
                }

                Directory.CreateDirectory(dir);
                WriteAtomic(Path.Combine(dir, "SKILL.md"), Render(template!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[octopus-host] preview skill write to {dir} failed: {ex.Message}");
            }
        }

        if (valid)
        {
            Console.WriteLine($"[octopus-host] preview skill installed ({template})");
        }
    }

    private static void RemoveStale(string dir)
    {
        var skillFile = Path.Combine(dir, "SKILL.md");
        if (File.Exists(skillFile))
        {
            File.Delete(skillFile);
        }

        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
        {
            Directory.Delete(dir);
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, content);
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    private static string Render(string template)
    {
        // template: https://{port}-<slug>.<domain> — {port} is the only placeholder.
        var generic = template.Replace("{port}", "<port>", StringComparison.Ordinal);
        var example = template.Replace("{port}", "8080", StringComparison.Ordinal);
        var bare = template.Replace("{port}-", "", StringComparison.Ordinal);
        var bareParagraph = string.Equals(bare, template, StringComparison.Ordinal)
            ? ""
            : $"\nThe short form `{bare}/` (no port prefix) reaches port 8080.\n";

        return $$"""
            ---
            name: octopus-preview
            description: Give the user a browser URL for any web service running in this Octopus Cloud machine. Use when you or the user start a dev server, web app or HTTP service here, or when the user asks how to open, access, preview or share it from a browser or phone.
            ---

            <!-- Regenerated by octopus-host on every boot — do not edit. -->

            # Octopus Cloud preview

            This machine is an Octopus Cloud sandbox. Any HTTP service running here is reachable in the machine owner's browser at:

                {{generic}}/

            Example — a server listening on port 8080:

                {{example}}/
            {{bareParagraph}}
            ## Rules

            1. **Always bind servers to `0.0.0.0`, never `127.0.0.1`.** Preview traffic enters this machine through its network interface; a server bound to loopback only is unreachable from the preview URL.
               - Vite: `npm run dev -- --host` (or `vite --host`)
               - Next.js: binds to all interfaces by default
               - Uvicorn / FastAPI: `uvicorn app:app --host 0.0.0.0`
               - Flask: `flask run --host 0.0.0.0`
               - Node / Express: pass `0.0.0.0` as the listen host, or omit the host argument
            2. After starting a server, always tell the user the full preview URL with the correct port substituted.
            3. WebSocket works — Vite/Next hot module reload works out of the box.
            4. The URL is private: only the owner's signed-in browser can open it. It is not a secret — print it freely. The first visit may redirect through the Octopus sign-in once; after that a cookie keeps the browser authorized for 12 hours.
            5. If the machine was hibernating, the first request can take about 10 seconds while it wakes up — tell the user to wait and refresh.
            6. Any port from 1 to 65535 can be previewed, and several ports can be previewed at the same time.

            ## Useful commands

            - List listening TCP ports: `ss -tln`
            """;
    }
}
