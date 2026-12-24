using System.Formats.Tar;
using System.IO.Compression;
using Octopus.Cli.Control;
using Octopus.Cli.Runtime;
using Octopus.Cli.Service;
using Octopus.Core.Updates;
using Octopus.Updates;

namespace Octopus.Cli.Commands;

internal static class MaintenanceCommands
{
    public static int RunVersion(CliContext ctx)
    {
        var info = new VersionOutput(
            CliBuildInfo.VersionString,
            CliBuildInfo.UpdateTarget,
            CliBuildInfo.OsName,
            CliBuildInfo.ArchName,
            ctx.Paths.DataDirectory,
            ctx.Relay.Url);

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(info, CliJsonContext.Default.VersionOutput);
        }
        else
        {
            Console.WriteLine($"octopus v{info.Version} ({info.Target})");
            ctx.Output.Info($"  Data directory: {info.DataDirectory}");
            ctx.Output.Info($"  Server:         {info.ServerUrl}");
        }
        return CliExitCodes.Success;
    }

    public static async Task<int> RunDoctorAsync(CliContext ctx, CancellationToken ct)
    {
        var checks = new List<DoctorCheckOutput>();

        var shell = ctx.Shells.GetDefaultShell();
        checks.Add(new DoctorCheckOutput("shell", File.Exists(shell.Path), $"{shell.Name} ({shell.Path})"));

        var env = await ctx.LoginEnvironment.GetAsync(ct).ConfigureAwait(false);
        var hasPath = env.TryGetValue("PATH", out var pathVal) && !string.IsNullOrWhiteSpace(pathVal);
        checks.Add(new DoctorCheckOutput("login-path", hasPath, hasPath ? $"{pathVal!.Split(Path.PathSeparator).Length} PATH entries" : "PATH empty"));

        var agents = await ctx.AgentScanner.ScanAsync(ct).ConfigureAwait(false);
        var installed = agents.Installations.Select(static a => a.AgentId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        checks.Add(new DoctorCheckOutput("agents", installed.Length > 0, installed.Length > 0 ? $"{installed.Length} found: {string.Join(", ", installed.Take(8))}" : "no coding agents found on PATH"));

        var lockPath = Path.Combine(ctx.Paths.DataDirectory, CliLockGuard.LockFileName);
        var holder = CliLockGuard.ReadHolderBestEffort(lockPath);
        var daemonResp = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("status"), TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        checks.Add(new DoctorCheckOutput(
            "daemon",
            daemonResp is { Ok: true },
            daemonResp is { Ok: true, Status: { } s }
                ? $"running (PID {s.Pid}, relay={s.RelayState})"
                : holder?.Pid is not null ? $"not running (last lock: {holder.Role} PID {holder.Pid})" : "not running"));

        var svc = await ServiceManager.GetStatusAsync(ct).ConfigureAwait(false);
        checks.Add(new DoctorCheckOutput("service", svc.Installed, $"{svc.ServiceName}: {svc.Detail}"));

        await ctx.Relay.LoadAsync().ConfigureAwait(false);
        var signedIn = await ctx.Relay.IsUsableAsync().ConfigureAwait(false);
        checks.Add(new DoctorCheckOutput("auth", signedIn, signedIn ? $"signed in ({ctx.Relay.Url})" : $"not signed in ({ctx.Relay.Url})"));

        var report = new DoctorOutput(
            checks.Where(static c => c.Name is "shell" or "login-path").All(static c => c.Ok),
            CliBuildInfo.VersionString,
            CliBuildInfo.UpdateTarget,
            ctx.Paths.DataDirectory,
            shell.Path,
            checks);

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(report, CliJsonContext.Default.DoctorOutput);
        }
        else
        {
            ctx.Output.Info($"Octopus CLI Doctor (v{report.Version} · {report.Target})");
            foreach (var c in checks)
            {
                if (c.Ok) ctx.Output.Ok($"{c.Name,-12} {c.Detail}");
                else ctx.Output.Warn($"{c.Name,-12} {c.Detail}");
            }
        }

        return CliExitCodes.Success;
    }

    public static async Task<int> RunUpdateAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        var applyNow = args.Contains("--now");
        var preview = args.Contains("--preview") || string.Equals(ctx.Settings.Current.Updates.Channel, "preview", StringComparison.OrdinalIgnoreCase);
        var channel = preview ? UpdateChannel.Preview : UpdateChannel.Stable;
        var target = CliBuildInfo.UpdateTarget;

        var offer = await ctx.UpdateFeed.FindAsync(CliBuildInfo.CurrentVersion, channel, target, ct).ConfigureAwait(false);
        var check = new UpdateCheckOutput(
            CliBuildInfo.VersionString,
            target,
            channel.ToString().ToLowerInvariant(),
            offer?.Asset is not null,
            offer?.Version.ToString(),
            offer?.Asset?.Name,
            offer?.Asset?.Size);

        if (!applyNow || !check.UpdateAvailable || offer?.Asset is null)
        {
            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(check, CliJsonContext.Default.UpdateCheckOutput);
            }
            else if (!check.UpdateAvailable)
            {
                ctx.Output.Ok($"Octopus CLI v{check.CurrentVersion} is up to date ({check.Channel}).");
            }
            else
            {
                ctx.Output.Info($"Update available: v{check.CurrentVersion} -> v{check.LatestVersion} ({check.AssetName})");
                ctx.Output.Info("Run 'octopus update --now' to download, verify SHA-256, and install.");
            }
            return CliExitCodes.Success;
        }

        var tempDir = Directory.CreateTempSubdirectory("octopus-cli-update-").FullName;
        try
        {
            var package = offer.Asset;
            ctx.Output.Info($"Downloading {package.Name}...");
            var extractDir = await DownloadAndExtractAsync(
                ctx.UpdateDownloader,
                package,
                tempDir,
                () => ctx.Output.Ok($"Verified ECDSA signature and SHA-256 for v{offer.Version}."),
                ct).ConfigureAwait(false);

            var exeName = OperatingSystem.IsWindows() ? "octopus.exe" : "octopus";
            var foundExe = Directory.EnumerateFiles(extractDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
            if (foundExe is null)
            {
                ctx.Output.Error($"Downloaded archive did not contain {exeName}.");
                return CliExitCodes.Error;
            }

            var currentExe = ServiceManager.ExecutablePath;
            var wasRunning = (await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("status"), TimeSpan.FromSeconds(1), ct).ConfigureAwait(false)) is { Ok: true };
            if (wasRunning)
            {
                _ = await ControlClient.TrySendAsync(ctx.Paths.DataDirectory, new ControlRequest("stop"), TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                await Task.Delay(400, ct).ConfigureAwait(false);
            }

            var backupPath = currentExe + ".prev";
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }
            File.Move(currentExe, backupPath, overwrite: true);
            File.Copy(foundExe, currentExe, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(currentExe,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            if (wasRunning)
            {
                _ = await ServiceManager.StartAsync(ct).ConfigureAwait(false);
            }

            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(new SimpleOkOutput(true, $"Updated to v{offer.Version}."), CliJsonContext.Default.SimpleOkOutput);
            }
            else
            {
                ctx.Output.Ok($"Updated Octopus CLI to v{offer.Version} (previous binary kept at {backupPath}).");
            }
            return CliExitCodes.Success;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>Downloads the package into <paramref name="tempDir"/>, unpacks it there and returns the folder with its files.</summary>
    internal static async Task<string> DownloadAndExtractAsync(
        UpdateDownloader downloader,
        UpdateAsset package,
        string tempDir,
        Action onVerified,
        CancellationToken ct)
    {
        // The downloader takes the folder and names the file itself (#490).
        var archivePath = await downloader.DownloadAsync(package, tempDir, progress: null, ct).ConfigureAwait(false);
        onVerified();
        var extractDir = Path.Combine(tempDir, "extract");
        Directory.CreateDirectory(extractDir);
        await ExtractArchiveAsync(archivePath, extractDir, ct).ConfigureAwait(false);
        return extractDir;
    }

    private static async Task ExtractArchiveAsync(string archivePath, string destination, CancellationToken ct)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, destination, overwriteFiles: true);
            return;
        }

        await using var file = File.OpenRead(archivePath);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, destination, overwriteFiles: true, ct).ConfigureAwait(false);
    }
}
