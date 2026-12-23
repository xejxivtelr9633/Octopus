using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Manifests;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary>
/// <c>octopus.process</c> (high risk, design/plugins/04-权限与文件系统.md §8):
/// <list type="bullet">
/// <item><c>process.run</c>: one-shot execution of manifest-listed PATH programs (<c>process.run</c>) or host-managed binaries (<c>process.binaries</c>), without a shell, with a time limit and capped output.</item>
/// <item><c>process.binaryStatus</c> / <c>process.ensureBinary</c> / <c>process.removeBinary</c>: host-managed download, mandatory SHA-256 verification, and lifecycle of <c>contributes.binaries</c>.</item>
/// <item><c>process.spawn</c> / <c>process.write</c> / <c>process.closeStdin</c> / <c>process.stop</c> / <c>process.list</c>: long-lived supervised child processes (<c>process.spawn</c>) with streaming stdout/stderr events, optional crash restart backoff, concurrency caps, and automatic process-tree cleanup when the plugin stops or crashes.</item>
/// </list>
/// </summary>
public sealed class ProcessModule : IPluginApiModule, IDisposable
{
    public const int MaxOutputBytes = 4 * 1024 * 1024;
    public const int MaxManagedProcessesPerPlugin = 4;
    public const int MaxStreamChunkChars = 32 * 1024;
    public const int MaxConsecutiveRestarts = 5;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    private static readonly HashSet<string> BlockedEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH", "DYLD_FRAMEWORK_PATH",
        "NODE_OPTIONS", "PYTHONPATH", "RUBYOPT", "PERL5OPT", "BASH_ENV", "ENV", "ZDOTDIR",
    };

    private readonly IExecutableLocator _locator;
    private readonly ILoginEnvironment _login;
    private readonly IPluginSystemService? _system;
    private readonly ManagedBinaryManager _binaries;
    private readonly bool _ownsBinaries;

    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new(StringComparer.Ordinal);
    private readonly Lock _slotGate = new();
    private readonly Dictionary<PluginHost, int> _slotsByPlugin = new(ReferenceEqualityComparer.Instance);
    private long _nextProcessId;

    private sealed class ManagedProcess(
        string id,
        PluginHost plugin,
        string label,
        bool isBinary,
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string restartPolicy,
        CancellationTokenSource cts)
    {
        public string Id { get; } = id;
        public PluginHost Plugin { get; } = plugin;
        public string Label { get; } = label;
        public bool IsBinary { get; } = isBinary;
        public string Executable { get; } = executable;
        public IReadOnlyList<string> Args { get; } = args;
        public string WorkingDirectory { get; } = workingDirectory;
        public IReadOnlyDictionary<string, string> Environment { get; } = environment;
        public string RestartPolicy { get; } = restartPolicy;
        public CancellationTokenSource Cts { get; } = cts;
        public SemaphoreSlim WriteGate { get; } = new(1, 1);
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public volatile Process? ActiveProcess;
        public volatile int CurrentPid;
        public volatile string State = "starting";
        public volatile int RestartCount;
        public volatile bool StopRequested;
    }

    public ProcessModule(
        IExecutableLocator locator,
        ILoginEnvironment login,
        IPluginSystemService? system = null,
        ManagedBinaryManager? binaries = null)
    {
        _locator = locator;
        _login = login;
        _system = system;
        if (binaries is not null)
        {
            _binaries = binaries;
            _ownsBinaries = false;
        }
        else
        {
            _binaries = new ManagedBinaryManager();
            _ownsBinaries = true;
        }
    }

    /// <summary>Decides whether the plugin may run a program in a directory; null allows only its own data/files/tmp directories.</summary>
    public Func<PluginHost, string, bool>? WorkingDirectoryCheck { get; set; }

    public void Dispose()
    {
        foreach (var (id, proc) in _processes)
        {
            if (_processes.TryRemove(id, out _))
            {
                TerminateManaged(proc);
            }
        }
        lock (_slotGate)
        {
            _slotsByPlugin.Clear();
        }
        if (_ownsBinaries) _binaries.Dispose();
    }

    public void Register(PluginApiRouter router)
    {
        router.Request("process.run", RunAsync);
        router.Request("process.binaryStatus", BinaryStatusAsync);
        router.Request("process.ensureBinary", EnsureBinaryAsync);
        router.Request("process.removeBinary", RemoveBinaryAsync);
        router.Request("process.spawn", SpawnAsync);
        router.Request("process.write", WriteAsync);
        router.Request("process.closeStdin", CloseStdinAsync);
        router.Request("process.stop", StopAsync);
        router.Request("process.list", ListAsync);
    }

    public void Reset(PluginHost plugin)
    {
        foreach (var (id, proc) in _processes)
        {
            if (ReferenceEquals(proc.Plugin, plugin) && _processes.TryRemove(id, out _))
            {
                TerminateManaged(proc);
                ReleaseSlot(plugin);
            }
        }
    }

    /// <summary>Snapshot of active managed processes across plugins (for UI observability).</summary>
    public IReadOnlyList<JsonObject> ListForPlugin(PluginHost plugin)
    {
        var list = new List<JsonObject>();
        foreach (var (_, proc) in _processes)
        {
            if (!ReferenceEquals(proc.Plugin, plugin)) continue;
            list.Add(DescribeProcess(proc));
        }
        return list;
    }

    // ---------------------------------------------------------------- managed binaries

    private Task<PluginReply> BinaryStatusAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var binaryId = call.RequiredString("id");
        return Task.FromResult(PluginReply.Of(_binaries.GetStatusJson(call.Plugin, binaryId)));
    }

    private async Task<PluginReply> EnsureBinaryAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var binaryId = call.RequiredString("id");
        var update = call.Bool("update");
        var result = await _binaries.EnsureInstalledAsync(call.Plugin, binaryId, update, cancellationToken).ConfigureAwait(false);
        return PluginReply.Of(result);
    }

    private Task<PluginReply> RemoveBinaryAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var binaryId = call.RequiredString("id");
        // Refuse removing a binary that currently has a running managed process from this plugin.
        foreach (var (_, proc) in _processes)
        {
            if (ReferenceEquals(proc.Plugin, call.Plugin) && proc.IsBinary && string.Equals(proc.Label, binaryId, StringComparison.Ordinal))
            {
                throw new PluginApiException("Conflict", $"Stop running managed processes for \"{binaryId}\" before removing it.");
            }
        }
        var removed = _binaries.Remove(call.Plugin, binaryId);
        return Task.FromResult(PluginReply.Of(new JsonObject { ["id"] = binaryId, ["removed"] = removed }));
    }

    // ---------------------------------------------------------------- one-shot run

    private async Task<PluginReply> RunAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var binaryId = call.String("binary");
        var command = call.String("command");
        if (string.IsNullOrWhiteSpace(binaryId) && string.IsNullOrWhiteSpace(command))
        {
            throw PluginApiException.Invalid("process.run requires either \"command\" or \"binary\".");
        }
        if (!string.IsNullOrWhiteSpace(binaryId) && !string.IsNullOrWhiteSpace(command))
        {
            throw PluginApiException.Invalid("Specify either \"command\" or \"binary\", not both.");
        }

        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(call.Long("timeoutMs") ?? (long)DefaultTimeout.TotalMilliseconds, 100, (long)MaxTimeout.TotalMilliseconds));
        var rawDevice = call.String("device");
        var deviceKey = string.IsNullOrWhiteSpace(rawDevice) ? DeviceKeys.Local : DeviceKeys.Normalize(rawDevice);

        if (!string.IsNullOrWhiteSpace(binaryId))
        {
            if (!string.Equals(deviceKey, DeviceKeys.Local, StringComparison.Ordinal))
            {
                throw PluginApiException.Unsupported("Running managed binaries on remote devices");
            }
            var executable = _binaries.ResolveInstalledExecutable(call.Plugin, binaryId);
            return await RunLocalExecutableAsync(call, binaryId, executable, timeout, cancellationToken).ConfigureAwait(false);
        }

        var grants = call.Plugin.Grants;
        grants.Require("process.run");
        if (command!.IndexOfAny(['/', '\\']) >= 0 || !grants.Details("process.run").Contains(command, StringComparer.Ordinal))
        {
            throw PluginApiException.Denied($"process.run:{command}", canRequest: false);
        }

        if (!string.Equals(deviceKey, DeviceKeys.Local, StringComparison.Ordinal))
        {
            return await RunRemoteDeviceAsync(call, deviceKey, command, timeout, cancellationToken).ConfigureAwait(false);
        }

        var environment = await _login.GetAsync(cancellationToken).ConfigureAwait(false);
        var pathExe = _locator.FindAll(command, environment.GetValueOrDefault("PATH")).FirstOrDefault()
            ?? throw new PluginApiException("NotFound", $"{command} is not installed (not on PATH).");
        return await RunLocalExecutableAsync(call, command, pathExe, timeout, cancellationToken, environment).ConfigureAwait(false);
    }

    private async Task<PluginReply> RunLocalExecutableAsync(
        PluginCall call,
        string label,
        string executable,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? loginEnv = null)
    {
        var cwd = ResolveWorkingDirectory(call.Plugin, call.String("cwd"));
        var env = await BuildEnvironmentAsync(call["env"] as JsonObject, loginEnv, cancellationToken).ConfigureAwait(false);
        var start = CreateStartInfo(executable, call.Strings("args"), cwd, env);

        var process = Process.Start(start) ?? throw new PluginApiException("Io", $"{label} did not start.");
        try
        {
            var stdout = ReadCappedAsync(process.StandardOutput.BaseStream);
            var stderr = ReadCappedAsync(process.StandardError.BaseStream);
            try
            {
                if (call.Text.Length > 0) await process.StandardInput.WriteAsync(call.Text.AsMemory(), cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (cancellationToken.IsCancellationRequested) throw;
                throw new PluginApiException("Timeout", $"{label} did not finish within {timeout.TotalSeconds:0} s.");
            }

            var exitCode = process.ExitCode;
            var stdoutText = await stdout.ConfigureAwait(false);
            var stderrText = await stderr.ConfigureAwait(false);
            return PluginReply.Of(new JsonObject
            {
                ["exitCode"] = exitCode,
                ["stdout"] = stdoutText,
                ["stderr"] = stderrText,
            });
        }
        finally
        {
            // Process.Dispose alone leaves the redirected stdout/stderr pipe handles open: one leaked pair per plugin command.
            ProcessDisposal.Dispose(process);
        }
    }

    // ---------------------------------------------------------------- managed spawn

    private async Task<PluginReply> SpawnAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var grants = call.Plugin.Grants;
        grants.Require("process.spawn");

        var binaryId = call.String("binary");
        var command = call.String("command");
        if (string.IsNullOrWhiteSpace(binaryId) == string.IsNullOrWhiteSpace(command))
        {
            throw PluginApiException.Invalid("process.spawn requires exactly one of \"command\" or \"binary\".");
        }

        var label = !string.IsNullOrWhiteSpace(binaryId) ? binaryId! : command!;
        if (label.IndexOfAny(['/', '\\']) >= 0 || !grants.Details("process.spawn").Contains(label, StringComparer.Ordinal))
        {
            throw PluginApiException.Denied($"process.spawn:{label}", canRequest: false);
        }

        var restart = (call.String("restart") ?? "never").Trim().ToLowerInvariant();
        if (restart is not ("never" or "on-failure"))
        {
            throw PluginApiException.Invalid($"Unsupported restart policy \"{restart}\"; expected \"never\" or \"on-failure\".");
        }

        var cwd = ResolveWorkingDirectory(call.Plugin, call.String("cwd"));
        var loginEnv = await _login.GetAsync(cancellationToken).ConfigureAwait(false);
        string executable;
        bool isBinary;
        if (!string.IsNullOrWhiteSpace(binaryId))
        {
            executable = _binaries.ResolveInstalledExecutable(call.Plugin, binaryId);
            isBinary = true;
        }
        else
        {
            executable = _locator.FindAll(command!, loginEnv.GetValueOrDefault("PATH")).FirstOrDefault()
                ?? throw new PluginApiException("NotFound", $"{command} is not installed (not on PATH).");
            isBinary = false;
        }

        if (!TryReserveSlot(call.Plugin))
        {
            throw new PluginApiException("Limit", $"At most {MaxManagedProcessesPerPlugin} concurrent managed processes are allowed per plugin.");
        }

        var env = await BuildEnvironmentAsync(call["env"] as JsonObject, loginEnv, cancellationToken).ConfigureAwait(false);
        var args = call.Strings("args");
        var id = $"proc_{Interlocked.Increment(ref _nextProcessId)}";
        var managed = new ManagedProcess(id, call.Plugin, label, isBinary, executable, args, cwd, env, restart, new CancellationTokenSource());

        var owned = false;
        try
        {
            var initial = StartChildProcess(managed);
            _processes[id] = managed;
            owned = true;
            call.Plugin.Write(PluginLogLevel.Info, $"process.spawn: id={id} target={label} pid={managed.CurrentPid} restart={restart}");
            _ = Task.Run(() => SuperviseLoopAsync(managed, initial));
            return PluginReply.Of(DescribeProcess(managed));
        }
        finally
        {
            if (!owned)
            {
                TerminateManaged(managed);
                ReleaseSlot(call.Plugin);
            }
        }
    }

    private async Task<PluginReply> WriteAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var id = call.RequiredString("id");
        if (!_processes.TryGetValue(id, out var managed) || !ReferenceEquals(managed.Plugin, call.Plugin))
        {
            throw new PluginApiException("NotFound", $"Managed process \"{id}\" is not running.");
        }

        await managed.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var proc = managed.ActiveProcess;
            if (proc is null || proc.HasExited)
            {
                throw new PluginApiException("Io", $"Managed process \"{id}\" is not accepting stdin.");
            }
            if (call.Text.Length > 0)
            {
                await proc.StandardInput.WriteAsync(call.Text.AsMemory(), cancellationToken).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            throw new PluginApiException("Io", e.Message);
        }
        finally
        {
            managed.WriteGate.Release();
        }
        return PluginReply.Empty;
    }

    private async Task<PluginReply> CloseStdinAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var id = call.RequiredString("id");
        if (!_processes.TryGetValue(id, out var managed) || !ReferenceEquals(managed.Plugin, call.Plugin))
        {
            return PluginReply.Empty;
        }
        await managed.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var proc = managed.ActiveProcess;
            if (proc is not null && !proc.HasExited)
            {
                try { proc.StandardInput.Close(); } catch { }
            }
        }
        finally
        {
            managed.WriteGate.Release();
        }
        return PluginReply.Empty;
    }

    private Task<PluginReply> StopAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var id = call.RequiredString("id");
        if (!_processes.TryGetValue(id, out var existing) || !ReferenceEquals(existing.Plugin, call.Plugin))
        {
            return Task.FromResult(PluginReply.Of(new JsonObject { ["id"] = id, ["stopped"] = false }));
        }
        if (_processes.TryRemove(new KeyValuePair<string, ManagedProcess>(id, existing)))
        {
            TerminateManaged(existing);
            ReleaseSlot(existing.Plugin);
            call.Plugin.Write(PluginLogLevel.Info, $"process.stop: id={id} target={existing.Label}");
            return Task.FromResult(PluginReply.Of(new JsonObject { ["id"] = id, ["stopped"] = true }));
        }
        return Task.FromResult(PluginReply.Of(new JsonObject { ["id"] = id, ["stopped"] = false }));
    }

    private Task<PluginReply> ListAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var arr = new JsonArray();
        foreach (var item in ListForPlugin(call.Plugin))
        {
            arr.Add((JsonNode)item);
        }
        return Task.FromResult(PluginReply.Of(new JsonObject { ["processes"] = arr }));
    }

    private static Process StartChildProcess(ManagedProcess managed)
    {
        var start = CreateStartInfo(managed.Executable, managed.Args, managed.WorkingDirectory, managed.Environment);
        var proc = Process.Start(start) ?? throw new PluginApiException("Io", $"{managed.Label} did not start.");
        managed.ActiveProcess = proc;
        managed.CurrentPid = proc.Id;
        managed.StartedAt = DateTimeOffset.UtcNow;
        managed.State = "running";
        return proc;
    }

    private async Task SuperviseLoopAsync(ManagedProcess managed, Process current)
    {
        var consecutiveFastFailures = 0;
        try
        {
            while (true)
            {
                var stdoutTask = PumpStreamAsync(managed, current.StandardOutput, "process.stdout");
                var stderrTask = PumpStreamAsync(managed, current.StandardStderrOrNull(), "process.stderr");

                var exitCode = -1;
                try
                {
                    await current.WaitForExitAsync(managed.Cts.Token).ConfigureAwait(false);
                    exitCode = current.ExitCode;
                }
                catch (OperationCanceledException)
                {
                    KillTreeQuietly(current);
                    break;
                }
                finally
                {
                    try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
                    var elapsed = DateTimeOffset.UtcNow - managed.StartedAt;
                    managed.ActiveProcess = null;
                    managed.CurrentPid = 0;
                    ProcessDisposal.Dispose(current);

                    if (elapsed > TimeSpan.FromSeconds(30))
                    {
                        consecutiveFastFailures = 0;
                    }
                }

                if (managed.StopRequested || managed.Cts.IsCancellationRequested)
                {
                    break;
                }

                var shouldRestart = managed.RestartPolicy == "on-failure" && exitCode != 0 && consecutiveFastFailures < MaxConsecutiveRestarts;
                if (!shouldRestart)
                {
                    managed.State = exitCode == 0 ? "exited" : "crashed";
                    managed.Plugin.Emit("process.exit", new JsonObject
                    {
                        ["id"] = managed.Id,
                        ["exitCode"] = exitCode,
                        ["restarting"] = false,
                        ["restartCount"] = managed.RestartCount,
                    });
                    managed.Plugin.Write(PluginLogLevel.Info, $"process.exit: id={managed.Id} target={managed.Label} exitCode={exitCode}");
                    break;
                }

                consecutiveFastFailures++;
                managed.RestartCount++;
                managed.State = "restarting";
                var delayMs = (int)Math.Min(16_000, 1000 * Math.Pow(2, consecutiveFastFailures - 1));
                managed.Plugin.Emit("process.exit", new JsonObject
                {
                    ["id"] = managed.Id,
                    ["exitCode"] = exitCode,
                    ["restarting"] = true,
                    ["restartCount"] = managed.RestartCount,
                    ["retryAfterMs"] = delayMs,
                });
                managed.Plugin.Write(PluginLogLevel.Warn, $"process.spawn: id={managed.Id} target={managed.Label} exited ({exitCode}); restarting in {delayMs}ms (attempt {consecutiveFastFailures}/{MaxConsecutiveRestarts})");

                try
                {
                    await Task.Delay(delayMs, managed.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    current = StartChildProcess(managed);
                    managed.Plugin.Emit("process.state", DescribeProcess(managed));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    managed.State = "crashed";
                    managed.Plugin.Write(PluginLogLevel.Error, $"process.spawn: restart failed for id={managed.Id}: {e.Message}");
                    managed.Plugin.Emit("process.exit", new JsonObject
                    {
                        ["id"] = managed.Id,
                        ["exitCode"] = -1,
                        ["restarting"] = false,
                        ["error"] = e.Message,
                    });
                    break;
                }
            }
        }
        finally
        {
            if (_processes.TryRemove(new KeyValuePair<string, ManagedProcess>(managed.Id, managed)))
            {
                ReleaseSlot(managed.Plugin);
            }
            if (managed.StopRequested)
            {
                managed.State = "stopped";
                managed.Plugin.Emit("process.exit", new JsonObject
                {
                    ["id"] = managed.Id,
                    ["exitCode"] = 0,
                    ["stopped"] = true,
                    ["restarting"] = false,
                });
            }
            managed.Cts.Dispose();
            managed.WriteGate.Dispose();
        }
    }

    private static async Task PumpStreamAsync(ManagedProcess managed, StreamReader? reader, string eventName)
    {
        if (reader is null) return;
        var buf = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                if (managed.Cts.IsCancellationRequested) break;
                var text = new string(buf, 0, Math.Min(read, MaxStreamChunkChars));
                managed.Plugin.Emit(eventName, new JsonObject
                {
                    ["id"] = managed.Id,
                    ["data"] = text,
                });
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static void TerminateManaged(ManagedProcess managed)
    {
        managed.StopRequested = true;
        managed.State = "stopped";
        try { managed.Cts.Cancel(); } catch { }
        var proc = managed.ActiveProcess;
        if (proc is not null)
        {
            try { proc.StandardInput.Close(); } catch { }
            KillTreeQuietly(proc);
        }
    }

    private static void KillTreeQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ObjectDisposedException)
        {
        }
    }

    private static JsonObject DescribeProcess(ManagedProcess proc) => new()
    {
        ["id"] = proc.Id,
        ["target"] = proc.Label,
        ["isBinary"] = proc.IsBinary,
        ["pid"] = proc.CurrentPid,
        ["state"] = proc.State,
        ["restart"] = proc.RestartPolicy,
        ["restartCount"] = proc.RestartCount,
        ["startedAt"] = proc.StartedAt.ToString("O"),
    };

    private bool TryReserveSlot(PluginHost plugin)
    {
        lock (_slotGate)
        {
            var current = _slotsByPlugin.GetValueOrDefault(plugin);
            if (current >= MaxManagedProcessesPerPlugin) return false;
            _slotsByPlugin[plugin] = current + 1;
            return true;
        }
    }

    private void ReleaseSlot(PluginHost plugin)
    {
        lock (_slotGate)
        {
            if (!_slotsByPlugin.TryGetValue(plugin, out var current)) return;
            if (current <= 1) _slotsByPlugin.Remove(plugin);
            else _slotsByPlugin[plugin] = current - 1;
        }
    }

    // ---------------------------------------------------------------- helpers & remote

    private string ResolveWorkingDirectory(PluginHost plugin, string? requested)
    {
        var cwd = string.IsNullOrWhiteSpace(requested) ? plugin.DataDirectory : Path.GetFullPath(requested);
        var dataDir = Path.GetFullPath(plugin.DataDirectory);
        var filesDir = Path.GetFullPath(plugin.FilesDirectory);
        var tmpDir = Path.GetFullPath(plugin.TempDirectory);

        var allowed = string.Equals(cwd, dataDir, StringComparison.Ordinal)
            || PackagePath.IsInside(filesDir, cwd)
            || PackagePath.IsInside(tmpDir, cwd)
            || (WorkingDirectoryCheck?.Invoke(plugin, cwd) ?? false);
        if (!allowed)
        {
            throw PluginApiException.Denied("fs", canRequest: false, path: cwd);
        }
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(filesDir);
        Directory.CreateDirectory(tmpDir);
        if (!Directory.Exists(cwd))
        {
            throw new PluginApiException("NotFound", $"{cwd} does not exist.") { Path = cwd };
        }
        return cwd;
    }

    private async Task<Dictionary<string, string>> BuildEnvironmentAsync(
        JsonObject? extra,
        IReadOnlyDictionary<string, string>? existingLoginEnv,
        CancellationToken ct)
    {
        var baseEnv = existingLoginEnv ?? await _login.GetAsync(ct).ConfigureAwait(false);
        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        foreach (var (key, value) in baseEnv)
        {
            if (!key.StartsWith("OCTOPUS_", StringComparison.Ordinal))
            {
                env[key] = value;
            }
        }
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                if (string.IsNullOrWhiteSpace(key)
                    || key.StartsWith("OCTOPUS_", StringComparison.Ordinal)
                    || BlockedEnvKeys.Contains(key))
                {
                    continue;
                }
                if (value is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    env[key] = s;
                }
            }
        }
        return env;
    }

    private static ProcessStartInfo CreateStartInfo(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var (k, v) in environment) start.Environment[k] = v;
        return start;
    }

    private async Task<PluginReply> RunRemoteDeviceAsync(PluginCall call, string deviceKey, string command, TimeSpan timeout, CancellationToken ct)
    {
        if (_system is null) throw PluginApiException.Unsupported("Multi-device process execution");
        var grants = call.Plugin.Grants;
        grants.Require("process.run.devices");
        if (!DeviceAllowed(deviceKey, grants.Details("process.run.devices")))
        {
            throw PluginApiException.Denied($"process.run.devices:{deviceKey}", canRequest: false);
        }

        Dictionary<string, string>? env = null;
        if (call["env"] is JsonObject extra)
        {
            env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in extra)
            {
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)
                    && !k.StartsWith("OCTOPUS_", StringComparison.Ordinal)
                    && !BlockedEnvKeys.Contains(k))
                {
                    env[k] = s;
                }
            }
        }

        try
        {
            var result = await _system.RunOnDeviceAsync(
                deviceKey,
                command,
                call.Strings("args"),
                call.String("cwd"),
                env,
                call.Text.Length > 0 ? call.Text : null,
                timeout,
                ct).ConfigureAwait(false);
            if (result.TimedOut)
            {
                throw new PluginApiException("Timeout", $"{command} on {deviceKey} did not finish within {timeout.TotalSeconds:0} s.");
            }
            call.Plugin.Write(PluginLogLevel.Info, $"process.run: device={deviceKey} command={command} exit={result.ExitCode}");
            return PluginReply.Of(new JsonObject
            {
                ["exitCode"] = result.ExitCode,
                ["stdout"] = result.StandardOutput,
                ["stderr"] = result.StandardError,
            });
        }
        catch (NotSupportedException e)
        {
            throw PluginApiException.Unsupported(e.Message);
        }
        catch (Exception e) when (e is not PluginApiException and not OperationCanceledException)
        {
            throw new PluginApiException("Io", e.Message);
        }
    }

    internal static bool DeviceAllowed(string deviceKey, IReadOnlyList<string> scopes)
    {
        var (kind, _) = DeviceKeys.Parse(deviceKey);
        foreach (var raw in scopes)
        {
            var scope = raw.Trim();
            if (scope == "*" || string.Equals(scope, deviceKey, StringComparison.Ordinal)) return true;
            if (kind == ProjectLocationKind.Ssh && scope is "ssh" or "ssh:*") return true;
            if (kind == ProjectLocationKind.Remote && scope is "remote" or "remote:*") return true;
            if (kind == ProjectLocationKind.Local && scope.Equals("local", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static async Task<string> ReadCappedAsync(Stream stream)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length < MaxOutputBytes) buffer.Write(chunk, 0, (int)Math.Min(read, MaxOutputBytes - buffer.Length));
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}

internal static class ProcessStreamExtensions
{
    public static StreamReader? StandardStderrOrNull(this Process process)
    {
        try { return process.StandardError; }
        catch { return null; }
    }
}
