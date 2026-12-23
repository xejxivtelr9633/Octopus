namespace Octopus.Remote.Desktop;

public enum DesktopAudioCodec : byte
{
    Pcm16 = 0,
    Opus = 1,
}

public readonly record struct DesktopAudioPacket(
    DesktopAudioCodec Codec,
    int SampleRate,
    int Channels,
    byte[] Payload);

public interface IDesktopClient : IAsyncDisposable
{
    RfbFramebuffer Framebuffer { get; }
    string DesktopName { get; }
    string ProtocolName { get; }
    bool SupportsRemoteResize { get; }
    bool SupportsRichClipboard { get; }

    event Action? FrameUpdated;
    event Action<int, int>? DesktopResized;
    event Action<string>? ServerClipboardReceived;
    event Action<byte[]>? ServerClipboardImageReceived;
    event Action<DesktopAudioPacket>? AudioPacketReceived;
    event Action<string?>? Disconnected;

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task SendPointerEventAsync(int x, int y, byte buttonMask, CancellationToken cancellationToken = default);
    Task SendKeyEventAsync(uint keySym, bool down, CancellationToken cancellationToken = default);
    Task SendTextAsync(string text, CancellationToken cancellationToken = default);
    Task SendClientCutTextAsync(string text, CancellationToken cancellationToken = default);
    Task SendClientClipboardImageAsync(byte[] pngBytes, CancellationToken cancellationToken = default);
    Task RequestDesktopSizeAsync(int width, int height, CancellationToken cancellationToken = default);
}
