using System.Diagnostics;
using System.Globalization;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.RemoteDesktop.AwAUI.Video;

/// <summary>
/// Linux desktop H.264 Annex-B decoder backed by a long-lived <c>ffmpeg</c> pipe process when <c>ffmpeg</c> is
/// installed on the machine (uses VAAPI/SIMD libavcodec with zero bundled native dependencies).
/// </summary>
public sealed class FfmpegPipeH264Decoder : IOdpVideoDecoder
{
    private readonly Lock _gate = new();
    private Process? _process;
    private int _width;
    private int _height;
    private byte[] _frameBuf = [];
    private bool _disposed;

    public static bool IsAvailable()
    {
        if (!OperatingSystem.IsLinux()) return false;
        return File.Exists("/usr/bin/ffmpeg") || File.Exists("/usr/local/bin/ffmpeg");
    }

    public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        if (annexB.IsEmpty || expectedWidth <= 0 || expectedHeight <= 0) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (!EnsureProcessLocked(expectedWidth, expectedHeight)) return false;

            var proc = _process!;
            var frameBytes = expectedWidth * expectedHeight * 4;
            if (_frameBuf.Length != frameBytes) _frameBuf = new byte[frameBytes];

            try
            {
                proc.StandardInput.BaseStream.Write(annexB);
                proc.StandardInput.BaseStream.Flush();
                proc.StandardOutput.BaseStream.ReadExactly(_frameBuf, 0, frameBytes);

                var rowBytes = expectedWidth * 4;
                for (var y = 0; y < expectedHeight; y++)
                {
                    writeRow(y, _frameBuf.AsSpan(y * rowBytes, rowBytes));
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidOperationException)
            {
                StopProcessLocked();
                return false;
            }
        }
    }

    public void Reset()
    {
        lock (_gate) StopProcessLocked();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopProcessLocked();
        }
    }

    private bool EnsureProcessLocked(int width, int height)
    {
        if (_process is { HasExited: false } && _width == width && _height == height)
        {
            return true;
        }

        StopProcessLocked();
        var bin = File.Exists("/usr/bin/ffmpeg") ? "/usr/bin/ffmpeg" : "/usr/local/bin/ffmpeg";
        if (!File.Exists(bin)) return false;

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
            psi.ArgumentList.Add("-flags");
            psi.ArgumentList.Add("low_delay");
            psi.ArgumentList.Add("-fflags");
            psi.ArgumentList.Add("nobuffer");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("h264");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("pipe:0");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"scale={width}:{height}"));
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("rawvideo");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("rgba");
            psi.ArgumentList.Add("pipe:1");

            _process = Process.Start(psi);
            if (_process is null) return false;
            _ = _process.StandardError.ReadToEndAsync();
            _width = width;
            _height = height;
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void StopProcessLocked()
    {
        var p = _process;
        _process = null;
        _width = 0;
        _height = 0;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(500);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            p.Dispose();
        }
    }
}
