using Octopus.Core.Agents;

namespace Octopus.Agents.Jobs;

public enum AgentJobKind
{
    Install,
    Update,
    /// <summary>Replace the installed version with a chosen one.</summary>
    Switch,
    Remove,
}

public enum AgentJobStatus
{
    /// <summary>Waiting for a job of the same package manager, or for a free slot.</summary>
    Queued,
    Running,
    /// <summary>Stopped until the user decides how to get past the missing rights.</summary>
    NeedsAdmin,
    Succeeded,
    Failed,
    Cancelled,
}

public enum AgentJobStep
{
    Waiting,
    /// <summary>Making sure that what the user agreed to still is what would run.</summary>
    Checking,
    Running,
    /// <summary>Running the installed program to see that it works and which version it is.</summary>
    Verifying,
}

public enum AgentJobFailure
{
    None,
    /// <summary>The command ended with an error; <see cref="AgentJobState.Detail"/> has the line that says why.</summary>
    Command,
    /// <summary>The command could not reach the download server.</summary>
    Network,
    TimedOut,
    /// <summary>The installation or the command changed between the user's decision and the start.</summary>
    Changed,
    /// <summary>The command succeeded, but no working copy was found afterwards.</summary>
    NotFound,
    VersionUnavailable,
    NoIncrease,
    BelowTarget,
    /// <summary>Another version than the requested one is installed.</summary>
    WrongVersion,
    /// <summary>The program still is there after it was removed.</summary>
    StillPresent,
    /// <summary>Octopus itself failed; <see cref="AgentJobState.Detail"/> has the message.</summary>
    Unexpected,
}

/// <summary>What to run, for whom, and how to tell that it worked. The user has already agreed to <see cref="Plan"/>.</summary>
public sealed record AgentJobRequest(AgentDefinition Definition, AgentJobKind Kind, AgentInstallPlan Plan)
{
    /// <summary>The copy that is updated, switched or removed; null for a new installation.</summary>
    public AgentInstallation? Installation { get; init; }

    /// <summary>The version the user was promised; null when it is not known.</summary>
    public string? TargetVersion { get; init; }

    /// <summary>The user agreed to run it with administrator rights.</summary>
    public bool Elevated { get; init; }

    /// <summary>
    /// A new copy in a chosen folder: verification looks for a copy below it, because an older one may come first on PATH.
    /// </summary>
    public string? Directory { get; init; }

    /// <summary>
    /// Runs right before the command. Returns the plan to run, or null when it no longer is the one the user agreed to.
    /// </summary>
    public Func<CancellationToken, Task<AgentInstallPlan?>>? Prepare { get; init; }

    /// <summary>Runs after a verified success with the installed copy (null after a removal), before the job counts as done.</summary>
    public Func<AgentInstallation?, CancellationToken, Task>? Completed { get; init; }
}

/// <summary>A snapshot of one job. A new one is made for every change.</summary>
public sealed record AgentJobState
{
    public required int Id { get; init; }
    public required AgentJobRequest Request { get; init; }
    public required AgentJobStatus Status { get; init; }
    public AgentJobStep Step { get; init; }
    /// <summary>Jobs in one lane run one after another: npm must not write to the same folder twice at a time.</summary>
    public required string Lane { get; init; }
    public required DateTimeOffset QueuedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public AgentJobFailure Failure { get; init; }
    public int? ExitCode { get; init; }
    public string? Detail { get; init; }
    /// <summary>The version found after the job.</summary>
    public string? ResultVersion { get; init; }
    /// <summary>The last line of output, for a one-line display.</summary>
    public string? LastLine { get; init; }

    public string AgentId => Request.Definition.Id;
    public AgentJobKind Kind => Request.Kind;
    public string? FromVersion => Request.Installation?.Version;
    public bool IsActive => Status is AgentJobStatus.Queued or AgentJobStatus.Running;
    public bool NeedsAttention => Status is AgentJobStatus.Failed or AgentJobStatus.NeedsAdmin;
    public bool IsFinished => Status is AgentJobStatus.Succeeded or AgentJobStatus.Failed or AgentJobStatus.Cancelled;
}

/// <summary>Runs a command the user has to take part in (a sudo password, a script's questions).</summary>
public interface IAgentJobTerminal
{
    /// <summary>The exit code, or null when the user closed the terminal or it could not be shown.</summary>
    Task<int?> RunAsync(AgentJobState job, AgentCommand command, CancellationToken cancellationToken);
}

/// <summary>
/// The one place that installs, updates, switches and removes agents. It outlives the page that started a job, so
/// closing Settings loses neither progress nor the result.
/// </summary>
public interface IAgentJobQueue
{
    /// <summary>The latest job of each agent since the app started, oldest first.</summary>
    IReadOnlyList<AgentJobState> Jobs { get; }

    /// <summary>Raised on any thread after a job changed, at most a few times a second for output.</summary>
    event EventHandler? Changed;

    AgentJobState? Find(string agentId);

    /// <summary>The output of a job so far.</summary>
    IReadOnlyList<string> Log(int jobId);

    /// <summary>
    /// Adds a job and returns its id. An agent has one job at a time: while one is queued or running, its id is returned
    /// instead. A plan that needs administrator rights the user has not agreed to waits as <see cref="AgentJobStatus.NeedsAdmin"/>.
    /// </summary>
    int Enqueue(AgentJobRequest request);

    void Cancel(int jobId);

    /// <summary>Forgets a job that has ended or waits for a decision, so that the agent no longer asks for attention.</summary>
    void Dismiss(int jobId);

    /// <summary>Completes when the job has ended or waits for the user; at once when it is unknown.</summary>
    Task<AgentJobState?> WaitAsync(int jobId, CancellationToken cancellationToken = default);

    /// <summary>Earlier changes of an agent, newest first, including those from before the app started.</summary>
    IReadOnlyList<AgentJobRecord> History(string agentId);
}

/// <summary>One finished change. The output is not kept: it can contain paths and addresses, and it is long.</summary>
public sealed class AgentJobRecord
{
    public string AgentId { get; set; } = "";
    public AgentJobKind Kind { get; set; }
    public bool Succeeded { get; set; }
    public AgentJobFailure Failure { get; set; }
    public string? FromVersion { get; set; }
    public string? ToVersion { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
}

/// <summary>The content of agent-jobs.json.</summary>
public sealed class AgentJobHistoryDocument
{
    public List<AgentJobRecord> Records { get; set; } = [];
}
