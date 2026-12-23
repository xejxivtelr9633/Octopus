namespace Octopus.Cli;

/// <summary>Standard CLI process exit codes (design/cli/01 §3.1).</summary>
internal static class CliExitCodes
{
    public const int Success = 0;
    public const int Error = 1;
    public const int Usage = 2;
    /// <summary>Data directory lock is held by another instance (signals systemd/launchd not to spin-restart).</summary>
    public const int LockHeld = 64;
}

/// <summary>Global flags parsed once before dispatching to a subcommand.</summary>
internal sealed record CliGlobalOptions(
    bool Json,
    bool Quiet,
    string? DataDirectory,
    string? ServerUrl,
    string[] CommandArgs)
{
    public static bool TryParse(string[] args, out CliGlobalOptions options, out string? error)
    {
        var json = false;
        var quiet = false;
        var dataDir = Environment.GetEnvironmentVariable("OCTOPUS_DATA_DIR");
        var serverUrl = Environment.GetEnvironmentVariable("OCTOPUS_SERVER_URL");
        var rest = new List<string>(args.Length);
        var passthrough = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (passthrough)
            {
                rest.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                passthrough = true;
                rest.Add(arg);
                continue;
            }

            if (arg == "--json")
            {
                json = true;
                continue;
            }

            if (arg is "-q" or "--quiet")
            {
                quiet = true;
                continue;
            }

            if (arg == "--data-dir")
            {
                if (i + 1 >= args.Length)
                {
                    options = default!;
                    error = "--data-dir requires a directory path.";
                    return false;
                }
                dataDir = args[++i];
                continue;
            }

            if (arg.StartsWith("--data-dir=", StringComparison.Ordinal))
            {
                dataDir = arg["--data-dir=".Length..];
                continue;
            }

            if (arg == "--server")
            {
                if (i + 1 >= args.Length)
                {
                    options = default!;
                    error = "--server requires a URL.";
                    return false;
                }
                serverUrl = args[++i];
                continue;
            }

            if (arg.StartsWith("--server=", StringComparison.Ordinal))
            {
                serverUrl = arg["--server=".Length..];
                continue;
            }

            rest.Add(arg);
        }

        options = new CliGlobalOptions(
            json,
            quiet,
            string.IsNullOrWhiteSpace(dataDir) ? null : dataDir.Trim(),
            string.IsNullOrWhiteSpace(serverUrl) ? null : serverUrl.Trim(),
            [.. rest]);
        error = null;
        return true;
    }
}
