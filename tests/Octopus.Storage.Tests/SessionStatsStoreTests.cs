using System.Runtime.InteropServices;
using Octopus.Core.Usage;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

[Collection("UnixPermissions")]
public sealed class SessionStatsStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-stats-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FixedAppPaths _paths;

    public SessionStatsStoreTests()
    {
        _paths = new FixedAppPaths(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Incremental_turn_upsert_persists_crash_safely_and_finalizes_exit_reason()
    {
        var t0 = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        using (var store = new SessionStatsStore(_paths))
        {
            Assert.Equal(Path.Combine(_paths.DataDirectory, "stats", "sessions.db"), store.DatabasePath);

            store.RecordTurn(new SessionTurnStatsUpdate
            {
                SessionId = "sess-1",
                ProjectId = "proj-a",
                AgentId = "claude",
                AccountId = "acc-team",
                Model = "claude-opus-4-5",
                Timestamp = t0,
                DurationMsDelta = 4200,
                InputTokensDelta = 1500,
                OutputTokensDelta = 500,
                CachedTokensDelta = 300,
                ThoughtTokensDelta = 200,
                TotalTokensDelta = 2500,
                EstimatedCostUsdTotal = 0.15,
                ToolCallsDeltaByCategory = new Dictionary<string, int> { ["read"] = 2, ["execute"] = 1 },
                FailedToolCallsDelta = 0,
                TurnCountDelta = 1,
            });

            store.RecordTurn(new SessionTurnStatsUpdate
            {
                SessionId = "sess-1",
                ProjectId = "proj-a",
                AgentId = "claude",
                Model = "claude-opus-4-5",
                Timestamp = t0.AddMinutes(3),
                DurationMsDelta = 8100,
                InputTokensDelta = 3000,
                OutputTokensDelta = 1200,
                CachedTokensDelta = 1000,
                ThoughtTokensDelta = 400,
                TotalTokensDelta = 5600,
                EstimatedCostUsdTotal = 0.42,
                ToolCallsDeltaByCategory = new Dictionary<string, int> { ["read"] = 1, ["edit"] = 3 },
                FailedToolCallsDelta = 1,
                TurnCountDelta = 1,
                RetryCountDelta = 1,
            });
        }

        // Simulate crash recovery: reopen a new store instance without calling FinalizeSession.
        using (var reopened = new SessionStatsStore(_paths))
        {
            var recovered = reopened.GetBySessionId("sess-1");
            Assert.NotNull(recovered);
            Assert.Equal("proj-a", recovered.ProjectId);
            Assert.Equal("claude", recovered.AgentId);
            Assert.Equal("acc-team", recovered.AccountId);
            Assert.Equal("claude-opus-4-5", recovered.Model);
            Assert.Equal(t0, recovered.StartedAt);
            Assert.Null(recovered.EndedAt);
            Assert.Equal(SessionExitReasons.Active, recovered.ExitReason);
            Assert.Equal(12300, recovered.DurationMs);
            Assert.Equal(4500, recovered.InputTokens);
            Assert.Equal(1700, recovered.OutputTokens);
            Assert.Equal(1300, recovered.CachedTokens);
            Assert.Equal(600, recovered.ThoughtTokens);
            Assert.Equal(8100, recovered.TotalTokens);
            Assert.Equal(0.42, recovered.EstimatedCostUsd!.Value, 4);
            Assert.Equal(7, recovered.TotalToolCalls);
            Assert.Equal(1, recovered.FailedToolCalls);
            Assert.Equal(2, recovered.TurnCount);
            Assert.Equal(1, recovered.RetryCount);

            var cats = recovered.GetToolCountsByCategory();
            Assert.Equal(3, cats["read"]);
            Assert.Equal(1, cats["execute"]);
            Assert.Equal(3, cats["edit"]);

            var endedAt = t0.AddMinutes(5);
            reopened.FinalizeSession("sess-1", endedAt, SessionExitReasons.Completed);

            var finalized = reopened.GetBySessionId("sess-1");
            Assert.NotNull(finalized);
            Assert.Equal(endedAt, finalized.EndedAt);
            Assert.Equal(SessionExitReasons.Completed, finalized.ExitReason);
        }
    }

    [Fact]
    public void Query_by_project_and_batch_lookup_return_ordered_matching_records()
    {
        var t0 = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
        using var store = new SessionStatsStore(_paths);

        store.Upsert(new SessionStatsRecord
        {
            SessionId = "s-p1-old",
            ProjectId = "proj-1",
            AgentId = "claude",
            StartedAt = t0,
            UpdatedAt = t0.AddMinutes(1),
            DurationMs = 1000,
            TotalTokens = 1000,
            ExitReason = SessionExitReasons.Completed,
        });
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "s-p2",
            ProjectId = "proj-2",
            AgentId = "codex",
            StartedAt = t0,
            UpdatedAt = t0.AddMinutes(5),
            DurationMs = 2000,
            TotalTokens = 2000,
            ExitReason = SessionExitReasons.Cancelled,
        });
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "s-p1-new",
            ProjectId = "proj-1",
            AgentId = "claude",
            StartedAt = t0,
            UpdatedAt = t0.AddMinutes(10),
            DurationMs = 3000,
            TotalTokens = 3000,
            ExitReason = SessionExitReasons.Error,
        });

        var proj1 = store.QueryByProject("proj-1");
        Assert.Equal(["s-p1-new", "s-p1-old"], proj1.Select(r => r.SessionId));

        var batch = store.GetBySessionIds(["s-p1-old", "s-p2", "missing"]);
        Assert.Equal(2, batch.Count);
        Assert.Equal(SessionExitReasons.Cancelled, batch["s-p2"].ExitReason);
        Assert.Equal(SessionExitReasons.Completed, batch["s-p1-old"].ExitReason);
    }

    [Fact]
    public void Retention_pruning_enforces_92_day_ttl_and_lru_max_entries()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        using var store = new SessionStatsStore(_paths, retentionDays: 92, maxEntries: 3);

        // Older than 92 days -> pruned by TTL.
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "expired-93d",
            ProjectId = "proj",
            AgentId = "claude",
            StartedAt = now.AddDays(-93),
            UpdatedAt = now.AddDays(-93),
            ExitReason = SessionExitReasons.Completed,
        });

        // Within 92 days, 4 entries -> oldest-updated entry is pruned by LRU (maxEntries = 3).
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "within-91d-oldest",
            ProjectId = "proj",
            AgentId = "claude",
            StartedAt = now.AddDays(-91),
            UpdatedAt = now.AddDays(-91),
            ExitReason = SessionExitReasons.Completed,
        });
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "keep-1",
            ProjectId = "proj",
            AgentId = "claude",
            StartedAt = now.AddDays(-10),
            UpdatedAt = now.AddDays(-10),
            ExitReason = SessionExitReasons.Completed,
        });
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "keep-2",
            ProjectId = "proj",
            AgentId = "claude",
            StartedAt = now.AddDays(-5),
            UpdatedAt = now.AddDays(-5),
            ExitReason = SessionExitReasons.Completed,
        });
        store.Upsert(new SessionStatsRecord
        {
            SessionId = "keep-3",
            ProjectId = "proj",
            AgentId = "claude",
            StartedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1),
            ExitReason = SessionExitReasons.Active,
        });

        var deleted = store.Prune(now);
        Assert.True(deleted >= 1);
        Assert.Null(store.GetBySessionId("expired-93d"));
        Assert.Null(store.GetBySessionId("within-91d-oldest"));
        Assert.Equal(["keep-3", "keep-2", "keep-1"], store.QueryRecent().Select(r => r.SessionId));
    }

    [Fact]
    public void Unix_permissions_on_stats_dir_and_sqlite_files_are_0700_and_0600()
    {
        if (OperatingSystem.IsWindows()) return;

        var previousUmask = umask(0x12);
        try
        {
            const UnixFileMode expectedDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            const UnixFileMode expectedFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using var store = new SessionStatsStore(_paths);
            store.Upsert(new SessionStatsRecord
            {
                SessionId = "perm-1",
                AgentId = "claude",
                StartedAt = DateTimeOffset.UtcNow,
                TotalTokens = 123,
            });

            var statsDir = Path.GetDirectoryName(store.DatabasePath)!;
            Assert.Equal(expectedDirMode, File.GetUnixFileMode(statsDir));
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(store.DatabasePath));
        }
        finally
        {
            umask(previousUmask);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int umask(int mask);
}
