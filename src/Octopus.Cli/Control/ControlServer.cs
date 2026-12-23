using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Octopus.Cli.Control;

/// <summary>
/// Per-user local control channel hosted by <c>octopus daemon run</c>:
/// Unix domain socket (<c>0600</c>) on Linux/macOS, current-user ACL Named Pipe on Windows.
/// Never listens on the network and never carries terminal/conversation content.
/// </summary>
internal sealed class ControlServer : IAsyncDisposable
{
    private readonly string _dataDirectory;
    private readonly Func<ControlRequest, CancellationToken, Task<ControlResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Socket? _unixSocket;
    private Task? _acceptLoop;

    public ControlServer(string dataDirectory, Func<ControlRequest, CancellationToken, Task<ControlResponse>> handler)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _handler = handler;
    }

    public void Start()
    {
        if (OperatingSystem.IsWindows())
        {
            _acceptLoop = Task.Run(() => RunWindowsLoopAsync(_cts.Token));
        }
        else
        {
            Directory.CreateDirectory(_dataDirectory);
            var socketPath = ControlEndpoints.UnixSocketPath(_dataDirectory);
            TryDeleteFile(socketPath);

            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(socketPath));
            try
            {
                File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
            }
            socket.Listen(16);
            _unixSocket = socket;
            _acceptLoop = Task.Run(() => RunUnixLoopAsync(socket, _cts.Token));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_unixSocket is not null)
        {
            try { _unixSocket.Dispose(); } catch { }
            _unixSocket = null;
            TryDeleteFile(ControlEndpoints.UnixSocketPath(_dataDirectory));
        }

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }

    private async Task RunUnixLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                await using (var stream = new NetworkStream(client, ownsSocket: false))
                {
                    await HandleStreamAsync(stream, cancellationToken).ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }
    }

    private async Task RunWindowsLoopAsync(CancellationToken cancellationToken)
    {
        var pipeName = ControlEndpoints.WindowsPipeName(_dataDirectory);
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreateCurrentUserPipeServer(pipeName);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch
            {
                pipe?.Dispose();
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var connected = pipe;
            _ = Task.Run(async () =>
            {
                await using (connected)
                {
                    await HandleStreamAsync(connected, cancellationToken).ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }
    }

    private static NamedPipeServerStream CreateCurrentUserPipeServer(string pipeName)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new PipeSecurity();
            var user = WindowsIdentity.GetCurrent().User;
            if (user is not null)
            {
                security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            return NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                security);
        }

        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    private async Task HandleStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true);
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line)) return;

            ControlResponse response;
            try
            {
                var request = JsonSerializer.Deserialize(line, ControlJsonContext.Default.ControlRequest);
                response = request is null
                    ? new ControlResponse(false, Error: "invalid_request")
                    : await _handler(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new ControlResponse(false, Error: ex.Message);
            }

            var json = JsonSerializer.Serialize(response, ControlJsonContext.Default.ControlResponse);
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}
