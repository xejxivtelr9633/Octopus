using System.ComponentModel;
using System.Diagnostics;

namespace Octopus.Platform;

/// <summary>
/// Disposes a <see cref="Process"/> together with the readers of its redirected standard streams.
/// <see cref="Process.Dispose()"/> closes the process handle but leaves the streams created for
/// <see cref="Process.StandardInput"/>, <see cref="Process.StandardOutput"/> and <see cref="Process.StandardError"/> open.
/// On Windows each of those is a named pipe handle (<c>dotnet_&lt;guid&gt;</c>), so a long-running parent that spawns many
/// short-lived children (git, probes, agent terminal commands) keeps two or three handles per child for its whole life and
/// accumulates millions of them. Call this once the readers and writers of those streams have finished or been abandoned.
/// </summary>
public static class ProcessDisposal
{
    /// <summary>Closes the redirected standard streams of <paramref name="process"/>; safe when they were not redirected or already closed.</summary>
    public static void CloseStreams(Process process)
    {
        try
        {
            if (process.StartInfo.RedirectStandardInput) process.StandardInput.Dispose();
        }
        catch (Exception e) when (IsBenign(e))
        {
        }
        try
        {
            if (process.StartInfo.RedirectStandardOutput) process.StandardOutput.Dispose();
        }
        catch (Exception e) when (IsBenign(e))
        {
        }
        try
        {
            if (process.StartInfo.RedirectStandardError) process.StandardError.Dispose();
        }
        catch (Exception e) when (IsBenign(e))
        {
        }
    }

    /// <summary>Closes the redirected standard streams and disposes <paramref name="process"/>.</summary>
    public static void Dispose(Process process)
    {
        CloseStreams(process);
        try
        {
            process.Dispose();
        }
        catch (Exception e) when (IsBenign(e))
        {
        }
    }

    private static bool IsBenign(Exception e) =>
        e is InvalidOperationException or ObjectDisposedException or IOException or Win32Exception or NotSupportedException;
}

/// <summary>
/// Declare right after a <c>using var process</c> that was started with redirected streams: a <c>using var</c> lease
/// disposes before the process's own <c>using var</c> in reverse declaration order, closing the pipes before the process
/// handle goes away.
/// </summary>
public sealed class ProcessStreamLease(Process? process) : IDisposable
{
    public void Dispose()
    {
        if (process is not null) ProcessDisposal.CloseStreams(process);
    }
}
