using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.RemoteDesktop.AwAUI.Video;

/// <summary>
/// Hardware/OS-accelerated H.264 Annex-B decoder for Windows backed by Windows Media Foundation's in-box
/// <c>CLSID_CMSH264DecoderMFT</c> using raw COM vtable pointers and <c>[LibraryImport]</c> (100% NativeAOT-safe,
/// zero built-in COM reflection, zero bundled native DLLs).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WindowsMediaFoundationH264Decoder : IOdpVideoDecoder
{
    private const uint MfVersion = 0x00020070; // MF_SDK_VERSION 2 | MF_API_VERSION 0x70
    private const uint MfStartupLite = 1;
    private const uint ClsctxInprocServer = 1;
    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private const int MftMessageNotifyBeginStreaming = 0x10000000;
    private const int MftMessageNotifyStartOfStream = 0x10000003;
    private const int MftMessageCommandFlush = 0x00000000;

    private static readonly Guid ClsidCmsH264DecoderMft = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid IidImfTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");
    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtDefaultStride = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    private readonly Lock _gate = new();
    private nint _mft;
    private int _width;
    private int _height;
    private int _stride;
    private bool _mfStarted;
    private bool _disposed;

    public static bool IsSupported => OperatingSystem.IsWindows();

    public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        if (annexB.IsEmpty || expectedWidth <= 0 || expectedHeight <= 0) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (!EnsureInitializedLocked(expectedWidth, expectedHeight)) return false;

            if (!SubmitInputSampleLocked(annexB)) return false;

            // Drain output sample (retry once if MF reports MFT stream-format change after SPS/PPS).
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var hr = PullOutputFrameLocked(expectedWidth, expectedHeight, writeRow, out var decoded);
                if (hr == MfETransformStreamChange)
                {
                    if (!SelectNv12OutputTypeLocked()) return false;
                    continue;
                }

                if (hr == MfETransformNeedMoreInput)
                {
                    return true;
                }

                return hr >= 0 && decoded;
            }

            return false;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_mft != 0)
            {
                _ = MftProcessMessage(_mft, MftMessageCommandFlush, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseMftLocked();
            if (_mfStarted)
            {
                _ = MFShutdown();
                _mfStarted = false;
            }
        }
    }

    private bool EnsureInitializedLocked(int width, int height)
    {
        if (_mft != 0 && _width == width && _height == height) return true;

        ReleaseMftLocked();
        if (!_mfStarted)
        {
            var hrStart = MFStartup(MfVersion, MfStartupLite);
            if (hrStart < 0) return false;
            _mfStarted = true;
        }

        var clsid = ClsidCmsH264DecoderMft;
        var iid = IidImfTransform;
        var hr = CoCreateInstance(ref clsid, 0, ClsctxInprocServer, ref iid, out _mft);
        if (hr < 0 || _mft == 0)
        {
            _mft = 0;
            return false;
        }

        // Configure H.264 input type
        if (MFCreateMediaType(out var inType) < 0 || inType == 0)
        {
            ReleaseMftLocked();
            return false;
        }

        try
        {
            _ = AttrSetGuid(inType, MfMtMajorType, MfMediaTypeVideo);
            _ = AttrSetGuid(inType, MfMtSubtype, MfVideoFormatH264);
            _ = AttrSetUInt64(inType, MfMtFrameSize, ((ulong)(uint)width << 32) | (uint)height);
            if (MftSetInputType(_mft, 0, inType, 0) < 0)
            {
                ReleaseMftLocked();
                return false;
            }
        }
        finally
        {
            ComRelease(inType);
        }

        if (!SelectNv12OutputTypeLocked())
        {
            ReleaseMftLocked();
            return false;
        }

        _ = MftProcessMessage(_mft, MftMessageNotifyBeginStreaming, 0);
        _ = MftProcessMessage(_mft, MftMessageNotifyStartOfStream, 0);
        _width = width;
        _height = height;
        return true;
    }

    private bool SelectNv12OutputTypeLocked()
    {
        for (uint idx = 0; idx < 32; idx++)
        {
            var hr = MftGetOutputAvailableType(_mft, 0, idx, out var outType);
            if (hr < 0 || outType == 0) break;

            try
            {
                if (AttrGetGuid(outType, MfMtSubtype, out var subtype) >= 0 && subtype == MfVideoFormatNv12)
                {
                    if (MftSetOutputType(_mft, 0, outType, 0) >= 0)
                    {
                        if (AttrGetUInt64(outType, MfMtFrameSize, out var packedSize) >= 0)
                        {
                            var w = (int)(packedSize >> 32);
                            var h = (int)(packedSize & 0xFFFF_FFFF);
                            if (w > 0 && h > 0)
                            {
                                _width = w;
                                _height = h;
                            }
                        }

                        _stride = AttrGetUInt32(outType, MfMtDefaultStride, out var s) >= 0 && s > 0
                            ? (int)s
                            : _width;
                        return true;
                    }
                }
            }
            finally
            {
                ComRelease(outType);
            }
        }

        return false;
    }

    private bool SubmitInputSampleLocked(ReadOnlySpan<byte> annexB)
    {
        if (MFCreateSample(out var sample) < 0 || sample == 0) return false;
        nint mediaBuf = 0;
        try
        {
            if (MFCreateMemoryBuffer((uint)annexB.Length, out mediaBuf) < 0 || mediaBuf == 0) return false;
            if (BufLock(mediaBuf, out var ptr, out _, out _) < 0 || ptr == 0) return false;
            try
            {
                annexB.CopyTo(new Span<byte>((void*)ptr, annexB.Length));
            }
            finally
            {
                _ = BufUnlock(mediaBuf);
            }

            if (BufSetCurrentLength(mediaBuf, (uint)annexB.Length) < 0) return false;
            if (SampleAddBuffer(sample, mediaBuf) < 0) return false;
            return MftProcessInput(_mft, 0, sample, 0) >= 0;
        }
        finally
        {
            if (mediaBuf != 0) ComRelease(mediaBuf);
            ComRelease(sample);
        }
    }

    private int PullOutputFrameLocked(int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow, out bool decoded)
    {
        decoded = false;
        var hrInfo = MftGetOutputStreamInfo(_mft, 0, out var streamInfo);
        if (hrInfo < 0) return hrInfo;

        var bufBytes = Math.Max(streamInfo.Size, (uint)(_width * _height * 3 / 2));
        if (MFCreateSample(out var outSample) < 0 || outSample == 0) return -1;
        nint outBuf = 0;
        try
        {
            if (MFCreateMemoryBuffer(bufBytes, out outBuf) < 0 || outBuf == 0) return -1;
            if (SampleAddBuffer(outSample, outBuf) < 0) return -1;

            var outputData = new MftOutputDataBuffer
            {
                StreamId = 0,
                Sample = outSample,
                Status = 0,
                Events = 0,
            };

            var hr = MftProcessOutput(_mft, 0, 1, ref outputData, out _);
            if (outputData.Events != 0) ComRelease(outputData.Events);
            if (hr < 0) return hr;

            if (SampleConvertToContiguousBuffer(outSample, out var contigBuf) < 0 || contigBuf == 0) return -1;
            try
            {
                if (BufLock(contigBuf, out var dataPtr, out _, out var curLen) < 0 || dataPtr == 0) return -1;
                try
                {
                    var w = Math.Min(_width, expectedWidth);
                    var h = Math.Min(_height, expectedHeight);
                    var stride = Math.Max(_stride, _width);
                    var yPlaneBytes = stride * _height;
                    var uvPlaneBytes = stride * ((_height + 1) / 2);
                    if ((int)curLen < yPlaneBytes + uvPlaneBytes) return -1;

                    var ySpan = new ReadOnlySpan<byte>((byte*)dataPtr, yPlaneBytes);
                    var uvSpan = new ReadOnlySpan<byte>((byte*)dataPtr + yPlaneBytes, uvPlaneBytes);
                    RfbPixelUtils.ConvertNv12ToRgba(ySpan, stride, uvSpan, stride, w, h, writeRow);
                    decoded = true;
                    return 0;
                }
                finally
                {
                    _ = BufUnlock(contigBuf);
                }
            }
            finally
            {
                ComRelease(contigBuf);
            }
        }
        finally
        {
            if (outBuf != 0) ComRelease(outBuf);
            ComRelease(outSample);
        }
    }

    private void ReleaseMftLocked()
    {
        if (_mft != 0)
        {
            ComRelease(_mft);
            _mft = 0;
        }

        _width = 0;
        _height = 0;
        _stride = 0;
    }

    // Raw COM vtable helpers (zero reflection, 100% NativeAOT-safe).
    private static void ComRelease(nint comObj)
    {
        var vtbl = *(nint**)comObj;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(comObj);
    }

    // IMFAttributes vtable slots: GetUINT32=7, GetUINT64=8, GetGUID=10, SetUINT64=22, SetGUID=24
    private static int AttrGetUInt32(nint attrs, Guid key, out uint val)
    {
        var vtbl = *(nint**)attrs;
        fixed (uint* pVal = &val)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)vtbl[7])(attrs, &key, pVal);
        }
    }

    private static int AttrGetUInt64(nint attrs, Guid key, out ulong val)
    {
        var vtbl = *(nint**)attrs;
        fixed (ulong* pVal = &val)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)vtbl[8])(attrs, &key, pVal);
        }
    }

    private static int AttrGetGuid(nint attrs, Guid key, out Guid val)
    {
        var vtbl = *(nint**)attrs;
        fixed (Guid* pVal = &val)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)vtbl[10])(attrs, &key, pVal);
        }
    }

    private static int AttrSetUInt64(nint attrs, Guid key, ulong val)
    {
        var vtbl = *(nint**)attrs;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)vtbl[22])(attrs, &key, val);
    }

    private static int AttrSetGuid(nint attrs, Guid key, Guid val)
    {
        var vtbl = *(nint**)attrs;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)vtbl[24])(attrs, &key, &val);
    }

    // IMFTransform vtable slots: GetOutputStreamInfo=8, GetOutputAvailableType=14, SetInputType=15, SetOutputType=16, ProcessMessage=23, ProcessInput=24, ProcessOutput=25
    private static int MftGetOutputStreamInfo(nint mft, uint streamId, out MftOutputStreamInfo info)
    {
        var vtbl = *(nint**)mft;
        fixed (MftOutputStreamInfo* pInfo = &info)
        {
            return ((delegate* unmanaged[Stdcall]<nint, uint, MftOutputStreamInfo*, int>)vtbl[8])(mft, streamId, pInfo);
        }
    }

    private static int MftGetOutputAvailableType(nint mft, uint streamId, uint typeIndex, out nint mediaType)
    {
        var vtbl = *(nint**)mft;
        fixed (nint* pType = &mediaType)
        {
            return ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)vtbl[14])(mft, streamId, typeIndex, pType);
        }
    }

    private static int MftSetInputType(nint mft, uint streamId, nint mediaType, uint flags)
    {
        var vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[15])(mft, streamId, mediaType, flags);
    }

    private static int MftSetOutputType(nint mft, uint streamId, nint mediaType, uint flags)
    {
        var vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[16])(mft, streamId, mediaType, flags);
    }

    private static int MftProcessMessage(nint mft, int message, nuint param)
    {
        var vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, int, nuint, int>)vtbl[23])(mft, message, param);
    }

    private static int MftProcessInput(nint mft, uint streamId, nint sample, uint flags)
    {
        var vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[24])(mft, streamId, sample, flags);
    }

    private static int MftProcessOutput(nint mft, uint flags, uint outputCount, ref MftOutputDataBuffer outputSamples, out uint status)
    {
        var vtbl = *(nint**)mft;
        fixed (MftOutputDataBuffer* pOut = &outputSamples)
        fixed (uint* pStatus = &status)
        {
            return ((delegate* unmanaged[Stdcall]<nint, uint, uint, MftOutputDataBuffer*, uint*, int>)vtbl[25])(mft, flags, outputCount, pOut, pStatus);
        }
    }

    // IMFSample vtable slots (inherits IMFAttributes with 33 methods): ConvertToContiguousBuffer=40, AddBuffer=42
    private static int SampleConvertToContiguousBuffer(nint sample, out nint buffer)
    {
        var vtbl = *(nint**)sample;
        fixed (nint* pBuf = &buffer)
        {
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[40])(sample, pBuf);
        }
    }

    private static int SampleAddBuffer(nint sample, nint buffer)
    {
        var vtbl = *(nint**)sample;
        return ((delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[42])(sample, buffer);
    }

    // IMFMediaBuffer vtable slots: Lock=3, Unlock=4, SetCurrentLength=6
    private static int BufLock(nint buf, out nint ptr, out uint maxLen, out uint curLen)
    {
        var vtbl = *(nint**)buf;
        fixed (nint* pPtr = &ptr)
        fixed (uint* pMax = &maxLen)
        fixed (uint* pCur = &curLen)
        {
            return ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, int>)vtbl[3])(buf, pPtr, pMax, pCur);
        }
    }

    private static int BufUnlock(nint buf)
    {
        var vtbl = *(nint**)buf;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[4])(buf);
    }

    private static int BufSetCurrentLength(nint buf, uint curLen)
    {
        var vtbl = *(nint**)buf;
        return ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[6])(buf, curLen);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputStreamInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputDataBuffer
    {
        public uint StreamId;
        public nint Sample;
        public uint Status;
        public nint Events;
    }

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMediaType(out nint mediaType);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateSample(out nint sample);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMemoryBuffer(uint maxLength, out nint buffer);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        ref Guid clsid,
        nint outer,
        uint clsContext,
        ref Guid riid,
        out nint ppv);
}
