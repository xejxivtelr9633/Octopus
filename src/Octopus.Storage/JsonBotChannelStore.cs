using System.Text.Json;
using Octopus.Core.Bots.Channels;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>
/// Persists per-channel runtime state in <c>&lt;DataDirectory&gt;/bot-channels/&lt;bindingId&gt;.json</c>.
/// Regular state updates are debounced; critical updates (pending final outbound messages) flush immediately.
/// </summary>
public sealed class JsonBotChannelStore(IAppPaths paths) : IBotChannelStore, IDisposable
{
    public const int MaxDedupEntries = 5000;
    public static readonly TimeSpan DedupWindow = TimeSpan.FromHours(24);
    public const int MaxAuditEntries = 500;
    public const int MaxAuditSummaryChars = 80;
    private const long WriteDelayMs = 300;

    private readonly string _dir = Path.Combine(paths.DataDirectory, "bot-channels");
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private readonly Dictionary<string, BotChannelStateDocument> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private Timer? _timer;
    private bool _disposed;

    public Exception? LastError { get; private set; }

    public const string CredentialsBundleKey = "credentials";

    public static string SecretServiceName(string bindingId) => $"Octopus/bot-channels/{ValidateBindingId(bindingId)}";

    public static Task<string?> GetSecretAsync(ISecretStore secrets, string bindingId, string key, CancellationToken ct = default) =>
        secrets.GetAsync(SecretServiceName(bindingId), key, ct);

    public static Task SetSecretAsync(ISecretStore secrets, string bindingId, string key, string value, CancellationToken ct = default) =>
        secrets.SetAsync(SecretServiceName(bindingId), key, value, ct);

    public static Task DeleteSecretAsync(ISecretStore secrets, string bindingId, string key, CancellationToken ct = default) =>
        secrets.DeleteAsync(SecretServiceName(bindingId), key, ct);

    /// <summary>Saves all credentials for a channel binding as a single JSON bundle under one secret key for clean deletion.</summary>
    public static Task SaveCredentialsBundleAsync(
        ISecretStore secrets,
        string bindingId,
        IReadOnlyDictionary<string, string> values,
        CancellationToken ct = default)
    {
        var obj = new System.Text.Json.Nodes.JsonObject();
        foreach (var (k, v) in values)
        {
            if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
            {
                obj[k] = v;
            }
        }
        if (obj.Count == 0)
        {
            return DeleteCredentialsBundleAsync(secrets, bindingId, ct);
        }
        return secrets.SetAsync(SecretServiceName(bindingId), CredentialsBundleKey, obj.ToJsonString(), ct);
    }

    /// <summary>Loads the single-key JSON credential bundle for a channel binding.</summary>
    public static async Task<Dictionary<string, string>> LoadCredentialsBundleAsync(
        ISecretStore secrets,
        string bindingId,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? raw;
        try
        {
            raw = await secrets.GetAsync(SecretServiceName(bindingId), CredentialsBundleKey, ct).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return result;
        }
        if (string.IsNullOrWhiteSpace(raw)) return result;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(raw) is System.Text.Json.Nodes.JsonObject obj)
            {
                foreach (var (k, v) in obj)
                {
                    if (v is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<string>(out var s))
                    {
                        result[k] = s;
                    }
                }
            }
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>Deletes the single-key JSON credential bundle (and any legacy known keys if provided).</summary>
    public static async Task DeleteCredentialsBundleAsync(
        ISecretStore secrets,
        string bindingId,
        CancellationToken ct = default,
        IEnumerable<string>? legacyKeys = null)
    {
        var service = SecretServiceName(bindingId);
        try { await secrets.DeleteAsync(service, CredentialsBundleKey, ct).ConfigureAwait(false); }
        catch (NotSupportedException) { }
        if (legacyKeys is not null)
        {
            foreach (var key in legacyKeys)
            {
                if (string.IsNullOrWhiteSpace(key) || string.Equals(key, CredentialsBundleKey, StringComparison.Ordinal)) continue;
                try { await secrets.DeleteAsync(service, key, ct).ConfigureAwait(false); }
                catch (NotSupportedException) { }
            }
        }
    }

