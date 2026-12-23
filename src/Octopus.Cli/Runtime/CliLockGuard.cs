using System.Text;

namespace Octopus.Cli.Runtime;

/// <summary>Information recorded in <c>&lt;DataDirectory&gt;/.lock</c> so desktop and CLI daemon recognize each other.</summary>
internal sealed record LockHolderInfo(int? Pid, string Role);

/// <summary>
/// Holds an OS-level exclusive file lock on <c>&lt;DataDirectory&gt;/.lock</c>, compatible with Octopus Desktop's
/// <c>SingleInstanceGuard</c>. Pure client commands do not acquire this lock; only <c>octopus daemon run</c>
/// (and offline store mutations) acquire it.
/// </summary>
internal sealed class CliLockGuard : IDisposable
{
    public const string LockFileName = ".lock";
    public const string DaemonRole = "cli-daemon";
    public const string DesktopRole = "desktop";

    private FileStream? _stream;

    private CliLockGuard(FileStream stream, string path)
    {
        _stream = stream;
        Path = path;
    }

    public string Path { get; }

    public static bool TryAcquire(string dataDirectory, out CliLockGuard? guard, out LockHolderInfo? holder)
    {
        Directory.CreateDirectory(dataDirectory);
        var lockPath = System.IO.Path.Combine(dataDirectory, LockFileName);

        try
        {
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                stream.SetLength(0);
                var payload = Encoding.UTF8.GetBytes($"pid={Environment.ProcessId}\nrole={DaemonRole}\n");
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
                try
                {
                    File.WriteAllBytes(lockPath + ".info", payload);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                guard = new CliLockGuard(stream, lockPath);
                holder = null;
                return true;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (IOException)
        {
            guard = null;
            holder = ReadHolderBestEffort(lockPath);
            return false;
        }
    }

    public static LockHolderInfo? ReadHolderBestEffort(string lockPath)
    {
        var infoPath = lockPath + ".info";
        foreach (var candidate in new[] { infoPath, lockPath })
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var text = reader.ReadToEnd();
                int? pid = null;
                var role = DesktopRole;
                foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (rawLine.StartsWith("pid=", StringComparison.OrdinalIgnoreCase) && int.TryParse(rawLine[4..], out var parsedPid))
                    {
                        pid = parsedPid;
                    }
                    else if (rawLine.StartsWith("role=", StringComparison.OrdinalIgnoreCase))
                    {
                        role = rawLine[5..].Trim();
                    }
                    else if (pid is null && int.TryParse(rawLine, out var legacyPid))
                    {
                        pid = legacyPid;
                    }
                }
                return new LockHolderInfo(pid, role);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return new LockHolderInfo(null, "unknown");
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is null)
        {
            return;
        }
        try
        {
            var infoPath = Path + ".info";
            if (File.Exists(infoPath))
            {
                File.Delete(infoPath);
            }
        }
        catch
        {
        }
        stream.Dispose();
    }
}
