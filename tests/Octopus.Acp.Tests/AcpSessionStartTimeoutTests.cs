using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;

namespace Octopus.Acp.Tests;

public sealed class AcpSessionStartTimeoutTests
{
    [Fact]
    public void Default_session_start_timeout_tolerates_slow_agent_startup()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), AcpSessionRuntimeOptions.DefaultSessionStartTimeout);
        Assert.Equal(TimeSpan.FromMinutes(3), new AcpSessionRuntimeOptions().SessionStartTimeout);
    }

    [Fact]
    public async Task Session_new_honours_configured_session_start_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
                await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

                var initLine = await reader.ReadLineAsync(ct);
                using var initDoc = JsonDocument.Parse(initLine!);
                var initId = initDoc.RootElement.GetProperty("id").GetInt32();
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = initId,
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "slow-opencode", ["version"] = "1.20.0" },
                        ["agentCapabilities"] = new JsonObject(),
                    },
                }.ToJsonString());

                var newLine = await reader.ReadLineAsync(ct);
                if (newLine is null)
                {
                    return;
                }

                using var newDoc = JsonDocument.Parse(newLine);
                var newId = newDoc.RootElement.GetProperty("id").GetInt32();
                // Reply after the configured 100 ms timeout; the old hard-coded 60 s timeout would let this succeed.
                await Task.Delay(300, ct);
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = newId,
                    ["result"] = new JsonObject { ["sessionId"] = "slow-session" },
                }.ToJsonString());
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or ArgumentException or OperationCanceledException)
            {
            }
        }, ct);

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new AcpDialectRegistry().Resolve("opencode"),
                SessionStartTimeout = TimeSpan.FromMilliseconds(100),
            });

        var ex = await Assert.ThrowsAsync<AcpTimeoutException>(
            () => runtime.StartSessionAsync(Path.GetTempPath(), cancellationToken: ct));
        Assert.Equal("session/new", ex.Method);
        Assert.Contains("100 ms", ex.Message, StringComparison.Ordinal);

        await serverTask;
    }
}
