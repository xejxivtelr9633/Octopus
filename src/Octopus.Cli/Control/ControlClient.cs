using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Octopus.Cli.Control;

/// <summary>Client for talking to a running <c>octopus daemon</c> over the per-user local control channel.</summary>
internal static class ControlClient
{
    public static async Task<ControlResponse?> TrySendAsync(
        string dataDirectory,
        ControlRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));

        try
        {
            if (OperatingSystem.IsWindows())
            {
                await using var pipe = new NamedPipeClientStream(".", ControlEndpoints.WindowsPipeName(dataDirectory), PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
                return await ExchangeAsync(pipe, request, cts.Token).ConfigureAwait(false);
            }

            var socketPath = ControlEndpoints.UnixSocketPath(dataDirectory);
            if (!File.Exists(socketPath)) return null;

            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            return await ExchangeAsync(stream, request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<ControlResponse?> ExchangeAsync(Stream stream, ControlRequest request, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var payload = JsonSerializer.Serialize(request, ControlJsonContext.Default.ControlRequest);
        await writer.WriteLineAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(line)
            ? null
            : JsonSerializer.Deserialize(line, ControlJsonContext.Default.ControlResponse);
    }
}