    public BotChannelStateDocument Read(string bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return new BotChannelStateDocument();
        lock (_gate)
        {
            return GetOrLoadLocked(bindingId.Trim()).Copy();
        }
    }

    public BotChannelStateDocument Update(string bindingId, Action<BotChannelStateDocument> mutate, bool immediate = false)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return new BotChannelStateDocument();
        var id = bindingId.Trim();
        BotChannelStateDocument snapshot;
        bool writeNow;
        lock (_gate)
        {
            var doc = GetOrLoadLocked(id);
            mutate(doc);
            doc = Normalize(doc, id, DateTimeOffset.UtcNow);
            _cache[id] = doc;
            _dirty.Add(id);
            snapshot = doc.Copy();
            writeNow = immediate || _disposed;
            if (!writeNow)
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(TimeSpan.FromMilliseconds(WriteDelayMs), Timeout.InfiniteTimeSpan);
            }
        }

        if (writeNow)
        {
            WriteSingle(id, snapshot);
        }
        return snapshot;
    }

    public bool TryMarkSeen(string bindingId, string messageId, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(bindingId) || string.IsNullOrWhiteSpace(messageId)) return false;
        var id = bindingId.Trim();
        var msgId = messageId.Trim();
        var ts = now ?? DateTimeOffset.UtcNow;

        lock (_gate)
        {
            var doc = GetOrLoadLocked(id);
            PruneDedup(doc.DedupEntries, ts);
            if (doc.DedupEntries.Any(d => string.Equals(d.Id, msgId, StringComparison.Ordinal)))
            {
                return false;
            }
            doc.DedupEntries.Add(new ChannelDedupEntry { Id = msgId, SeenAt = ts });
            TrimDedupCount(doc.DedupEntries);
            _dirty.Add(id);
            if (!_disposed)
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(TimeSpan.FromMilliseconds(WriteDelayMs), Timeout.InfiniteTimeSpan);
            }
        }
        if (_disposed) WritePending();
        return true;
    }

    public void Delete(string bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return;
        var id = bindingId.Trim();
        lock (_writeGate)
        {
            lock (_gate)
            {
                _cache.Remove(id);
                _dirty.Remove(id);
            }
            try
            {
                var path = FilePath(id);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LastError = e;
            }
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        WritePending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        WritePending();
    }

    private void WriteSingle(string bindingId, BotChannelStateDocument snapshot)
    {
        lock (_writeGate)
        {
            lock (_gate)
            {
                _dirty.Remove(bindingId);
            }
            try
            {
                UnixFile.EnsurePrivateDirectory(_dir);
                AtomicFile.WriteJson(FilePath(bindingId), snapshot, OctopusJsonContext.FileTypeInfo<BotChannelStateDocument>());
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
                lock (_gate)
                {
                    _dirty.Add(bindingId);
                }
            }
        }
    }

    private void WritePending()
    {
        lock (_writeGate)
        {
            List<(string Id, BotChannelStateDocument Snapshot)>? batch = null;
            lock (_gate)
            {
                if (_dirty.Count == 0) return;
                batch = new List<(string, BotChannelStateDocument)>(_dirty.Count);
                foreach (var id in _dirty)
                {
                    if (_cache.TryGetValue(id, out var doc))
                    {
                        batch.Add((id, doc.Copy()));
                    }
                }
                _dirty.Clear();
            }

            foreach (var (id, snapshot) in batch)
            {
                try
                {
                    UnixFile.EnsurePrivateDirectory(_dir);
                    AtomicFile.WriteJson(FilePath(id), snapshot, OctopusJsonContext.FileTypeInfo<BotChannelStateDocument>());
                    LastError = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    LastError = e;
                    lock (_gate)
                    {
                        _dirty.Add(id);
                    }
                }
            }
        }
    }

    private BotChannelStateDocument GetOrLoadLocked(string bindingId)
    {
        if (_cache.TryGetValue(bindingId, out var cached))
        {
            return cached;
        }

        var path = FilePath(bindingId);
        BotChannelStateDocument doc;
        if (!File.Exists(path) || !AtomicFile.TryReadAllText(path, out var text))
        {
            doc = Normalize(null, bindingId, DateTimeOffset.UtcNow);
        }
        else
        {
            try
            {
                doc = Normalize(
                    JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<BotChannelStateDocument>()),
                    bindingId,
                    DateTimeOffset.UtcNow);
            }
            catch (JsonException)
            {
                AtomicFile.Quarantine(path);
                doc = Normalize(null, bindingId, DateTimeOffset.UtcNow);
            }
        }

        _cache[bindingId] = doc;
        return doc;
    }

    private string FilePath(string bindingId)
    {
        var validId = ValidateBindingId(bindingId);
        return Path.Combine(_dir, $"{validId}.json");
    }

    public static string ValidateBindingId(string bindingId)
    {
        var id = (bindingId ?? "").Trim();
        if (id.Length == 0 || id.Length > 64)
        {
            throw new ArgumentException($"Invalid channel binding id \"{bindingId}\".", nameof(bindingId));
        }
        foreach (var ch in id)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
            {
                throw new ArgumentException($"Invalid character '{ch}' in channel binding id \"{bindingId}\".", nameof(bindingId));
            }
        }
        return id;
    }

    public static BotChannelStateDocument Normalize(BotChannelStateDocument? doc, string bindingId, DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        doc ??= new BotChannelStateDocument();
        doc.Version = Math.Max(1, doc.Version);
        doc.BindingId = bindingId.Trim();
        doc.Conversations ??= [];
        doc.DedupEntries ??= [];
        doc.PendingOutbound ??= [];
        doc.PluginState ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        doc.AuditLog ??= [];

        HashSet<string> seenConvs = [with(StringComparer.Ordinal)];
        doc.Conversations.RemoveAll(c => c is null || string.IsNullOrWhiteSpace(c.Key) || !seenConvs.Add(c.Key.Trim()));
        foreach (var conv in doc.Conversations)
        {
            conv.Key = conv.Key.Trim();
            conv.Type = string.IsNullOrWhiteSpace(conv.Type) ? "dm" : conv.Type.Trim().ToLowerInvariant();
            conv.Title = string.IsNullOrWhiteSpace(conv.Title) ? conv.Key : conv.Title.Trim();
            conv.ChatId = conv.ChatId?.Trim() ?? "";
        }

        PruneDedup(doc.DedupEntries, ts);
        HashSet<string> seenDedup = [with(StringComparer.Ordinal)];
        doc.DedupEntries.RemoveAll(d => d is null || string.IsNullOrWhiteSpace(d.Id) || !seenDedup.Add(d.Id.Trim()));
        TrimDedupCount(doc.DedupEntries);

        HashSet<string> seenOps = [with(StringComparer.Ordinal)];
        doc.PendingOutbound.RemoveAll(p => p is null || string.IsNullOrWhiteSpace(p.OperationId) || !seenOps.Add(p.OperationId.Trim()));

        doc.AuditLog.RemoveAll(a => a is null);
        foreach (var entry in doc.AuditLog)
        {
            entry.Kind = entry.Kind?.Trim() ?? "";
            if (!string.IsNullOrEmpty(entry.Summary))
            {
                entry.Summary = ChannelSecretRedactor.Redact(entry.Summary);
                if (entry.Summary.Length > MaxAuditSummaryChars)
                {
                    entry.Summary = entry.Summary[..MaxAuditSummaryChars];
                }
            }
        }
        if (doc.AuditLog.Count > MaxAuditEntries)
        {
            doc.AuditLog.RemoveRange(0, doc.AuditLog.Count - MaxAuditEntries);
        }

        return doc;
    }

    private static void PruneDedup(List<ChannelDedupEntry> entries, DateTimeOffset now)
    {
        var cutoff = now - DedupWindow;
        entries.RemoveAll(d => d is null || d.SeenAt < cutoff);
    }

    private static void TrimDedupCount(List<ChannelDedupEntry> entries)
    {
        if (entries.Count > MaxDedupEntries)
        {
            entries.RemoveRange(0, entries.Count - MaxDedupEntries);
        }
    }
}
