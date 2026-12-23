using System.Text.Json;
using Octopus.Platform;

namespace Octopus.Agents.Jobs;

/// <summary>Keeps the finished changes in <c>agent-jobs.json</c>, so that earlier versions can be named and restored.</summary>
public sealed class AgentJobHistory(IAppPaths paths)
{
    private const string FileName = "agent-jobs.json";
    private const int MaxRecords = 300;

    private readonly Lock _gate = new();
    private List<AgentJobRecord>? _records;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<AgentJobRecord> Of(string agentId)
    {
        lock (_gate)
        {
            return [.. Load().Where(r => string.Equals(r.AgentId, agentId, StringComparison.OrdinalIgnoreCase)).Reverse()];
        }
    }

    public void Add(AgentJobState job)
    {
        lock (_gate)
        {
            var records = Load();
            records.Add(new AgentJobRecord
            {
                AgentId = job.AgentId,
                Kind = job.Kind,
                Succeeded = job.Status == AgentJobStatus.Succeeded,
                Failure = job.Failure,
                FromVersion = job.FromVersion,
                ToVersion = job.ResultVersion ?? job.Request.TargetVersion,
                FinishedAt = job.FinishedAt ?? job.QueuedAt,
            });
            if (records.Count > MaxRecords) records.RemoveRange(0, records.Count - MaxRecords);
            Save(records);
        }
    }

    private List<AgentJobRecord> Load()
    {
        if (_records is not null) return _records;
        _records = [];
        try
        {
            var path = Path.Combine(paths.DataDirectory, FileName);
            if (File.Exists(path)
                && JsonSerializer.Deserialize(File.ReadAllText(path), AgentJsonContext.Default.AgentJobHistoryDocument)?.Records is { } saved)
            {
                _records = [.. saved.Where(r => r is not null)];
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged history starts over; nothing depends on it.
        }
        return _records;
    }

    private void Save(List<AgentJobRecord> records)
    {
        try
        {
            Directory.CreateDirectory(paths.DataDirectory);
            var path = Path.Combine(paths.DataDirectory, FileName);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new AgentJobHistoryDocument { Records = records }, AgentJsonContext.Default.AgentJobHistoryDocument));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The change itself succeeded; only its record is lost.
        }
    }
}
