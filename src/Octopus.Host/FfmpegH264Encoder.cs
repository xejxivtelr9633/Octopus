using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.Host;

/// <summary>
/// Zero-latency H.264 Annex-B encoder backed by a long-lived <c>ffmpeg</c> (<c>libx264 -preset ultrafast
/// -tune zerolatency -profile:v baseline -bf 0 -x264-params repeat-headers=1</c>) child process.
/// Produces clean Annex-B access units compatible with Apple VideoToolbox, Windows Media Foundation,
/// Android MediaCodec, HarmonyOS AVCodec, and Linux FFmpeg hardware decoders across both <c>amd64</c> and <c>arm64</c>.
/// </summary>
internal sealed class FfmpegH264Encoder : IDisposable
{
    private readonly Lock _gate = new();
    private readonly H264AnnexBAccessUnitSplitter _splitter = new();
    private readonly ConcurrentQueue<(byte[] AnnexB, bool IsKeyFrame)> _readyUnits = new();
    private readonly SemaphoreSlim _unitAvailable = new(0);

    private Process? _process;
    private Task? _stdoutPump;
    private int _width;
    private int _height;
    private int _crf = 23;
    private int _disposed;

    public static string? FindFfmpegBinary()
    {
        if (File.Exists("/usr/bin/ffmpeg")) return "/usr/bin/ffmpeg";
        if (File.Exists("/usr/local/bin/ffmpeg")) return "/usr/local/bin/ffmpeg";
        if (File.Exists("/opt/homebrew/bin/ffmpeg")) return "/opt/homebrew/bin/ffmpeg";
        return null;
    }

    public static bool IsAvailable => FindFfmpegBinary() is not null;

    /// <summary>
    /// Encodes a single RGBA8888 frame and returns the next ready H.264 Annex-B access unit (or <c>null</c> on timeout/error).
    /// Automatically starts or restarts <c>ffmpeg</c> whenever dimensions or quality tier change.
    /// </summary>
    public async ValueTask<(byte[] AnnexB, bool IsKeyFrame)?> EncodeFrameAsync(
        ReadOnlyMemory<byte> rgbaFrame,
        int width,
        int height,
        int qualityTier,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        if (width <= 0 || height <= 0 || rgbaFrame.Length < width * height * 4) return null;

        var targetCrf = qualityTier switch
        {
            <= 3 => 30,
            <= 5 => 26,
            <= 7 => 23,
            _ => 20,
        };

        Process? proc;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            if (!EnsureProcessLocked(width, height, targetCrf)) return null;
            proc = _process;
        }

        if (proc is null) return null;

        try
        {
            await proc.StandardInput.BaseStream.WriteAsync(rgbaFrame[..(width * height * 4)], cancellationToken).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            // Because x264 emits SPS+PPS+IDR/Slice with -tune zerolatency -bf 0, the access unit is flushed immediately;
            // wait briefly for the stdout reader to push the completed picture.
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(120);
            try
            {
                await _unitAvailable.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // x264 holds the very last picture's start-code boundary until the next frame begins; emit pending buffer cleanly.
                EmitPendingUnit();
            }

            if (_readyUnits.TryDequeue(out var unit))
            {
                return unit;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            Reset();
            return null;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            StopProcessLocked();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            StopProcessLocked();
        }

        _unitAvailable.Dispose();
    }

    private bool EnsureProcessLocked(int width, int height, int crf)
    {
        if (_process is { HasExited: false } && _width == width && _height == height && _crf == crf)
        {
            return true;
        }

        StopProcessLocked();

        var bin = FindFfmpegBinary();
        if (bin is null) return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = bin,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("rawvideo");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("rgba");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"{width}x{height}"));
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add("60");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("pipe:0");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libx264");
            psi.ArgumentList.Add("-preset");
            psi.ArgumentList.Add("ultrafast");
            psi.ArgumentList.Add("-tune");
            psi.ArgumentList.Add("zerolatency");
            psi.ArgumentList.Add("-profile:v");
            psi.ArgumentList.Add("baseline");
            psi.ArgumentList.Add("-level");
            psi.ArgumentList.Add("4.1");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add("120");
            psi.ArgumentList.Add("-keyint_min");
            psi.ArgumentList.Add("60");
            psi.ArgumentList.Add("-bf");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-crf");
            psi.ArgumentList.Add(crf.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-maxrate");
            psi.ArgumentList.Add("6000k");
            psi.ArgumentList.Add("-bufsize");
            psi.ArgumentList.Add("12000k");
            psi.ArgumentList.Add("-x264-params");
            psi.ArgumentList.Add("repeat-headers=1:aud=1");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("h264");
            psi.ArgumentList.Add("pipe:1");

            var proc = Process.Start(psi);
            if (proc is null) return false;

            _process = proc;
            _width = width;
            _height = height;
            _crf = crf;
            _splitter.Reset();
            while (_readyUnits.TryDequeue(out _)) { }

            _ = proc.StandardError.ReadToEndAsync();
            _stdoutPump = Task.Run(() => PumpStdoutAsync(proc));
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private async Task PumpStdoutAsync(Process proc)
    {
        var buf = new byte[64 * 1024];
        try
        {
            var stream = proc.StandardOutput.BaseStream;
            while (true)
            {
                var read = await stream.ReadAsync(buf).ConfigureAwait(false);
                if (read <= 0) break;
                lock (_splitter)
                {
                    _splitter.Append(buf.AsSpan(0, read), EnqueueUnit);
                }
            }

            lock (_splitter)
            {
                _splitter.Flush(EnqueueUnit);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void EmitPendingUnit()
    {
        lock (_splitter)
        {
            _splitter.Flush(EnqueueUnit);
        }
    }

    private void EnqueueUnit(ReadOnlySpan<byte> unit, bool isKeyFrame)
    {
        if (unit.IsEmpty) return;
        _readyUnits.Enqueue((unit.ToArray(), isKeyFrame));
        try { _unitAvailable.Release(); } catch (ObjectDisposedException) { }
    }

    private void StopProcessLocked()
    {
        var proc = _process;
        _process = null;
        _width = 0;
        _height = 0;
        if (proc is null) return;

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(500);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            proc.Dispose();
        }
    }
}
