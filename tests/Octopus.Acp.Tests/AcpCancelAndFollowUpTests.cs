using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;

namespace Octopus.Acp.Tests;

public sealed class AcpCancelAndFollowUpTests
{
    private static async Task<JsonElement> ReadMessageAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync();
        Assert.False(line is null, "Mock ACP server reached unexpected EOF.");
        return JsonElement.Parse(line!);
    }

    private static async Task PerformHandshakeAsync(StreamReader reader, StreamWriter writer, string sessionId = "sess-1")
    {
        var init = await ReadMessageAsync(reader);
        Assert.Equal("initialize", init.GetProperty("method").GetString());
        await writer.WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = init.GetProperty("id").GetInt32(),
            ["result"] = new JsonObject
            {
                ["protocolVersion"] = 1,
                ["agentInfo"] = new JsonObject { ["name"] = "mock-codebuddy", ["version"] = "2.185.0" },
                ["agentCapabilities"] = new JsonObject(),
            },
        }.ToJsonString());

        var sessionNew = await ReadMessageAsync(reader);
        Assert.Equal("session/new", sessionNew.GetProperty("method").GetString());
        await writer.WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = sessionNew.GetProperty("id").GetInt32(),
            ["result"] = new JsonObject { ["sessionId"] = sessionId },
        }.ToJsonString());
    }

    private static string ExtractPromptText(JsonElement msg) =>
        msg.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString() ?? "";

    [Fact]
    public async Task Prompt_immediately_after_cancel_retries_spurious_zero_output_cancelled_stop_reason_and_succeeds()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var receivedEvents = new ConcurrentQueue<AcpRuntimeEvent>();
        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt2Attempts = 0;

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new AcpDialectRegistry().Resolve("codebuddy"),
                PostCancelRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
            });
        runtime.EventReceived += receivedEvents.Enqueue;

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer, "cb-sess");

            var p1 = await ReadMessageAsync(reader);
            Assert.Equal("session/prompt", p1.GetProperty("method").GetString());
            var p1Id = p1.GetProperty("id").GetInt32();
            turn1Started.TrySetResult();

            var cancel = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancel.GetProperty("method").GetString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1Id,
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());

            // Simulate CodeBuddy lingering cancel state: first attempt of Turn 2 immediately returns cancelled with no output.
            var p2First = await ReadMessageAsync(reader);
            Assert.Equal("session/prompt", p2First.GetProperty("method").GetString());
            Assert.Equal("用htm比较好了", ExtractPromptText(p2First));
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2First.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());

            // Second attempt succeeds after the agent finishes tearing down Turn 1.
            var p2Second = await ReadMessageAsync(reader);
            Assert.Equal("session/prompt", p2Second.GetProperty("method").GetString());
            Assert.Equal("用htm比较好了", ExtractPromptText(p2Second));
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "cb-sess",
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "好的，我改用 HTML 来实现。" },
                    },
                },
            }.ToJsonString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2Second.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());
        });

        await runtime.StartSessionAsync("/tmp/ws");

        var turn1Task = runtime.PromptAsync("先做一个复杂方案");
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CancelAsync();
        var turn1Result = await turn1Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled", turn1Result.StopReason);

        var turn2Result = await runtime.PromptAsync("用htm比较好了").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", turn2Result.StopReason);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, prompt2Attempts);
        Assert.Contains(receivedEvents, e => e is AcpTextDeltaEvent { Channel: "assistant", Text: "好的，我改用 HTML 来实现。" });
    }

    [Fact]
    public async Task Prompt_immediately_after_cancel_retries_spurious_minus32800_and_busy_rpc_errors_and_succeeds()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt2Attempts = 0;

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                PostCancelRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
            });

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer);

            var p1 = await ReadMessageAsync(reader);
            var p1Id = p1.GetProperty("id").GetInt32();
            turn1Started.TrySetResult();

            var cancel = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancel.GetProperty("method").GetString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1Id,
                ["error"] = new JsonObject { ["code"] = -32800, ["message"] = "Request cancelled" },
            }.ToJsonString());

            // Attempt 1 of Turn 2: -32800 from lingering cancel.
            var p2a = await ReadMessageAsync(reader);
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2a.GetProperty("id").GetInt32(),
                ["error"] = new JsonObject { ["code"] = -32800, ["message"] = "Request cancelled" },
            }.ToJsonString());

            // Attempt 2 of Turn 2: session still unwinding previous prompt.
            var p2b = await ReadMessageAsync(reader);
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2b.GetProperty("id").GetInt32(),
                ["error"] = new JsonObject { ["code"] = -32603, ["message"] = "Session already has an active prompt" },
            }.ToJsonString());

            // Attempt 3 of Turn 2: succeeds.
            var p2c = await ReadMessageAsync(reader);
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2c.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());
        });

        await runtime.StartSessionAsync("/tmp/ws");

        var turn1Task = runtime.PromptAsync("turn 1");
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CancelAsync();
        await Assert.ThrowsAsync<AcpRpcException>(() => turn1Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var turn2Result = await runtime.PromptAsync("turn 2").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", turn2Result.StopReason);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, prompt2Attempts);
    }

    [Fact]
    public async Task Prompt_right_after_cancel_retries_opencode_active_acp_prompt_error_and_succeeds()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt2Attempts = 0;

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new AcpDialectRegistry().Resolve("opencode"),
                PostCancelRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
            });

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer, "ses_d5a091a04ffe06zHyhP28zQC6B");

            var p1 = await ReadMessageAsync(reader);
            var p1Id = p1.GetProperty("id").GetInt32();
            turn1Started.TrySetResult();

            var cancel = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancel.GetProperty("method").GetString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1Id,
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());

            // OpenCode keeps its per-session active-prompt guard set until the cancelled turn finishes unwinding.
            var p2First = await ReadMessageAsync(reader);
            Assert.Equal("session/prompt", p2First.GetProperty("method").GetString());
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2First.GetProperty("id").GetInt32(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32603,
                    ["message"] = "Internal error: Session already has an active ACP prompt: ses_d5a091a04ffe06zHyhP28zQC6B",
                },
            }.ToJsonString());

            var p2Second = await ReadMessageAsync(reader);
            Assert.Equal("session/prompt", p2Second.GetProperty("method").GetString());
            prompt2Attempts++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2Second.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());
        });

        await runtime.StartSessionAsync("/tmp/ws");

        var turn1Task = runtime.PromptAsync("first");
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CancelAsync();
        var turn1Result = await turn1Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled", turn1Result.StopReason);

        var turn2Result = await runtime.PromptAsync("edited").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", turn2Result.StopReason);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, prompt2Attempts);
    }

    [Fact]
    public async Task Prompt_waits_for_locally_aborted_prior_prompt_server_reply_and_suppresses_late_prior_turn_events()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var receivedEvents = new ConcurrentQueue<AcpRuntimeEvent>();
        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelRequestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn1Replied = false;
        var turn2ReceivedBeforeTurn1Replied = false;
        var permissionHandlerInvoked = 0;

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                PriorPromptSettleTimeout = TimeSpan.FromSeconds(5),
                PostCancelRetryDelays = [TimeSpan.FromMilliseconds(10)],
                OnPermissionRequest = (_, _) =>
                {
                    Interlocked.Increment(ref permissionHandlerInvoked);
                    return Task.FromResult<string?>("allow");
                },
            });
        runtime.EventReceived += receivedEvents.Enqueue;

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer, "sess-slow");

            var p1 = await ReadMessageAsync(reader);
            var p1Id = p1.GetProperty("id").GetInt32();
            turn1Started.TrySetResult();

            // Read session/cancel and $/cancel_request without replying to p1 yet.
            var cancelNotif = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancelNotif.GetProperty("method").GetString());
            var cancelReq = await ReadMessageAsync(reader);
            Assert.Equal("$/cancel_request", cancelReq.GetProperty("method").GetString());
            cancelRequestSeen.TrySetResult();

            // Give the client time to enter PromptAsync for Turn 2; Turn 2 MUST wait for p1's reply instead of overlapping.
            await Task.Delay(80);

            // Emit late zombie text and a stale permission request from Turn 1 before finally answering p1.
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "sess-slow",
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "ZOMBIE_FROM_TURN_1" },
                    },
                },
            }.ToJsonString());

            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = "late-perm-1",
                ["method"] = "session/request_permission",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "sess-slow",
                    ["toolCall"] = new JsonObject { ["toolCallId"] = "tc-late", ["title"] = "Late Bash", ["kind"] = "execute" },
                    ["options"] = new JsonArray
                    {
                        new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
                    },
                },
            }.ToJsonString());

            var permReply = await ReadMessageAsync(reader);
            Assert.Equal("late-perm-1", permReply.GetProperty("id").GetString());
            Assert.Equal("cancelled", permReply.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString());

            // Now settle p1 on the server.
            turn1Replied = true;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1Id,
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());

            var p2 = await ReadMessageAsync(reader);
            if (!turn1Replied) turn2ReceivedBeforeTurn1Replied = true;
            Assert.Equal("session/prompt", p2.GetProperty("method").GetString());
            Assert.Equal("Turn 2 clean", ExtractPromptText(p2));

            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "sess-slow",
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "CLEAN_TURN_2_REPLY" },
                    },
                },
            }.ToJsonString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());
        });

        await runtime.StartSessionAsync("/tmp/ws");

        using var turn1Cts = new CancellationTokenSource();
        var turn1Task = runtime.PromptAsync("Turn 1 slow", cancellationToken: turn1Cts.Token);
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CancelAsync();
        // Force local abort while Turn 1 is still winding down on the server.
        turn1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn1Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await cancelRequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var turn2Result = await runtime.PromptAsync("Turn 2 clean").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", turn2Result.StopReason);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(turn2ReceivedBeforeTurn1Replied);
        Assert.Equal(0, permissionHandlerInvoked);
        Assert.DoesNotContain(receivedEvents, e => e is AcpTextDeltaEvent d && d.Text.Contains("ZOMBIE_FROM_TURN_1"));
        Assert.Contains(receivedEvents, e => e is AcpTextDeltaEvent { Channel: "assistant", Text: "CLEAN_TURN_2_REPLY" });
    }

    [Fact]
    public async Task Cancel_after_turn_already_replied_does_not_emit_orphan_session_cancel()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var seenMethods = new ConcurrentQueue<string>();

        await using var runtime = new AcpSessionRuntime(agentToClientClient, clientToAgentClient);

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer);

            var p1 = await ReadMessageAsync(reader);
            seenMethods.Enqueue(p1.GetProperty("method").GetString()!);
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());

            // Next message MUST be session/prompt directly, NOT an orphan session/cancel!
            var p2 = await ReadMessageAsync(reader);
            seenMethods.Enqueue(p2.GetProperty("method").GetString()!);
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());
        });

        await runtime.StartSessionAsync("/tmp/ws");

        var r1 = await runtime.PromptAsync("Turn 1").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", r1.StopReason);

        // Simulate a late CancelAsync() call after Turn 1 already finished on the runtime.
        await runtime.CancelAsync();

        var r2 = await runtime.PromptAsync("Turn 2").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", r2.StopReason);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["session/prompt", "session/prompt"], seenMethods.ToArray());
    }

    [Fact]
    public async Task User_cancelling_during_post_cancel_retry_backoff_returns_cancelled_immediately()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2FirstReplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2PromptCount = 0;

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                // Long delay so CancelAsync() definitely fires while Turn 2 is waiting to retry.
                PostCancelRetryDelays = [TimeSpan.FromSeconds(10)],
            });

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer);

            var p1 = await ReadMessageAsync(reader);
            var p1Id = p1.GetProperty("id").GetInt32();
            turn1Started.TrySetResult();

            var cancel1 = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancel1.GetProperty("method").GetString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1Id,
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());

            var p2 = await ReadMessageAsync(reader);
            turn2PromptCount++;
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p2.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());
            turn2FirstReplied.TrySetResult();

            var cancel2 = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancel2.GetProperty("method").GetString());
        });

        await runtime.StartSessionAsync("/tmp/ws");

        var t1 = runtime.PromptAsync("turn 1");
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CancelAsync();
        await t1.WaitAsync(TimeSpan.FromSeconds(5));

        var t2 = runtime.PromptAsync("turn 2");
        await turn2FirstReplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        await runtime.CancelAsync();

        var r2 = await t2.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("cancelled", r2.StopReason);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, turn2PromptCount);
    }

    [Fact]
    public async Task Prompt_throws_when_agent_persistently_cancels_follow_up_after_retries_exhausted()
    {
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Attempts = 0;

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                PostCancelRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
            });

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            await PerformHandshakeAsync(reader, writer);

            var p1 = await ReadMessageAsync(reader);
            var p1Id = p1.GetProperty("id").GetInt32();
            turn1Started.TrySetResult();

            var cancel = await ReadMessageAsync(reader);
            Assert.Equal("session/cancel", cancel.GetProperty("method").GetString());
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = p1Id,
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }.ToJsonString());

            // Reject initial attempt + 2 retries with zero-output cancelled.
            for (var i = 0; i < 3; i++)
            {
                var p2 = await ReadMessageAsync(reader);
                turn2Attempts++;
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = p2.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
                }.ToJsonString());
            }
        });

        await runtime.StartSessionAsync("/tmp/ws");

        var t1 = runtime.PromptAsync("turn 1");
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CancelAsync();
        await t1.WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<AcpException>(() => runtime.PromptAsync("turn 2").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("cancelled the follow-up prompt", ex.Message, StringComparison.OrdinalIgnoreCase);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, turn2Attempts);
    }
}
