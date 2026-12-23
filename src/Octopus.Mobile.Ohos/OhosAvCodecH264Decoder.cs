using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// Hardware-accelerated H.264 Annex-B decoder for HarmonyOS NEXT backed by the OpenHarmony NDK
/// <c>OH_VideoDecoder</c> (<c>libnative_media_vdec.so</c> + <c>libnative_media_core.so</c>) using dynamic
/// <c>NativeLibrary.TryLoad</c> symbol resolution and <c>[UnmanagedCallersOnly]</c> callbacks
/// (100% NativeAOT-compatible; gracefully disabled on non-OHOS / desktop test hosts).
/// </summary>
internal sealed unsafe class OhosAvCodecH264Decoder : IOdpVideoDecoder
{
    private const int AvPixelFormatNv12 = 2; // AV_PIXEL_FORMAT_NV12
    private const int AvBufferFlagsNone = 0;

    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<(uint Index, nint Buffer)> _freeInputBuffers = new();
    private readonly ConcurrentQueue<(uint Index, nint Buffer)> _readyOutputBuffers = new();
    private readonly SemaphoreSlim _inputReady = new(0);
    private readonly SemaphoreSlim _outputReady = new(0);

    private OhosVdecApi? _api;
    private GCHandle _selfHandle;
    private nint _decoder;
    private int _width;
    private int _height;
    private long _ptsUs;
    private bool _disposed;

    public static IOdpVideoDecoder? TryCreate()
    {
        var api = OhosVdecApi.TryLoad();
        return api is null ? null : new OhosAvCodecH264Decoder(api);
    }

    private OhosAvCodecH264Decoder(OhosVdecApi api)
    {
        _api = api;
        _selfHandle = GCHandle.Alloc(this);
    }

    public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        if (annexB.IsEmpty || expectedWidth <= 0 || expectedHeight <= 0) return false;

        lock (_gate)
        {
            if (_disposed || _api is null) return false;
            if (!EnsureDecoderLocked(expectedWidth, expectedHeight)) return false;

            if (!_inputReady.Wait(20) || !_freeInputBuffers.TryDequeue(out var inSlot))
            {
                return false;
            }

            var addr = _api.BufferGetAddr(inSlot.Buffer);
            if (addr == 0) return false;

            annexB.CopyTo(new Span<byte>((void*)addr, annexB.Length));
            var attr = new OhAvCodecBufferAttr
            {
                Pts = _ptsUs,
                Size = annexB.Length,
                Offset = 0,
                Flags = AvBufferFlagsNone,
            };
            _ptsUs += 16_667;

            if (_api.PushInputData(_decoder, inSlot.Index, attr) != 0)
            {
                return false;
            }

            if (!_outputReady.Wait(25) || !_readyOutputBuffers.TryDequeue(out var outSlot))
            {
                return true;
            }

            try
            {
                var outAddr = _api.BufferGetAddr(outSlot.Buffer);
                if (outAddr == 0) return false;

                var w = Math.Min(_width, expectedWidth);
                var h = Math.Min(_height, expectedHeight);
                var stride = _width;
                var yBytes = stride * _height;
                var uvBytes = stride * ((_height + 1) / 2);
                var ySpan = new ReadOnlySpan<byte>((byte*)outAddr, yBytes);
                var uvSpan = new ReadOnlySpan<byte>((byte*)outAddr + yBytes, uvBytes);
                RfbPixelUtils.ConvertNv12ToRgba(ySpan, stride, uvSpan, stride, w, h, writeRow);
                return true;
            }
            finally
            {
                _ = _api.FreeOutputData(_decoder, outSlot.Index);
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_decoder != 0 && _api is not null)
            {
                _ = _api.Flush(_decoder);
                _ = _api.Start(_decoder);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseDecoderLocked();
            if (_selfHandle.IsAllocated) _selfHandle.Free();
            _api = null;
        }

        _inputReady.Dispose();
        _outputReady.Dispose();
    }

