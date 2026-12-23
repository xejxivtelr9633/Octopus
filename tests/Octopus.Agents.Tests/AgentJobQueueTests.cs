using Octopus.Agents.Jobs;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class AgentJobQueueTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AgentDefinition Agent(string id) => new() { Id = id, Name = id };

    private static AgentInstallPlan Plan(string id, string tool = "npm", InstallElevation elevation = InstallElevation.None, bool script = false) =>
        new(id, new AgentInstallHint { Kind = tool, Command = tool + " install " + id }, tool, "/bin/bash", ["-c", tool + " install " + id])
        {
            ToolPath = "/tools/" + tool,
            Elevation = elevation,
            IsScript = script,
        };

    private static AgentInstallation Installed(string id, string version, string? path = null) =>
        new() { AgentId = id, Version = version, Path = path ?? "/bin/" + id };

    private static AgentJobRequest Update(string id, string from, string to) =>
        new(Agent(id), AgentJobKind.Update, Plan(id)) { Installation = Installed(id, from), TargetVersion = to };

    [Fact]
    public async Task One_lane_runs_in_order_while_another_lane_runs_beside_it()
    {
        var host = new Host();
        using var queue = host.Queue();
        var a = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a")));
        var b = queue.Enqueue(new(Agent("b"), AgentJobKind.Install, Plan("b")));
        var c = queue.Enqueue(new(Agent("c"), AgentJobKind.Install, Plan("c", "brew")));
        await host.StartedAsync("a");
        await host.StartedAsync("c");
        Assert.Equal(AgentJobStatus.Queued, queue.Find("b")?.Status);
        Assert.DoesNotContain("b", host.Started);

        host.Finish("a", "1.0.0");
        Assert.Equal(AgentJobStatus.Succeeded, (await queue.WaitAsync(a, Token))?.Status);
        await host.StartedAsync("b");
        host.Finish("b", "1.0.0");
        host.Finish("c", "1.0.0");
        Assert.Equal(AgentJobStatus.Succeeded, (await queue.WaitAsync(b, Token))?.Status);
        Assert.Equal(AgentJobStatus.Succeeded, (await queue.WaitAsync(c, Token))?.Status);
    }

    [Fact]
    public async Task An_agent_has_one_job_and_a_second_request_joins_it()
    {
        var host = new Host();
        using var queue = host.Queue();
        var first = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a")));
        Assert.Equal(first, queue.Enqueue(new(Agent("a"), AgentJobKind.Remove, Plan("a"))));
        await host.StartedAsync("a");
        host.Finish("a", "1.0.0");
        await queue.WaitAsync(first, Token);
        Assert.Single(host.Started);
    }

    [Fact]
    public async Task Output_is_reported_while_it_runs_and_a_progress_bar_takes_one_line()
    {
        var host = new Host();
        using var queue = host.Queue();
        var id = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a")));
        await host.StartedAsync("a");
        host.Write("a", new("\u001b[32mfetching\u001b[0m", false));
        host.Write("a", new("10%", true));
        host.Write("a", new("90%", true));
        host.Write("a", new("done", false));
        Assert.Equal(["$ npm install a", "fetching", "done"], queue.Log(id));
        Assert.Equal("done", queue.Find("a")?.LastLine);
        Assert.Equal(AgentJobStep.Running, queue.Find("a")?.Step);
        host.Finish("a", "1.0.0");
        await queue.WaitAsync(id, Token);
        // A helper that still holds the pipe must not write into a finished job.
        host.Write("a", new("late", false));
        Assert.DoesNotContain("late", queue.Log(id));
    }

    [Fact]
    public async Task Cancelling_a_queued_job_never_starts_it_and_cancelling_a_running_one_rescans()
    {
        var host = new Host();
        using var queue = host.Queue();
        var a = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a")));
        var b = queue.Enqueue(new(Agent("b"), AgentJobKind.Install, Plan("b")));
        await host.StartedAsync("a");
        queue.Cancel(b);
        Assert.Equal(AgentJobStatus.Cancelled, (await queue.WaitAsync(b, Token))?.Status);
        queue.Cancel(a);
        Assert.Equal(AgentJobStatus.Cancelled, (await queue.WaitAsync(a, Token))?.Status);
        Assert.Equal(["a"], host.Started);
        Assert.Equal(["a"], host.Scans);
    }

    [Fact]
    public async Task Missing_rights_wait_for_the_user_and_the_elevated_job_runs_in_the_terminal()
    {
        var host = new Host();
        var terminal = new Terminal(0);
        using var queue = host.Queue(terminal);
        var known = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a", elevation: InstallElevation.Required)));
        Assert.Equal(AgentJobStatus.NeedsAdmin, (await queue.WaitAsync(known, Token))?.Status);
        Assert.Empty(host.Started);

        // The package manager can also find out only while it runs.
        var found = queue.Enqueue(new(Agent("b"), AgentJobKind.Install, Plan("b")));
        await host.StartedAsync("b");
        host.Finish("b", new AgentInstallResult(false, "npm error code EACCES", NeedsAdmin: true));
        Assert.Equal(AgentJobStatus.NeedsAdmin, (await queue.WaitAsync(found, Token))?.Status);

        host.Versions["a"] = "1.0.0";
        var retry = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a", elevation: InstallElevation.Required)) { Elevated = true });
        Assert.NotEqual(known, retry);
        Assert.Equal(AgentJobStatus.Succeeded, (await queue.WaitAsync(retry, Token))?.Status);
        Assert.Equal(["sudo npm install a"], terminal.Commands);
    }

    [Theory]
    [InlineData(null, AgentJobStatus.Cancelled, AgentJobFailure.None)]
    [InlineData(7, AgentJobStatus.Failed, AgentJobFailure.Command)]
    [InlineData(0, AgentJobStatus.Succeeded, AgentJobFailure.None)]
    public async Task A_script_runs_in_the_terminal_and_closing_it_cancels(int? exitCode, AgentJobStatus status, AgentJobFailure failure)
    {
        var host = new Host { Versions = { ["a"] = "1.0.0" } };
        using var queue = host.Queue(new Terminal(exitCode));
        var id = queue.Enqueue(new(Agent("a"), AgentJobKind.Install, Plan("a", "curl", script: true)));
        var job = await queue.WaitAsync(id, Token);
        Assert.Equal(status, job?.Status);
        Assert.Equal(failure, job?.Failure);
        Assert.Empty(host.Started);
    }

    [Theory]
    [InlineData("2.0.0", AgentJobFailure.None)]
    [InlineData("1.9.0", AgentJobFailure.BelowTarget)]
    [InlineData("1.0.0", AgentJobFailure.NoIncrease)]
    [InlineData("nightly", AgentJobFailure.VersionUnavailable)]
    [InlineData(null, AgentJobFailure.NotFound)]
    public async Task An_update_counts_only_when_the_new_version_runs(string? after, AgentJobFailure failure)
    {
        var host = new Host();
        using var queue = host.Queue();
        var completed = 0;
        var id = queue.Enqueue(Update("a", "1.0.0", "2.0.0") with
        {
            Completed = (_, _) =>
            {
                completed++;
                return Task.CompletedTask;
            },
        });
        await host.StartedAsync("a");
        host.Finish("a", after);
        var job = await queue.WaitAsync(id, Token);
        Assert.Equal(failure, job?.Failure);
        Assert.Equal(failure == AgentJobFailure.None ? AgentJobStatus.Succeeded : AgentJobStatus.Failed, job?.Status);
        Assert.Equal(failure == AgentJobFailure.None ? 1 : 0, completed);
    }

    [Fact]
    public async Task Going_back_to_an_older_version_and_removing_a_copy_are_verified()
    {
        var host = new Host { Versions = { ["a"] = "2.0.0", ["b"] = "1.0.0" } };
        using var queue = host.Queue();
        var back = queue.Enqueue(Update("a", "2.0.0", "1.5.0") with { Kind = AgentJobKind.Switch });
        await host.StartedAsync("a");
        host.Finish("a", "1.5.0");
        Assert.Equal("1.5.0", (await queue.WaitAsync(back, Token))?.ResultVersion);

        var kept = queue.Enqueue(new(Agent("b"), AgentJobKind.Remove, Plan("b")) { Installation = Installed("b", "1.0.0") });
        await host.StartedAsync("b");
        host.Finish("b", "1.0.0");
        Assert.Equal(AgentJobFailure.StillPresent, (await queue.WaitAsync(kept, Token))?.Failure);

        host.Started.Clear();
        var gone = queue.Enqueue(new(Agent("b"), AgentJobKind.Remove, Plan("b")) { Installation = Installed("b", "1.0.0") });
        await host.StartedAsync("b");
        host.Finish("b", (string?)null);
        Assert.Equal(AgentJobStatus.Succeeded, (await queue.WaitAsync(gone, Token))?.Status);
    }

    [Fact]
    public async Task A_copy_for_the_user_folder_is_looked_up_there()
    {
        var host = new Host { Versions = { ["a"] = "1.0.0" } };
        using var queue = host.Queue();
        var request = new AgentJobRequest(Agent("a"), AgentJobKind.Install, Plan("a")) { Directory = "/home/x/.octopus/npm" };
        var missing = queue.Enqueue(request);
        await host.StartedAsync("a");
        host.Finish("a", "1.0.0");
        Assert.Equal(AgentJobFailure.NotFound, (await queue.WaitAsync(missing, Token))?.Failure);

        host.Started.Clear();
        AgentInstallation? used = null;
        host.Duplicates.Add(Installed("a", "2.0.0", "/home/x/.octopus/npm/bin/a"));
        var found = queue.Enqueue(request with
        {
            Completed = (copy, _) =>
            {
                used = copy;
                return Task.CompletedTask;
            },
        });
        await host.StartedAsync("a");
        host.Finish("a", "1.0.0");
        Assert.Equal("2.0.0", (await queue.WaitAsync(found, Token))?.ResultVersion);
        Assert.Equal("/home/x/.octopus/npm/bin/a", used?.Path);
    }

    [Fact]
    public async Task A_plan_that_changed_since_the_decision_does_not_run_and_an_exception_ends_in_the_state()
    {
        var host = new Host();
        using var queue = host.Queue();
        var changed = queue.Enqueue(Update("a", "1.0.0", "2.0.0") with { Prepare = _ => Task.FromResult<AgentInstallPlan?>(null) });
        Assert.Equal(AgentJobFailure.Changed, (await queue.WaitAsync(changed, Token))?.Failure);
        var broken = queue.Enqueue(Update("b", "1.0.0", "2.0.0") with { Prepare = _ => throw new InvalidOperationException("boom") });
        var job = await queue.WaitAsync(broken, Token);
        Assert.Equal((AgentJobFailure.Unexpected, "boom"), (job!.Failure, job.Detail));
        Assert.Empty(host.Started);
    }

    [Fact]
    public async Task Finished_changes_survive_a_restart_newest_first()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var host = new Host();
        using (var queue = host.Queue(history: new AgentJobHistory(paths)))
        {
            foreach (var (from, to) in new[] { ("1.0.0", "2.0.0"), ("2.0.0", "3.0.0") })
            {
                host.Started.Clear();
                var id = queue.Enqueue(Update("a", from, to));
                await host.StartedAsync("a");
                host.Finish("a", to);
                await queue.WaitAsync(id, Token);
            }
        }

        var history = new AgentJobHistory(paths).Of("a");
        Assert.Equal(["3.0.0", "2.0.0"], history.Select(r => r.ToVersion));
        Assert.All(history, r => Assert.True(r.Succeeded));
        Assert.Empty(new AgentJobHistory(paths).Of("b"));

        await File.WriteAllTextAsync(Path.Combine(paths.DataDirectory, "agent-jobs.json"), "{ broken", Token);
        Assert.Empty(new AgentJobHistory(paths).Of("a"));
    }

    [Theory]
    [InlineData("npm error code ENOTFOUND\nnpm error network request to https://r/x failed, reason: getaddrinfo ENOTFOUND r\nnpm error A complete log of this run can be found in: /x",
        "network request to https://r/x failed, reason: getaddrinfo ENOTFOUND r", true)]
    [InlineData("npm error code E404\nnpm error 404 Not Found - GET https://r/x\nnpm error 404  'x@9' is not in this registry.", "Not Found - GET https://r/x", false)]
    [InlineData("downloading\nsomething odd happened", "something odd happened", false)]
    [InlineData("", null, false)]
    public void The_error_line_is_the_cause_and_not_the_log_path(string output, string? line, bool network)
    {
        Assert.Equal(line, AgentJobQueue.PickErrorLine(output));
        Assert.Equal(network, AgentJobQueue.LooksLikeNetworkError(output));
    }

    private sealed class Terminal(int? exitCode) : IAgentJobTerminal
    {
        public List<string> Commands { get; } = [];

        public Task<int?> RunAsync(AgentJobState job, AgentCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command.Arguments[^1]);
            return Task.FromResult(exitCode);
        }
    }

    /// <summary>An installer whose commands end when the test says so, and the scanner that sees their result.</summary>
    private sealed class Host : IAgentInstaller, IAgentScanner
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (TaskCompletionSource<AgentInstallResult> End, Action<ProcessOutputLine>? OnLine)> _running = [];

        public List<string> Started { get; } = [];
        public List<string> Scans { get; } = [];
        public Dictionary<string, string?> Versions { get; } = [];
        public List<AgentInstallation> Duplicates { get; } = [];

        public AgentJobQueue Queue(IAgentJobTerminal? terminal = null, AgentJobHistory? history = null) =>
            new(this, this, TimeProvider.System, terminal, history);

        public async Task StartedAsync(string id)
        {
            for (var i = 0; i < 500; i++)
            {
                lock (_gate)
                {
                    if (Started.Contains(id)) return;
                }
                await Task.Delay(10, Token);
            }
            Assert.Fail(id + " did not start");
        }

        public void Write(string id, ProcessOutputLine line) => _running[id].OnLine?.Invoke(line);

        public void Finish(string id, string? version)
        {
            if (version is null) Versions.Remove(id);
            else Versions[id] = version;
            Finish(id, new AgentInstallResult(true, ""));
        }

        public void Finish(string id, AgentInstallResult result) => _running[id].End.TrySetResult(result);

        public bool CanElevateInBackground => false;

        public Task<AgentInstallResult> InstallAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default) =>
            InstallAsync(plan, null, cancellationToken);

        public Task<AgentInstallResult> InstallAsync(AgentInstallPlan plan, Action<ProcessOutputLine>? onLine, CancellationToken cancellationToken = default)
        {
            var end = new TaskCompletionSource<AgentInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _running[plan.AgentId] = (end, onLine);
                Started.Add(plan.AgentId);
            }
            return end.Task.WaitAsync(cancellationToken);
        }

        public AgentCommand BuildTerminalCommand(AgentInstallPlan plan, bool elevated) =>
            new(plan.Shell, ["-c", (elevated ? "sudo " : "") + plan.CommandLine], new Dictionary<string, string>());

        public Task<AgentInstallPlan?> PlanAsync(AgentDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentInstallPlan?> PlanAsync(string id, IReadOnlyList<AgentInstallHint> hints, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AgentInstallResult> InstallElevatedAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public AgentScanResult Current => new()
        {
            Installations = [.. Versions.Select(v => new AgentInstallation { AgentId = v.Key, Version = v.Value, Path = "/bin/" + v.Key })],
            Duplicates = Duplicates,
        };

        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task<AgentScanResult> ScanForUpgradeAsync(string agentId, CancellationToken cancellationToken = default)
        {
            lock (_gate) Scans.Add(agentId);
            return Task.FromResult(Current);
        }

        public AgentInstallation? Find(string agentId) => Current.Installations.Find(i => i.AgentId == agentId);
    }
}
