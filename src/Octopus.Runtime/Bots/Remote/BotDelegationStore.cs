using System.Text.Json;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Storage;

namespace Octopus.App.Bots.Remote;

/// <summary>
/// Thread-safe, crash-safe JSON persistence store for cross-host Bot delegation grants, tasks, and immutable
/// audit entries. Stored at <c>bot-delegations.json</c> under <see cref="IAppPaths.DataDirectory"/>.
/// </summary>
public sealed class BotDelegationStore
{
    public const string FileName = "bot-delegations.json";
    private const int MaxTasks = 500;
    private const int MaxAuditEntries = 2000;

    private readonly string _filePath;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly BotDelegationsDocument _document;

    public BotDelegationStore(IAppPaths paths, TimeProvider? time = null)
        : this(Path.Combine(paths.DataDirectory, FileName), time)
    {
    }

    public BotDelegationStore(string filePath, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Delegation store path must not be empty.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
        _time = time ?? TimeProvider.System;
        _document = LoadFromDisk();
    }

    public string FilePath => _filePath;

    public event EventHandler? Changed;

    public IReadOnlyList<BotDelegationGrant> ListGrants(bool includeInactive = false)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var query = includeInactive
                ? _document.Grants
                : _document.Grants.Where(g => g.IsActiveAt(now));
            return query.OrderByDescending(g => g.CreatedAt).Select(CloneGrant).ToList();
        }
    }

    public BotDelegationGrant? FindMatchingGrant(
        string sourceHostId,
        string sourceBotId,
        string targetHostId,
        string targetBotId,
        BotDelegationScope scope,
        DateTimeOffset now,
        string? localDeviceId = null)
    {
        lock (_gate)
        {
            var match = _document.Grants.FirstOrDefault(g =>
                g.Matches(sourceHostId, sourceBotId, targetHostId, targetBotId, scope, now, localDeviceId));
            return match is null ? null : CloneGrant(match);
        }
    }

    public BotDelegationGrant AddGrant(BotDelegationGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var stored = CloneGrant(grant);
        lock (_gate)
        {
            _document.Grants.Add(stored);
            SaveToDiskLocked();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return CloneGrant(stored);
    }

    public BotDelegationGrant? RevokeGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
        {
            return null;
        }

        BotDelegationGrant? updated = null;
        lock (_gate)
        {
            var existing = _document.Grants.FirstOrDefault(g => string.Equals(g.Id, grantId, StringComparison.Ordinal));
            if (existing is null || existing.RevokedAt is not null)
            {
                return null;
            }

            existing.RevokedAt = _time.GetUtcNow();
            SaveToDiskLocked();
            updated = CloneGrant(existing);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public void SaveTask(BotDelegationTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var copy = CloneTask(task);
        lock (_gate)
        {
            var index = _document.Tasks.FindIndex(t => string.Equals(t.TaskId, copy.TaskId, StringComparison.Ordinal));
            if (index >= 0)
            {
                _document.Tasks[index] = copy;
            }
            else
            {
                _document.Tasks.Add(copy);
                TrimTasksLocked();
            }

            SaveToDiskLocked();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public BotDelegationTask? GetTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        lock (_gate)
        {
            var found = _document.Tasks.FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.Ordinal));
            return found is null ? null : CloneTask(found);
        }
    }

    public IReadOnlyList<BotDelegationTask> ListTasks(string? sourceBotId = null, int limit = 50)
    {
        lock (_gate)
        {
            IEnumerable<BotDelegationTask> query = _document.Tasks;
            if (!string.IsNullOrWhiteSpace(sourceBotId))
            {
                query = query.Where(t => string.Equals(t.SourceBotId, sourceBotId, StringComparison.Ordinal));
            }

            return query
                .OrderByDescending(t => t.CreatedAt)
                .Take(Math.Clamp(limit, 1, MaxTasks))
                .Select(CloneTask)
                .ToList();
        }
    }

    public void AppendAudit(BotDelegationAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            _document.Audit.Add(entry);
            if (_document.Audit.Count > MaxAuditEntries)
            {
                _document.Audit.RemoveRange(0, _document.Audit.Count - MaxAuditEntries);
            }

            SaveToDiskLocked();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<BotDelegationAuditEntry> ListAudit(string? taskId = null, int limit = 100)
    {
        lock (_gate)
        {
            IEnumerable<BotDelegationAuditEntry> query = _document.Audit;
            if (!string.IsNullOrWhiteSpace(taskId))
            {
                query = query.Where(a => string.Equals(a.TaskId, taskId, StringComparison.Ordinal));
            }

            return query
                .OrderByDescending(a => a.Timestamp)
                .Take(Math.Clamp(limit, 1, MaxAuditEntries))
                .ToList();
        }
    }

    private void TrimTasksLocked()
    {
        if (_document.Tasks.Count <= MaxTasks)
        {
            return;
        }

        var overflow = _document.Tasks.Count - MaxTasks;
        _document.Tasks.RemoveRange(0, overflow);
    }

    private BotDelegationsDocument LoadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return new BotDelegationsDocument();
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new BotDelegationsDocument();
            }

            return JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotDelegationsDocument>())
                ?? new BotDelegationsDocument();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            QuarantineCorruptFile();
            return new BotDelegationsDocument();
        }
    }

    private void SaveToDiskLocked()
    {
        var directory = Path.GetDirectoryName(_filePath)!;
        if (!OperatingSystem.IsWindows())
        {
            UnixFile.EnsurePrivateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 32768,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tempPath, options))
            {
                JsonSerializer.Serialize(stream, _document, OctopusJsonContext.FileTypeInfo<BotDelegationsDocument>());
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private void QuarantineCorruptFile()
    {
        try
        {
            var stamp = _time.GetUtcNow().ToString("yyyyMMddHHmmss");
            var target = $"{_filePath}.corrupt-{stamp}";
            for (var n = 1; File.Exists(target); n++)
            {
                target = $"{_filePath}.corrupt-{stamp}-{n}";
            }

            File.Move(_filePath, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static BotDelegationGrant CloneGrant(BotDelegationGrant g) => new()
    {
        Id = g.Id,
        SourceHostId = g.SourceHostId,
        SourceBotId = g.SourceBotId,
        TargetHostId = g.TargetHostId,
        TargetBotId = g.TargetBotId,
        AllowedScope = g.AllowedScope,
        ScopeDescription = g.ScopeDescription,
        CreatedAt = g.CreatedAt,
        ExpiresAt = g.ExpiresAt,
        RevokedAt = g.RevokedAt,
        Note = g.Note,
    };

    private static BotDelegationTask CloneTask(BotDelegationTask t) => new()
    {
        TaskId = t.TaskId,
        SourceHostId = t.SourceHostId,
        SourceBotId = t.SourceBotId,
        SourceBotName = t.SourceBotName,
        SourceChatId = t.SourceChatId,
        TargetHostId = t.TargetHostId,
        TargetHostName = t.TargetHostName,
        TargetBotId = t.TargetBotId,
        TargetBotName = t.TargetBotName,
        TargetChatId = t.TargetChatId,
        Title = t.Title,
        Prompt = t.Prompt,
        Scope = t.Scope,
        ScopeDescription = t.ScopeDescription,
        Status = t.Status,
        CreatedAt = t.CreatedAt,
        StartedAt = t.StartedAt,
        CompletedAt = t.CompletedAt,
        RedactedReport = t.RedactedReport,
        Error = t.Error,
        AutoReturnDelivered = t.AutoReturnDelivered,
        GrantId = t.GrantId,
    };
}
