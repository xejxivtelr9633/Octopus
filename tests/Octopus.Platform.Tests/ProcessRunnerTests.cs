using System.Diagnostics;

namespace Octopus.Platform.Tests;

public class ProcessRunnerTests
{
    private readonly ProcessRunner _runner = new();

    [Fact]
    public async Task Captures_stdout_and_exit_code()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await _runner.RunAsync("/bin/echo", ["hello", "世界"]);
        Assert.True(r.Succeeded);
        Assert.Equal("hello 世界\n", r.StandardOutput);
    }

    [Fact]
    public async Task Missing_program_returns_minus_one()
    {
        var r = await _runner.RunAsync("/no/such/program-octopus", []);
        Assert.Equal(-1, r.ExitCode);
        Assert.False(r.TimedOut);
        Assert.False(r.Succeeded);
    }

    [Fact]
    public async Task Repeated_runs_do_not_leak_redirected_pipe_handles()
    {
        // Windows is where a redirected Process stream is a named-pipe handle that Process.Dispose() leaves open.
        if (!OperatingSystem.IsWindows()) return;

        // Warm up the runtime and thread pool (their handles settle before the measured loop).
        for (var i = 0; i < 5; i++)
        {
            _ = await _runner.RunAsync("cmd.exe", ["/c", "echo warm"]);
        }

        static int OpenHandles()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var self = Process.GetCurrentProcess();
            return self.HandleCount;
        }

        var before = OpenHandles();
        for (var i = 0; i < 40; i++)
        {
            var result = await _runner.RunAsync("cmd.exe", ["/c", "echo hello"]);
            Assert.True(result.Succeeded);
        }
        var after = OpenHandles();

        // Without closing the redirected stdout/stderr readers every child leaves 1-2 named-pipe handles behind (~50-80 here).
        Assert.True(after - before <= 16, $"Handles grew from {before} to {after} over 40 runs.");
    }

    [Fact]
    public async Task Timeout_kills_process_tree()
    {
        if (OperatingSystem.IsWindows()) return;
        var sw = Stopwatch.StartNew();
        var r = await _runner.RunAsync("/bin/sh", ["-c", "sleep 30 & sleep 30"], timeout: TimeSpan.FromMilliseconds(300));
        Assert.True(r.TimedOut);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Large_output_on_both_streams_does_not_deadlock()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await _runner.RunAsync("/bin/sh",
            ["-c", "i=0; while [ $i -lt 20000 ]; do echo 0123456789012345678901234567890123456789; echo err-0123456789012345678901234567890123456789 >&2; i=$((i+1)); done"],
            timeout: TimeSpan.FromSeconds(30));
        Assert.True(r.Succeeded);
        Assert.True(r.StandardOutput.Length > 800_000);
        Assert.True(r.StandardError.Length > 800_000);
    }

    [Fact]
    public async Task Output_lines_arrive_while_the_program_still_runs()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<ProcessOutputLine>();
        var run = _runner.RunWithOutputAsync("/bin/sh", ["-c", "echo one; read -r x < \"$FIFO\"; printf '10%%\\r90%%\\rdone\\r\\n'; echo tail >&2; exit 4"],
            line =>
            {
                lines.Add(line);
                first.TrySetResult();
            },
            new Dictionary<string, string> { ["FIFO"] = MakeFifo(out var release) }, timeout: TimeSpan.FromSeconds(20), cancellationToken: ct);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(run.IsCompleted);
        await release();
        var result = await run;
        Assert.Equal(4, result.ExitCode);
        Assert.Equal("one\n10%\r90%\rdone\r\n", result.StandardOutput);
        Assert.Equal([new("one", false), new("10%", true), new("90%", true), new("done", false)], lines.Where(l => l.Text != "tail"));
        Assert.Contains(new ProcessOutputLine("tail", false), lines);
    }

    private static string MakeFifo(out Func<Task> release)
    {
        var path = Path.Combine(Path.GetTempPath(), "octopus-fifo-" + Guid.NewGuid().ToString("N"));
        using (var made = Process.Start("/usr/bin/mkfifo", path)) made.WaitForExit();
        release = async () =>
        {
            await File.WriteAllTextAsync(path, "go\n");
            File.Delete(path);
        };
        return path;
    }

    [Fact]
    public void Lines_are_cut_the_same_way_in_any_chunks()
    {
        const string text = "a\r\nb\rc\n\nlast";
        for (var size = 1; size <= text.Length; size++)
        {
            var lines = new List<ProcessOutputLine>();
            var splitter = new OutputLineSplitter(lines.Add);
            foreach (var chunk in text.Chunk(size)) splitter.Write(chunk);
            splitter.Complete();
            Assert.Equal([new("a", false), new("b", true), new("c", false), new("last", false)], lines);
        }
    }

    [Fact]
    public async Task Environment_overlay_and_nonzero_exit()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await _runner.RunAsync("/bin/sh", ["-c", "echo $OCTOPUS_T; exit 3"],
            new Dictionary<string, string> { ["OCTOPUS_T"] = "v" });
        Assert.Equal(3, r.ExitCode);
        Assert.Equal("v\n", r.StandardOutput);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _runner.RunAsync("/bin/sleep", ["30"], cancellationToken: cts.Token));
    }
    [Theory]
    [InlineData(".cmd")]
    [InlineData(".bat")]
    public async Task Windows_batch_shim_preserves_arguments_output_environment_and_exit(string extension)
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("octopus batch & test ");
        try
        {
            var script = Path.Combine(directory.FullName, "agent shim" + extension);
            await File.WriteAllTextAsync(script,
                "@echo off\r\necho [%1]\r\necho [%2]\r\necho [%3]\r\necho [%4]\r\necho %OCTOPUS_TEST_VALUE% 1>&2\r\nexit /b 7\r\n");
            var result = await _runner.RunAsync(script, ["hello world", "a&b|c", "%PATH%", "bang!"],
                new Dictionary<string, string> { ["OCTOPUS_TEST_VALUE"] = "probe-error" });
            Assert.Equal(7, result.ExitCode);
            Assert.Equal("[\"hello world\"]\r\n[\"a&b|c\"]\r\n[\"%PATH%\"]\r\n[\"bang!\"]\r\n", result.StandardOutput);
            Assert.Contains("probe-error", result.StandardError);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Windows_batch_timeout_and_caller_cancellation_remain_bounded()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("octopus-batch-timeout");
        try
        {
            var script = Path.Combine(directory.FullName, "wait.cmd");
            await File.WriteAllTextAsync(script, "@echo off\r\nping -n 30 127.0.0.1 >nul\r\n");
            var result = await _runner.RunAsync(script, [], timeout: TimeSpan.FromMilliseconds(300));
            Assert.True(result.TimedOut);
            using var cts = new CancellationTokenSource(300);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _runner.RunAsync(script, [], cancellationToken: cts.Token));
        }
        finally { directory.Delete(true); }
    }
}
