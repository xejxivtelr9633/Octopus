using Octopus.Remote.Desktop.Odp;

namespace Octopus.RemoteDesktop.AwAUI.Video;

/// <summary>
/// Resolves the best hardware-accelerated <see cref="IOdpVideoDecoder"/> for the current platform:
/// registered mobile decoder (Android <c>MediaCodec</c> / HarmonyOS <c>AVCodec</c>) → Apple <c>VideoToolbox</c>
/// (macOS/iOS) → Windows <c>MediaFoundation</c> → Linux <c>ffmpeg</c> → <c>null</c> (graceful tile-cache fallback).
/// </summary>
public static class PlatformVideoDecoders
{
    public static IOdpVideoDecoder? CreateDefault()
    {
        if (OdpVideoDecoderRegistry.TryCreateRegistered() is { } registered)
        {
            return registered;
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            return new AppleVideoToolboxH264Decoder();
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsMediaFoundationH264Decoder();
        }

        if (OperatingSystem.IsLinux() && FfmpegPipeH264Decoder.IsAvailable())
        {
            return new FfmpegPipeH264Decoder();
        }

        return null;
    }
}
