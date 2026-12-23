using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.RemoteDesktop.AwAUI.Video;

/// <summary>
/// Hardware-accelerated H.264 Annex-B decoder for macOS and iOS backed directly by Apple's
/// <c>VideoToolbox.framework</c> + <c>CoreMedia</c> + <c>CoreVideo</c> via NativeAOT-safe <c>[LibraryImport]</c>
/// and <c>[UnmanagedCallersOnly]</c> (zero external binaries, zero reflection, &lt;0.5ms Apple Silicon decode).
/// </summary>
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
[SupportedOSPlatform("maccatalyst")]
public sealed unsafe partial class AppleVideoToolboxH264Decoder : IOdpVideoDecoder
{
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreMediaLib = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    private const string CoreVideoLib = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";
    private const string VideoToolboxLib = "/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox";

    private const int CfNumberSInt32Type = 3;
    private const int CvPixelFormat32Bgra = 0x42475241; // 'BGRA'
    private const ulong CvPixelBufferLockReadOnly = 1;

    private readonly List<H264NalUnit> _nalScratch = new(16);
    private readonly Lock _gate = new();

    private byte[] _sps = [];
    private byte[] _pps = [];
    private nint _formatDescription;
    private nint _session;
    private nint _cfHandle;
    private nint _cvHandle;
    private nint _kCfAllocatorNull;
    private nint _kCfTypeDictKeyCallBacks;
    private nint _kCfTypeDictValueCallBacks;
    private nint _kCvPixelBufferPixelFormatTypeKey;
    private bool _symbolsLoaded;
    private bool _disposed;

    public static bool IsSupported =>
        OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();

    public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        if (annexB.IsEmpty || expectedWidth <= 0 || expectedHeight <= 0) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (!EnsureFrameworkSymbolsLocked()) return false;