    private bool EnsureDecoderLocked(int width, int height)
    {
        if (_decoder != 0 && _width == width && _height == height) return true;
        if (_api is null) return false;

        ReleaseDecoderLocked();

        var mime = "video/avc\0"u8;
        fixed (byte* pMime = mime)
        {
            _decoder = _api.CreateByMime(pMime);
        }

        if (_decoder == 0) return false;

        var format = _api.FormatCreate();
        if (format == 0)
        {
            ReleaseDecoderLocked();
            return false;
        }

        try
        {
            SetFormatInt(format, "width"u8, width);
            SetFormatInt(format, "height"u8, height);
            SetFormatInt(format, "pixel_format"u8, AvPixelFormatNv12);

            if (_api.Configure(_decoder, format) != 0)
            {
                ReleaseDecoderLocked();
                return false;
            }
        }
        finally
        {
            _api.FormatDestroy(format);
        }

        var cb = new OhAvCodecAsyncCallback
        {
            OnError = &OnDecoderError,
            OnStreamChanged = &OnStreamChanged,
            OnNeedInputData = &OnNeedInputData,
            OnNeedOutputData = &OnNeedOutputData,
        };

        if (_api.SetCallback(_decoder, cb, GCHandle.ToIntPtr(_selfHandle)) != 0
            || _api.Prepare(_decoder) != 0
            || _api.Start(_decoder) != 0)
        {
            ReleaseDecoderLocked();
            return false;
        }

        _width = width;
        _height = height;
        return true;
    }

    private void SetFormatInt(nint format, ReadOnlySpan<byte> keyAscii, int value)
    {
        if (_api is null) return;
        Span<byte> nulKey = stackalloc byte[keyAscii.Length + 1];
        keyAscii.CopyTo(nulKey);
        nulKey[keyAscii.Length] = 0;
        fixed (byte* pKey = nulKey)
        {
            _ = _api.FormatSetInt(format, pKey, value);
        }
    }

