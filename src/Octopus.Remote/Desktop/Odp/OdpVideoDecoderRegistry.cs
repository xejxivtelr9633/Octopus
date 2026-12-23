namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Process-wide NativeAOT-safe registry allowing platform heads (Android <c>MediaCodec</c>, HarmonyOS <c>AVCodec</c>,
/// macOS/iOS <c>VideoToolbox</c>, Windows <c>MediaFoundation</c>) to supply hardware H.264 decoders for ODP v2
/// without coupling <c>Octopus.Remote</c> to platform SDKs.
/// </summary>
public static class OdpVideoDecoderRegistry
{
    private static Func<IOdpVideoDecoder?>? s_factory;

    public static void RegisterFactory(Func<IOdpVideoDecoder?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Volatile.Write(ref s_factory, factory);
    }

    public static IOdpVideoDecoder? TryCreateRegistered()
    {
        var factory = Volatile.Read(ref s_factory);
        if (factory is null) return null;
        try
        {
            return factory();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