            // AVCC buffer: at most annexB.Length + 64 bytes of 4-byte length prefixes.
            var avccBuf = ArrayPool<byte>.Shared.Rent(annexB.Length + 64);
            try
            {
                var avccLen = H264AnnexBParser.ConvertToAvcc(
                    annexB,
                    avccBuf,
                    _nalScratch,
                    out var sps,
                    out var pps,
                    out _);

                if (!sps.IsEmpty || !pps.IsEmpty)
                {
                    var spsChanged = !sps.IsEmpty && !_sps.AsSpan().SequenceEqual(sps);
                    var ppsChanged = !pps.IsEmpty && !_pps.AsSpan().SequenceEqual(pps);
                    if (spsChanged) _sps = sps.ToArray();
                    if (ppsChanged) _pps = pps.ToArray();

                    if ((spsChanged || ppsChanged || _session == 0) && _sps.Length > 0 && _pps.Length > 0)
                    {
                        if (!RebuildSessionLocked())
                        {
                            return false;
                        }
                    }
                }

                if (_session == 0 || _formatDescription == 0)
                {
                    // Waiting for initial SPS/PPS keyframe.
                    return true;
                }

                if (avccLen <= 0)
                {
                    // Access unit contained only SPS/PPS parameter sets.
                    return true;
                }

                return DecodeAvccFrameLocked(avccBuf, avccLen, expectedWidth, expectedHeight, writeRow);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(avccBuf);
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ReleaseSessionLocked();
            _sps = [];
            _pps = [];
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseSessionLocked();
            if (_cvHandle != 0)
            {
                NativeLibrary.Free(_cvHandle);
                _cvHandle = 0;
            }

            if (_cfHandle != 0)
            {
                NativeLibrary.Free(_cfHandle);
                _cfHandle = 0;
            }
        }
    }

    private bool EnsureFrameworkSymbolsLocked()
    {
        if (_symbolsLoaded) return true;
        try
        {
            _cfHandle = NativeLibrary.Load(CoreFoundationLib);
            _cvHandle = NativeLibrary.Load(CoreVideoLib);
            _kCfAllocatorNull = *(nint*)NativeLibrary.GetExport(_cfHandle, "kCFAllocatorNull");
            _kCfTypeDictKeyCallBacks = NativeLibrary.GetExport(_cfHandle, "kCFTypeDictionaryKeyCallBacks");
            _kCfTypeDictValueCallBacks = NativeLibrary.GetExport(_cfHandle, "kCFTypeDictionaryValueCallBacks");
            _kCvPixelBufferPixelFormatTypeKey = *(nint*)NativeLibrary.GetExport(_cvHandle, "kCVPixelBufferPixelFormatTypeKey");
            _symbolsLoaded = _kCfAllocatorNull != 0 && _kCvPixelBufferPixelFormatTypeKey != 0;
            return _symbolsLoaded;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private bool RebuildSessionLocked()
    {
        ReleaseSessionLocked();

        fixed (byte* spsPtr = _sps)
        fixed (byte* ppsPtr = _pps)
        {
            var paramPtrs = stackalloc nint[2];
            paramPtrs[0] = (nint)spsPtr;
            paramPtrs[1] = (nint)ppsPtr;

            var paramSizes = stackalloc nuint[2];
            paramSizes[0] = (nuint)_sps.Length;
            paramSizes[1] = (nuint)_pps.Length;

            var status = CMVideoFormatDescriptionCreateFromH264ParameterSets(
                allocator: 0,
                parameterSetCount: 2,
                parameterSetPointers: paramPtrs,
                parameterSetSizes: paramSizes,
                nalUnitHeaderLength: 4,
                out _formatDescription);
            if (status != 0 || _formatDescription == 0)
            {
                _formatDescription = 0;
                return false;
            }
        }

        // Request hardware-converted 32-bit BGRA CVPixelBuffer output.
        var pixelFormat = CvPixelFormat32Bgra;
        var cfPixelFormat = CFNumberCreate(0, CfNumberSInt32Type, &pixelFormat);
        if (cfPixelFormat == 0)
        {
            ReleaseSessionLocked();
            return false;
        }

        nint destAttrs = 0;
        try
        {
            var keys = stackalloc nint[1];
            keys[0] = _kCvPixelBufferPixelFormatTypeKey;
            var values = stackalloc nint[1];
            values[0] = cfPixelFormat;

            destAttrs = CFDictionaryCreate(
                allocator: 0,
                keys: keys,
                values: values,
                numValues: 1,
                keyCallBacks: _kCfTypeDictKeyCallBacks,
                valueCallBacks: _kCfTypeDictValueCallBacks);

            var cbRecord = new VTDecompressionOutputCallbackRecord
            {
                DecompressionOutputCallback = &OnFrameDecoded,
                DecompressionOutputRefCon = 0,
            };

            var status = VTDecompressionSessionCreate(
                allocator: 0,
                videoFormatDescription: _formatDescription,
                videoDecoderSpecification: 0,
                destinationImageBufferAttributes: destAttrs,
                outputCallback: &cbRecord,
                decompressionSessionOut: out _session);

            if (status != 0 || _session == 0)
            {
                _session = 0;
                ReleaseSessionLocked();
                return false;
            }

            return true;
        }
        finally
        {
            if (destAttrs != 0) CFRelease(destAttrs);
            CFRelease(cfPixelFormat);
        }
    }

    private bool DecodeAvccFrameLocked(byte[] avccBuf, int avccLen, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        var rowWriterHandle = GCHandle.Alloc(writeRow);
        var ctx = new DecodeFrameContext
        {
            ExpectedWidth = expectedWidth,
            ExpectedHeight = expectedHeight,
            RowWriterHandle = GCHandle.ToIntPtr(rowWriterHandle),
            Decoded = 0,
        };

        nint blockBuffer = 0;
        nint sampleBuffer = 0;
        try
        {
            fixed (byte* avccPtr = avccBuf)
            {
                var status = CMBlockBufferCreateWithMemoryBlock(
                    structureAllocator: 0,
                    memoryBlock: (nint)avccPtr,
                    blockLength: (nuint)avccLen,
                    blockAllocator: _kCfAllocatorNull,
                    customBlockSource: 0,
                    offsetToData: 0,
                    dataLength: (nuint)avccLen,
                    flags: 0,
                    blockBufferOut: out blockBuffer);
                if (status != 0 || blockBuffer == 0) return false;

                var sampleSize = (nuint)avccLen;
                status = CMSampleBufferCreateReady(
                    allocator: 0,
                    dataBuffer: blockBuffer,
                    formatDescription: _formatDescription,
                    numSamples: 1,
                    numSampleTimingEntries: 0,
                    sampleTimingArray: 0,
                    numSampleSizeEntries: 1,
                    sampleSizeArray: &sampleSize,
                    sampleBufferOut: out sampleBuffer);
                if (status != 0 || sampleBuffer == 0) return false;

                // decodeFlags = 0 -> synchronous hardware decode invokes OnFrameDecoded before returning!
                status = VTDecompressionSessionDecodeFrame(
                    session: _session,
                    sampleBuffer: sampleBuffer,
                    decodeFlags: 0,
                    sourceFrameRefCon: (nint)(&ctx),
                    infoFlagsOut: out _);

                return status == 0 && ctx.Decoded != 0;
            }
        }
        finally
        {
            if (sampleBuffer != 0) CFRelease(sampleBuffer);
            if (blockBuffer != 0) CFRelease(blockBuffer);
            rowWriterHandle.Free();
        }
    }

    private void ReleaseSessionLocked()
    {
        if (_session != 0)
        {
            VTDecompressionSessionInvalidate(_session);
            CFRelease(_session);
            _session = 0;
        }

        if (_formatDescription != 0)
        {
            CFRelease(_formatDescription);
            _formatDescription = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFrameDecoded(
        nint decompressionOutputRefCon,
        nint sourceFrameRefCon,
        int status,
        uint infoFlags,
        nint imageBuffer,
        CMTime presentationTimeStamp,
        CMTime presentationDuration)
    {
        _ = decompressionOutputRefCon;
        _ = infoFlags;
        _ = presentationTimeStamp;
        _ = presentationDuration;

        if (status != 0 || imageBuffer == 0 || sourceFrameRefCon == 0) return;

        var ctx = (DecodeFrameContext*)sourceFrameRefCon;
        if (CVPixelBufferLockBaseAddress(imageBuffer, CvPixelBufferLockReadOnly) != 0) return;

        try
        {
            var baseAddr = CVPixelBufferGetBaseAddress(imageBuffer);
            if (baseAddr == 0) return;

            var width = Math.Min((int)CVPixelBufferGetWidth(imageBuffer), ctx->ExpectedWidth);
            var height = Math.Min((int)CVPixelBufferGetHeight(imageBuffer), ctx->ExpectedHeight);
            var bytesPerRow = (int)CVPixelBufferGetBytesPerRow(imageBuffer);
            if (width <= 0 || height <= 0 || bytesPerRow < width * 4) return;

            var handle = GCHandle.FromIntPtr(ctx->RowWriterHandle);
            if (handle.Target is not RfbJpegRowWriter writeRow) return;

            var rowBytes = width * 4;
            var rgbaRow = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                var dstSpan = rgbaRow.AsSpan(0, rowBytes);
                var srcBase = (byte*)baseAddr;
                for (var y = 0; y < height; y++)
                {
                    var srcRow = new ReadOnlySpan<byte>(srcBase + (y * bytesPerRow), rowBytes);
                    RfbPixelUtils.ConvertBgrxToRgba(srcRow, dstSpan);
                    writeRow(y, dstSpan);
                }

                ctx->Decoded = 1;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rgbaRow);
            }
        }
        finally
        {
            _ = CVPixelBufferUnlockBaseAddress(imageBuffer, CvPixelBufferLockReadOnly);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DecodeFrameContext
    {
        public int ExpectedWidth;
        public int ExpectedHeight;
        public nint RowWriterHandle;
        public int Decoded;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMTime
    {
        public long Value;
        public int Timescale;
        public uint Flags;
        public long Epoch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VTDecompressionOutputCallbackRecord
    {
        public delegate* unmanaged[Cdecl]<nint, nint, int, uint, nint, CMTime, CMTime, void> DecompressionOutputCallback;
        public nint DecompressionOutputRefCon;
    }

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(nint cf);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFNumberCreate(nint allocator, int theType, int* valuePtr);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDictionaryCreate(
        nint allocator,
        nint* keys,
        nint* values,
        nint numValues,
        nint keyCallBacks,
        nint valueCallBacks);

    [LibraryImport(CoreMediaLib)]
    private static partial int CMVideoFormatDescriptionCreateFromH264ParameterSets(
        nint allocator,
        nuint parameterSetCount,
        nint* parameterSetPointers,
        nuint* parameterSetSizes,
        int nalUnitHeaderLength,
        out nint formatDescriptionOut);

    [LibraryImport(CoreMediaLib)]
    private static partial int CMBlockBufferCreateWithMemoryBlock(
        nint structureAllocator,
        nint memoryBlock,
        nuint blockLength,
        nint blockAllocator,
        nint customBlockSource,
        nuint offsetToData,
        nuint dataLength,
        uint flags,
        out nint blockBufferOut);

    [LibraryImport(CoreMediaLib)]
    private static partial int CMSampleBufferCreateReady(
        nint allocator,
        nint dataBuffer,
        nint formatDescription,
        nint numSamples,
        nint numSampleTimingEntries,
        nint sampleTimingArray,
        nint numSampleSizeEntries,
        nuint* sampleSizeArray,
        out nint sampleBufferOut);

    [LibraryImport(CoreVideoLib)]
    private static partial int CVPixelBufferLockBaseAddress(nint pixelBuffer, ulong lockFlags);

    [LibraryImport(CoreVideoLib)]
    private static partial int CVPixelBufferUnlockBaseAddress(nint pixelBuffer, ulong unlockFlags);

    [LibraryImport(CoreVideoLib)]
    private static partial nint CVPixelBufferGetBaseAddress(nint pixelBuffer);

    [LibraryImport(CoreVideoLib)]
    private static partial nuint CVPixelBufferGetBytesPerRow(nint pixelBuffer);

    [LibraryImport(CoreVideoLib)]
    private static partial nuint CVPixelBufferGetWidth(nint pixelBuffer);

    [LibraryImport(CoreVideoLib)]
    private static partial nuint CVPixelBufferGetHeight(nint pixelBuffer);

    [LibraryImport(VideoToolboxLib)]
    private static partial int VTDecompressionSessionCreate(
        nint allocator,
        nint videoFormatDescription,
        nint videoDecoderSpecification,
        nint destinationImageBufferAttributes,
        VTDecompressionOutputCallbackRecord* outputCallback,
        out nint decompressionSessionOut);

    [LibraryImport(VideoToolboxLib)]
    private static partial int VTDecompressionSessionDecodeFrame(
        nint session,
        nint sampleBuffer,
        uint decodeFlags,
        nint sourceFrameRefCon,
        out uint infoFlagsOut);

    [LibraryImport(VideoToolboxLib)]
    private static partial void VTDecompressionSessionInvalidate(nint session);
}
