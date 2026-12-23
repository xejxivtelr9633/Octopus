using System.Diagnostics;
using System.Text;
using Octopus.Platform;

namespace Octopus.Cli.Service;

/// <summary>
/// Manages the user-level background daemon service across all three desktop/server OSes (design/cli/01 §3.3):
/// <list type="bullet">
///   <item>Linux: systemd user unit (<c>~/.config/systemd/user/octopus.service</c>)</item>
///   <item>macOS: LaunchAgent (<c>~/Library/LaunchAgents/si.octoterm.octopus.plist</c>)</item>
///   <item>Windows: user Scheduled Task launched silently via <c>powershell.exe -WindowStyle Hidden</c></item>
/// </list>
/// </summary>
internal static class ServiceManager
{
    public const string LinuxUnitName = "octopus.service";
    public const string MacLabel = "si.octoterm.octopus";
    public const string WindowsTaskName = "Octopus CLI Daemon";

    public static string ExecutablePath =>
        Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve current octopus executable path.");

    public static string BuildLinuxUnitContent(string executablePath, string? dataDirectory = null)
    {
        var args = string.IsNullOrWhiteSpace(dataDirectory)
            ? "daemon run"
            : $"--data-dir \"{EscapeDoubleQuoted(dataDirectory)}\" daemon run";

        return $"""
            [Unit]
            Description=Octopus CLI Daemon
            After=network-online.target

            [Service]
            ExecStart="{EscapeDoubleQuoted(executablePath)}" {args}
            Restart=on-failure
            RestartSec=5
            RestartPreventExitStatus={CliExitCodes.LockHeld}
            KillMode=mixed
            TimeoutStopSec=15

            [Install]
            WantedBy=default.target
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public static string BuildMacPlistContent(string executablePath, string logDir, string? dataDirectory = null)
    {
        var programArgs = new StringBuilder();
        programArgs.AppendLine($"        <string>{EscapeXml(executablePath)}</string>");
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            programArgs.AppendLine("        <string>--data-dir</string>");
            programArgs.AppendLine($"        <string>{EscapeXml(dataDirectory)}</string>");
        }
        programArgs.AppendLine("        <string>daemon</string>");
        programArgs.Append("        <string>run</string>");

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>{MacLabel}</string>
                <key>ProgramArguments</key>
                <array>
            {programArgs}
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <dict>
                    <key>SuccessfulExit</key>
                    <false/>
                </dict>
                <key>ThrottleInterval</key>
                <integer>10</integer>
                <key>StandardOutPath</key>
                <string>{EscapeXml(Path.Combine(logDir, "octopus-daemon.out.log"))}</string>
                <key>StandardErrorPath</key>
                <string>{EscapeXml(Path.Combine(logDir, "octopus-daemon.err.log"))}</string>
            </dict>
            </plist>
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public static string BuildWindowsTaskArguments(string executablePath, string? dataDirectory = null)
    {
        var singleQuotedExe = executablePath.Replace("'", "''", StringComparison.Ordinal);
        var command = string.IsNullOrWhiteSpace(dataDirectory)
            ? $"& '{singleQuotedExe}' daemon run"
            : $"& '{singleQuotedExe}' --data-dir '{dataDirectory.Replace("'", "''", StringComparison.Ordinal)}' daemon run";
        return $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{command}\"";
    }

    public static async Task<(bool Ok, string Message)> InstallAsync(string? dataDirectory, CancellationToken cancellationToken)
    {
        var exe = ExecutablePath;
        if (OperatingSystem.IsLinux()) return await InstallLinuxAsync(exe, dataDirectory, cancellationToken).ConfigureAwait(false);
        if (OperatingSystem.IsMacOS()) return await InstallMacAsync(exe, dataDirectory, cancellationToken).ConfigureAwait(false);
        if (OperatingSystem.IsWindows()) return await InstallWindowsAsync(exe, dataDirectory, cancellationToken).ConfigureAwait(false);
        return (false, "Unsupported platform for background service installation.");
    }

    public static async Task<(bool Ok, string Message)> UninstallAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux()) return await UninstallLinuxAsync(cancellationToken).ConfigureAwait(false);
        if (OperatingSystem.IsMacOS()) return await UninstallMacAsync(cancellationToken).ConfigureAwait(false);
        if (OperatingSystem.IsWindows()) return await UninstallWindowsAsync(cancellationToken).ConfigureAwait(false);
        return (false, "Unsupported platform.");
    }

    public static async Task<(bool Ok, string Message)> StartAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
        {
            var r = await RunAsync("systemctl", ["--user", "start", LinuxUnitName], cancellationToken).ConfigureAwait(false);
            return (r.ExitCode == 0, r.ExitCode == 0 ? "Started systemd user service octopus.service." : r.CombinedError);
        }
        if (OperatingSystem.IsMacOS())
        {
            var uid = await GetUnixUidAsync(cancellationToken).ConfigureAwait(false);
            var plist = MacPlistPath();
            var r = await RunAsync("launchctl", ["kickstart", "-k", $"gui/{uid}/{MacLabel}"], cancellationToken).ConfigureAwait(false);
            if (r.ExitCode != 0 && File.Exists(plist))
            {
                r = await RunAsync("launchctl", ["bootstrap", $"gui/{uid}", plist], cancellationToken).ConfigureAwait(false);
            }
            return (r.ExitCode == 0, r.ExitCode == 0 ? $"Started LaunchAgent {MacLabel}." : r.CombinedError);
        }
        if (OperatingSystem.IsWindows())
        {
            var r = await RunPowerShellAsync($"Start-ScheduledTask -TaskName '{WindowsTaskName}'", cancellationToken).ConfigureAwait(false);
            return (r.ExitCode == 0, r.ExitCode == 0 ? $"Started scheduled task '{WindowsTaskName}'." : r.CombinedError);
        }
        return (false, "Unsupported platform.");
    }

    public static async Task<(bool Ok, string Message)> StopAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
        {
            var r = await RunAsync("systemctl", ["--user", "stop", LinuxUnitName], cancellationToken).ConfigureAwait(false);
            return (r.ExitCode == 0, r.ExitCode == 0 ? "Stopped octopus.service." : r.CombinedError);
        }
        if (OperatingSystem.IsMacOS())
        {
            var uid = await GetUnixUidAsync(cancellationToken).ConfigureAwait(false);
            var r = await RunAsync("launchctl", ["bootout", $"gui/{uid}/{MacLabel}"], cancellationToken).ConfigureAwait(false);
            return (r.ExitCode == 0, r.ExitCode == 0 ? $"Stopped LaunchAgent {MacLabel}." : r.CombinedError);
        }
        if (OperatingSystem.IsWindows())
        {
            var r = await RunPowerShellAsync($"Stop-ScheduledTask -TaskName '{WindowsTaskName}'", cancellationToken).ConfigureAwait(false);
            return (r.ExitCode == 0, r.ExitCode == 0 ? $"Stopped scheduled task '{WindowsTaskName}'." : r.CombinedError);
        }
        return (false, "Unsupported platform.");
    }

    public static async Task<(bool Ok, string Message)> RestartAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
        {
            var r = await RunAsync("systemctl", ["--user", "restart", LinuxUnitName], cancellationToken).ConfigureAwait(false);
            return (r.ExitCode == 0, r.ExitCode == 0 ? "Restarted octopus.service." : r.CombinedError);
        }
        await StopAsync(cancellationToken).ConfigureAwait(false);
        return await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ServiceStatusOutput> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
        {
            var unitPath = LinuxUnitPath();
            var installed = File.Exists(unitPath);
            var active = await RunAsync("systemctl", ["--user", "is-active", LinuxUnitName], cancellationToken).ConfigureAwait(false);
            var running = active.ExitCode == 0 && active.StdOut.Trim() == "active";
            return new ServiceStatusOutput("linux", LinuxUnitName, Supported: true, installed, running, running ? "active" : (installed ? active.StdOut.Trim() : "not installed"));
        }
        if (OperatingSystem.IsMacOS())
        {
            var plist = MacPlistPath();
            var installed = File.Exists(plist);
            var uid = await GetUnixUidAsync(cancellationToken).ConfigureAwait(false);
            var print = await RunAsync("launchctl", ["print", $"gui/{uid}/{MacLabel}"], cancellationToken).ConfigureAwait(false);
            var running = print.ExitCode == 0 && print.StdOut.Contains("state = running", StringComparison.OrdinalIgnoreCase);
            return new ServiceStatusOutput("macos", MacLabel, Supported: true, installed, running, running ? "running" : (installed ? "loaded/stopped" : "not installed"));
        }
        if (OperatingSystem.IsWindows())
        {
            var check = await RunPowerShellAsync(
                $"$t = Get-ScheduledTask -TaskName '{WindowsTaskName}' -ErrorAction SilentlyContinue; if ($null -eq $t) {{ 'NOT_INSTALLED' }} else {{ $t.State.ToString() }}",
                cancellationToken).ConfigureAwait(false);
            var state = check.StdOut.Trim();
            var installed = check.ExitCode == 0 && state.Length > 0 && !string.Equals(state, "NOT_INSTALLED", StringComparison.OrdinalIgnoreCase);
            var running = string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase);
            return new ServiceStatusOutput("windows", WindowsTaskName, Supported: true, installed, running, installed ? state : "not installed");
        }
        return new ServiceStatusOutput("unknown", "octopus", Supported: false, Installed: false, Running: false, "unsupported");
    }

    private static async Task<(bool Ok, string Message)> InstallLinuxAsync(string exe, string? dataDir, CancellationToken ct)
    {
        var check = await RunAsync("systemctl", ["--user", "--version"], ct).ConfigureAwait(false);
        if (check.ExitCode != 0)
        {
            return (false, "systemd user services are unavailable in this environment (container or non-systemd init). Run 'nohup octopus daemon run &' instead.");
        }

        var unitPath = LinuxUnitPath();
        Directory.CreateDirectory(Path.GetDirectoryName(unitPath)!);
        await File.WriteAllTextAsync(unitPath, BuildLinuxUnitContent(exe, dataDir), new UTF8Encoding(false), ct).ConfigureAwait(false);

        var reload = await RunAsync("systemctl", ["--user", "daemon-reload"], ct).ConfigureAwait(false);
        if (reload.ExitCode != 0) return (false, reload.CombinedError);

        var enable = await RunAsync("systemctl", ["--user", "enable", "--now", LinuxUnitName], ct).ConfigureAwait(false);
        if (enable.ExitCode != 0) return (false, enable.CombinedError);

        // Best-effort enable-linger so daemon survives logout on headless Linux servers; never invoke sudo.
        var lingerNote = "";
        var user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user))
        {
            var linger = await RunAsync("loginctl", ["enable-linger", user], ct).ConfigureAwait(false);
            if (linger.ExitCode != 0)
            {
                lingerNote = $" Tip: to keep running after SSH logout, run: sudo loginctl enable-linger {user}";
            }
        }

        return (true, $"Installed and started systemd user service at {unitPath}.{lingerNote}");
    }

    private static async Task<(bool Ok, string Message)> UninstallLinuxAsync(CancellationToken ct)
    {
        _ = await RunAsync("systemctl", ["--user", "disable", "--now", LinuxUnitName], ct).ConfigureAwait(false);
        var unitPath = LinuxUnitPath();
        if (File.Exists(unitPath)) File.Delete(unitPath);
        _ = await RunAsync("systemctl", ["--user", "daemon-reload"], ct).ConfigureAwait(false);
        return (true, "Uninstalled systemd user service octopus.service.");
    }

    private static async Task<(bool Ok, string Message)> InstallMacAsync(string exe, string? dataDir, CancellationToken ct)
    {
        var plistPath = MacPlistPath();
        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "Octopus");
        Directory.CreateDirectory(Path.GetDirectoryName(plistPath)!);
        Directory.CreateDirectory(logDir);

        await File.WriteAllTextAsync(plistPath, BuildMacPlistContent(exe, logDir, dataDir), new UTF8Encoding(false), ct).ConfigureAwait(false);

        var uid = await GetUnixUidAsync(ct).ConfigureAwait(false);
        _ = await RunAsync("launchctl", ["bootout", $"gui/{uid}/{MacLabel}"], ct).ConfigureAwait(false);
        var boot = await RunAsync("launchctl", ["bootstrap", $"gui/{uid}", plistPath], ct).ConfigureAwait(false);
        if (boot.ExitCode != 0)
        {
            return (false, $"Wrote {plistPath}, but launchctl bootstrap failed: {boot.CombinedError}");
        }
        return (true, $"Installed and started LaunchAgent {MacLabel} ({plistPath}).");
    }

    private static async Task<(bool Ok, string Message)> UninstallMacAsync(CancellationToken ct)
    {
        var uid = await GetUnixUidAsync(ct).ConfigureAwait(false);
        _ = await RunAsync("launchctl", ["bootout", $"gui/{uid}/{MacLabel}"], ct).ConfigureAwait(false);
        var plistPath = MacPlistPath();
        if (File.Exists(plistPath)) File.Delete(plistPath);
        return (true, $"Uninstalled LaunchAgent {MacLabel}.");
    }

    private static async Task<(bool Ok, string Message)> InstallWindowsAsync(string exe, string? dataDir, CancellationToken ct)
    {
        var psArgs = BuildWindowsTaskArguments(exe, dataDir).Replace("'", "''", StringComparison.Ordinal);
        var script = $$"""
            $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '{{psArgs}}'
            $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
            $settings = New-ScheduledTaskSettingsSet -RestartCount 5 -RestartInterval (New-TimeSpan -Minutes 1) `
                -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                -ExecutionTimeLimit ([TimeSpan]::Zero)
            $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited
            Register-ScheduledTask -TaskName '{{WindowsTaskName}}' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
            Start-ScheduledTask -TaskName '{{WindowsTaskName}}'
            """;

        var result = await RunPowerShellAsync(script, ct).ConfigureAwait(false);
        return result.ExitCode == 0
            ? (true, $"Installed and started Windows Scheduled Task '{WindowsTaskName}' (hidden PowerShell launcher).")
            : (false, result.CombinedError);
    }

    private static async Task<(bool Ok, string Message)> UninstallWindowsAsync(CancellationToken ct)
    {
        var script = $"""
            Stop-ScheduledTask -TaskName '{WindowsTaskName}' -ErrorAction SilentlyContinue
            Unregister-ScheduledTask -TaskName '{WindowsTaskName}' -Confirm:$false -ErrorAction SilentlyContinue
            """;
        var result = await RunPowerShellAsync(script, ct).ConfigureAwait(false);
        return (result.ExitCode == 0, result.ExitCode == 0 ? $"Uninstalled Windows Scheduled Task '{WindowsTaskName}'." : result.CombinedError);
    }

    private static string LinuxUnitPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user", LinuxUnitName);

    private static string MacPlistPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", $"{MacLabel}.plist");

    private static async Task<string> GetUnixUidAsync(CancellationToken ct)
    {
        var res = await RunAsync("id", ["-u"], ct).ConfigureAwait(false);
        return res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut) ? res.StdOut.Trim() : "501";
    }

    private static Task<ProcResult> RunPowerShellAsync(string script, CancellationToken ct) =>
        RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command", script], ct);

    private static async Task<ProcResult> RunAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return new ProcResult(-1, "", $"Failed to start {fileName}");
            using var procStreams = new ProcessStreamLease(proc);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return new ProcResult(proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            return new ProcResult(-1, "", ex.Message);
        }
    }

    private static string EscapeDoubleQuoted(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private readonly record struct ProcResult(int ExitCode, string StdOut, string StdErr)
    {
        public string CombinedError => string.IsNullOrWhiteSpace(StdErr) ? StdOut.Trim() : StdErr.Trim();
    }
}