    private void ReleaseDecoderLocked()
    {
        if (_decoder != 0 && _api is not null)
        {
            _ = _api.Stop(_decoder);
            _ = _api.Destroy(_decoder);
            _decoder = 0;
        }

        while (_freeInputBuffers.TryDequeue(out _)) { }
        while (_readyOutputBuffers.TryDequeue(out _)) { }
        _width = 0;
        _height = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDecoderError(nint codec, int errorCode, nint userData)
    {
        _ = codec;
        _ = errorCode;
        _ = userData;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStreamChanged(nint codec, nint format, nint userData)
    {
        _ = codec;
        _ = format;
        _ = userData;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNeedInputData(nint codec, uint index, nint buffer, nint userData)
    {
        _ = codec;
        if (userData == 0 || buffer == 0) return;
        if (GCHandle.FromIntPtr(userData).Target is OhosAvCodecH264Decoder self && !self._disposed)
        {
            self._freeInputBuffers.Enqueue((index, buffer));
            try { self._inputReady.Release(); } catch (ObjectDisposedException) { }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNeedOutputData(nint codec, uint index, nint buffer, OhAvCodecBufferAttr* attr, nint userData)
    {
        _ = codec;
        _ = attr;
        if (userData == 0 || buffer == 0) return;
        if (GCHandle.FromIntPtr(userData).Target is OhosAvCodecH264Decoder self && !self._disposed)
        {
            self._readyOutputBuffers.Enqueue((index, buffer));
            try { self._outputReady.Release(); } catch (ObjectDisposedException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OhAvCodecBufferAttr
    {
        public long Pts;
        public int Size;
        public int Offset;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OhAvCodecAsyncCallback
    {
        public delegate* unmanaged[Cdecl]<nint, int, nint, void> OnError;
        public delegate* unmanaged[Cdecl]<nint, nint, nint, void> OnStreamChanged;
        public delegate* unmanaged[Cdecl]<nint, uint, nint, nint, void> OnNeedInputData;
        public delegate* unmanaged[Cdecl]<nint, uint, nint, OhAvCodecBufferAttr*, nint, void> OnNeedOutputData;
    }

    private sealed class OhosVdecApi
    {
        public required delegate* unmanaged[Cdecl]<byte*, nint> CreateByMime;
        public required delegate* unmanaged[Cdecl]<nint, nint, int> Configure;
        public required delegate* unmanaged[Cdecl]<nint, int> Prepare;
        public required delegate* unmanaged[Cdecl]<nint, int> Start;
        public required delegate* unmanaged[Cdecl]<nint, int> Stop;
        public required delegate* unmanaged[Cdecl]<nint, int> Flush;
        public required delegate* unmanaged[Cdecl]<nint, int> Destroy;
        public required delegate* unmanaged[Cdecl]<nint, OhAvCodecAsyncCallback, nint, int> SetCallback;
        public required delegate* unmanaged[Cdecl]<nint, uint, OhAvCodecBufferAttr, int> PushInputData;
        public required delegate* unmanaged[Cdecl]<nint, uint, int> FreeOutputData;
        public required delegate* unmanaged[Cdecl]<nint> FormatCreate;
        public required delegate* unmanaged[Cdecl]<nint, void> FormatDestroy;
        public required delegate* unmanaged[Cdecl]<nint, byte*, int, byte> FormatSetInt;
        public required delegate* unmanaged[Cdecl]<nint, nint> BufferGetAddr;

        public static OhosVdecApi? TryLoad()
        {
            if (!NativeLibrary.TryLoad("libnative_media_vdec.so", out var vdec)
                || !NativeLibrary.TryLoad("libnative_media_core.so", out var core))
            {
                return null;
            }

            if (!NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_CreateByMime", out var pCreate)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_Configure", out var pConfig)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_Prepare", out var pPrep)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_Start", out var pStart)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_Stop", out var pStop)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_Flush", out var pFlush)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_Destroy", out var pDestroy)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_SetCallback", out var pSetCb)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_PushInputData", out var pPush)
                || !NativeLibrary.TryGetExport(vdec, "OH_VideoDecoder_FreeOutputData", out var pFreeOut)
                || !NativeLibrary.TryGetExport(core, "OH_AVFormat_Create", out var pFmtCreate)
                || !NativeLibrary.TryGetExport(core, "OH_AVFormat_Destroy", out var pFmtDestroy)
                || !NativeLibrary.TryGetExport(core, "OH_AVFormat_SetIntValue", out var pFmtSetInt)
                || !NativeLibrary.TryGetExport(core, "OH_AVMemory_GetAddr", out var pBufAddr))
            {
                return null;
            }

            return new OhosVdecApi
            {
                CreateByMime = (delegate* unmanaged[Cdecl]<byte*, nint>)pCreate,
                Configure = (delegate* unmanaged[Cdecl]<nint, nint, int>)pConfig,
                Prepare = (delegate* unmanaged[Cdecl]<nint, int>)pPrep,
                Start = (delegate* unmanaged[Cdecl]<nint, int>)pStart,
                Stop = (delegate* unmanaged[Cdecl]<nint, int>)pStop,
                Flush = (delegate* unmanaged[Cdecl]<nint, int>)pFlush,
                Destroy = (delegate* unmanaged[Cdecl]<nint, int>)pDestroy,
                SetCallback = (delegate* unmanaged[Cdecl]<nint, OhAvCodecAsyncCallback, nint, int>)pSetCb,
                PushInputData = (delegate* unmanaged[Cdecl]<nint, uint, OhAvCodecBufferAttr, int>)pPush,
                FreeOutputData = (delegate* unmanaged[Cdecl]<nint, uint, int>)pFreeOut,
                FormatCreate = (delegate* unmanaged[Cdecl]<nint>)pFmtCreate,
                FormatDestroy = (delegate* unmanaged[Cdecl]<nint, void>)pFmtDestroy,
                FormatSetInt = (delegate* unmanaged[Cdecl]<nint, byte*, int, byte>)pFmtSetInt,
                BufferGetAddr = (delegate* unmanaged[Cdecl]<nint, nint>)pBufAddr,
            };
        }
    }
}
