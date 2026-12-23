using Android.Media;
using Java.Nio;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.Mobile.Android;

/// <summary>
/// Hardware-accelerated H.264 Annex-B decoder for Android backed by <see cref="MediaCodec"/>
/// (<c>video/avc</c> in buffer mode) outputting <c>YUV_420_888</c> directly into <see cref="RfbPixelUtils.ConvertYuv420pToRgba"/>.
/// </summary>
internal sealed class AndroidMediaCodecH264Decoder : IOdpVideoDecoder
{
    private const string AvcMime = "video/avc";
    private const long DequeueTimeoutUs = 15_000;

    private readonly Lock _gate = new();
    private MediaCodec? _codec;
    private MediaCodec.BufferInfo? _bufferInfo;
    private int _width;
    private int _height;
    private long _ptsUs;
    private bool _disposed;

    public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        if (annexB.IsEmpty || expectedWidth <= 0 || expectedHeight <= 0) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (!EnsureCodecLocked(expectedWidth, expectedHeight)) return false;

            var codec = _codec!;
            var info = _bufferInfo!;

            try
            {
                var inputIndex = codec.DequeueInputBuffer(DequeueTimeoutUs);
                if (inputIndex < 0) return false;

                var inputBuf = codec.GetInputBuffer(inputIndex);
                if (inputBuf is null) return false;

                inputBuf.Clear();
                inputBuf.Put(annexB.ToArray());
                codec.QueueInputBuffer(inputIndex, 0, annexB.Length, _ptsUs, 0);
                _ptsUs += 16_667;

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var outIndex = codec.DequeueOutputBuffer(info, DequeueTimeoutUs);
                    if (outIndex >= 0)
                    {
                        try
                        {
                            using var image = codec.GetOutputImage(outIndex);
                            if (image is not null)
                            {
                                var planes = image.GetPlanes();
                                if (planes is { Length: >= 3 })
                                {
                                    var yPlane = planes[0];
                                    var uPlane = planes[1];
                                    var vPlane = planes[2];
                                    var yBytes = CopyPlaneBuffer(yPlane.Buffer);
                                    var uBytes = CopyPlaneBuffer(uPlane.Buffer);
                                    var vBytes = CopyPlaneBuffer(vPlane.Buffer);

                                    var w = Math.Min(image.Width, expectedWidth);
                                    var h = Math.Min(image.Height, expectedHeight);
                                    RfbPixelUtils.ConvertYuv420pToRgba(
                                        yBytes,
                                        yPlane.RowStride,
                                        uBytes,
                                        uPlane.RowStride,
                                        vBytes,
                                        vPlane.RowStride,
                                        w,
                                        h,
                                        writeRow,
                                        uvPixelStride: Math.Max(1, uPlane.PixelStride));
                                    return true;
                                }
                            }

                            return false;
                        }
                        finally
                        {
                            codec.ReleaseOutputBuffer(outIndex, false);
                        }
                    }

                    if (outIndex == (int)MediaCodecInfoState.OutputFormatChanged)
                    {
                        continue;
                    }

                    if (outIndex == (int)MediaCodecInfoState.TryAgainLater)
                    {
                        return true;
                    }
                }

                return true;
            }
            catch (Exception)
            {
                ReleaseCodecLocked();
                return false;
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_codec is not null)
            {
                try { _codec.Flush(); }
                catch (Exception) { ReleaseCodecLocked(); }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseCodecLocked();
        }
    }

    private bool EnsureCodecLocked(int width, int height)
    {
        if (_codec is not null && _width == width && _height == height) return true;

        ReleaseCodecLocked();
        try
        {
            var codec = MediaCodec.CreateDecoderByType(AvcMime);
            var format = MediaFormat.CreateVideoFormat(AvcMime, width, height);
            format.SetInteger(MediaFormat.KeyColorFormat, (int)MediaCodecCapabilities.Formatyuv420flexible);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                format.SetInteger(MediaFormat.KeyLowLatency, 1);
            }
            codec.Configure(format, surface: null, crypto: null, flags: MediaCodecConfigFlags.None);
            codec.Start();

            _codec = codec;
            _bufferInfo = new MediaCodec.BufferInfo();
            _width = width;
            _height = height;
            return true;
        }
        catch (Exception)
        {
            ReleaseCodecLocked();
            return false;
        }
    }

    private void ReleaseCodecLocked()
    {
        if (_codec is not null)
        {
            try { _codec.Stop(); } catch (Exception) { }
            try { _codec.Release(); } catch (Exception) { }
            _codec.Dispose();
            _codec = null;
        }

        _bufferInfo?.Dispose();
        _bufferInfo = null;
        _width = 0;
        _height = 0;
    }

    private static byte[] CopyPlaneBuffer(ByteBuffer? buffer)
    {
        if (buffer is null) return [];
        buffer.Rewind();
        var len = buffer.Remaining();
        var bytes = new byte[len];
        buffer.Get(bytes);
        return bytes;
    }
}
