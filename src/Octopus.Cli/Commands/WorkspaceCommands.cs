using Octopus.Core.Projects;

namespace Octopus.Cli.Commands;

internal static class WorkspaceCommands
{
    public static async Task<int> RunProjectsAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var doc = await ctx.Projects.LoadAsync(ct).ConfigureAwait(false);

        switch (sub)
        {
            case "list":
            {
                var list = doc.Projects
                    .Select(static p => new ProjectOutput(p.Id, p.Name, p.Path, p.Items.Count))
                    .ToArray();

                if (ctx.Output.IsJson)
                {
                    ctx.Output.WriteJson(list, CliJsonContext.Default.ProjectOutputArray);
                }
                else if (list.Length == 0)
                {
                    ctx.Output.Info("No projects registered. Add one with 'octopus projects add <path>'.");
                }
                else
                {
                    ctx.Output.WriteTable(
                        ["ID", "NAME", "ITEMS", "PATH"],
                        [.. list.Select(static p => new[] { p.Id, p.Name, p.ItemCount.ToString(), p.Path })]);
                }
                return CliExitCodes.Success;
            }

            case "add":
            {
                var path = args.Length > 1 ? Path.GetFullPath(args[1]) : Directory.GetCurrentDirectory();
                if (!Directory.Exists(path))
                {
                    ctx.Output.Error($"Directory does not exist: {path}");
                    return CliExitCodes.Error;
                }

                var projects = doc.Projects.ToList();
                var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var existing = projects.FirstOrDefault(p => string.Equals(Path.GetFullPath(p.Path), path, comparison));
                if (existing is null)
                {
                    var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrWhiteSpace(name)) name = path;
                    existing = new Project
                    {
                        Id = Guid.NewGuid().ToString("N")[..12],
                        Name = name,
                        Path = path,
                        Items = [],
                    };
                    projects.Add(existing);
                    doc.Projects = projects;
                    await ctx.Projects.SaveAsync(doc, ct).ConfigureAwait(false);
                }

                if (ctx.Output.IsJson)
                {
                    ctx.Output.WriteJson(new ProjectOutput(existing.Id, existing.Name, existing.Path, existing.Items.Count), CliJsonContext.Default.ProjectOutput);
                }
                else
                {
                    ctx.Output.Ok($"Registered project '{existing.Name}' ({existing.Id}) -> {existing.Path}");
                }
                return CliExitCodes.Success;
            }

            case "remove":
            {
                if (args.Length < 2)
                {
                    ctx.Output.Error("Usage: octopus projects remove <id-or-name>");
                    return CliExitCodes.Usage;
                }
                var query = args[1];
                var projects = doc.Projects.ToList();
                var removed = projects.RemoveAll(p =>
                    string.Equals(p.Id, query, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Name, query, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                {
                    ctx.Output.Error($"Project not found: {query}");
                    return CliExitCodes.Error;
                }
                doc.Projects = projects;
                await ctx.Projects.SaveAsync(doc, ct).ConfigureAwait(false);
                if (ctx.Output.IsJson)
                {
                    ctx.Output.WriteJson(new SimpleOkOutput(true, $"Removed project {query}."), CliJsonContext.Default.SimpleOkOutput);
                }
                else
                {
                    ctx.Output.Ok($"Removed project '{query}'.");
                }
                return CliExitCodes.Success;
            }

            default:
                ctx.Output.Error($"Unknown projects subcommand: {sub} (expected list|add|remove)");
                return CliExitCodes.Usage;
        }
    }

    public static async Task<int> RunAgentsAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var sub = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant() : "list";
        if (sub != "list")
        {
            ctx.Output.Error($"Unknown agents subcommand: {sub} (expected list)");
            return CliExitCodes.Usage;
        }

        var showAll = args.Contains("--all");
        var scanResult = await ctx.AgentScanner.ScanAsync(ct).ConfigureAwait(false);
        var installedMap = scanResult.Installations
            .GroupBy(static i => i.AgentId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        var entries = ctx.AgentCatalog.Definitions
            .Select(def =>
            {
                var found = installedMap.TryGetValue(def.Id, out var inst);
                return new AgentOutput(def.Id, def.Name, found, inst?.Path, inst?.Version);
            })
            .Where(a => showAll || a.Installed)
            .OrderByDescending(static a => a.Installed)
            .ThenBy(static a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(entries, CliJsonContext.Default.AgentOutputArray);
        }
        else if (entries.Length == 0)
        {
            ctx.Output.Info("No installed coding agents detected on PATH. Pass --all to see supported agents.");
        }
        else
        {
            ctx.Output.WriteTable(
                ["ID", "NAME", "INSTALLED", "PATH"],
                [.. entries.Select(static a => new[] { a.Id, a.Name, a.Installed ? "yes" : "no", a.ExecutablePath ?? "-" })]);
        }

        return CliExitCodes.Success;
    }
}
