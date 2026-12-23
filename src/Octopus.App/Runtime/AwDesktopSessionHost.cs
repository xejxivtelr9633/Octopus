using Octopus.App.Collab;
using Octopus.Core.Projects;
using Octopus.Runtime;

namespace Octopus.App.Runtime;

/// <summary>
/// Desktop <see cref="IRuntimeSessionHost"/> decorator wrapping <see cref="Octopus.Runtime.Headless.HeadlessSessionHost"/>
/// so collaboration tools (<c>list_peers</c>, <c>read_session</c>, <c>send_message</c>, <c>cancel_task</c>)
/// see already-open desktop <see cref="AgentGui.Live.AwAcpSessionController"/> tabs instead of spawning a
/// duplicate headless ACP process for the same <see cref="ProjectItem"/>.
/// </summary>
public sealed class AwDesktopSessionHost(
    IRuntimeSessionHost inner,
    Func<AwWorkbenchRuntime?> runtimeProvider) : IRuntimeSessionHost
{
    private readonly IRuntimeSessionHost _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly Func<AwWorkbenchRuntime?> _runtimeProvider = runtimeProvider ?? throw new ArgumentNullException(nameof(runtimeProvider));

    public Func<Task>? CaptureForRelease(string itemId)
    {
        var desktopRelease = _runtimeProvider()?.TabRegistry.CaptureForRelease(itemId);
        var innerRelease = _inner.CaptureForRelease(itemId);
        if (desktopRelease is null && innerRelease is null)
        {
            return null;
        }

        return async () =>
        {
            if (desktopRelease is not null)
            {
                await desktopRelease().ConfigureAwait(false);
            }

            if (innerRelease is not null)
            {
                await innerRelease().ConfigureAwait(false);
            }
        };
    }

    public Task WaitForReleaseAsync(string itemId) => _inner.WaitForReleaseAsync(itemId);

    public async Task<SessionHandoffResult> TryReleaseIdleDesktopSessionAsync(
        string itemId,
        string? acpSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var runtime = _runtimeProvider();
        if (runtime is null)
        {
            return SessionHandoffResult.NotHeld;
        }

        var candidates = runtime.FindAgentSessionsForHandoff(itemId, acpSessionId);
        if (candidates.Count == 0)
        {
            return SessionHandoffResult.NotHeld;
        }

        // Check every candidate before releasing any transport so we never partially suspend an unrelated item
        // if another holder for the same ACP session id is actively mid-turn.
        foreach (var candidate in candidates)
        {
            if (candidate.IsBusyForHandoff())
            {
                return SessionHandoffResult.Busy;
            }
        }

        var overall = SessionHandoffResult.NotHeld;
        foreach (var candidate in candidates)
        {
            var result = await candidate.TryReleaseTransportForHandoffAsync(cancellationToken).ConfigureAwait(false);
            if (result == SessionHandoffResult.Busy)
            {
                return SessionHandoffResult.Busy;
            }

            if (result == SessionHandoffResult.Released)
            {
                overall = SessionHandoffResult.Released;
            }
        }

        return overall;
    }

    public bool IsSessionRunning(string itemId)
    {
        if (_runtimeProvider()?.FindAgentSession(itemId) is { } controller
            && (controller.IsBusy || controller.IsConnected))
        {
            return true;
        }

        return _inner.IsSessionRunning(itemId);
    }

    public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) =>
        _inner.GetOrCreateConversationTarget(project, item);

    public IAgentConversationTarget? FindConversationTarget(string itemId) =>
        _inner.FindConversationTarget(itemId);

    public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item)
    {
        if (_runtimeProvider()?.FindAgentSession(item.Id) is { } desktopController)
        {
            return desktopController;
        }

        return _inner.GetOrCreateCollabBridge(project, item);
    }

    public ICollabSessionBridge? FindCollabBridge(string itemId)
    {
        if (_runtimeProvider()?.FindAgentSession(itemId) is { } desktopController)
        {
            return desktopController;
        }

        return _inner.FindCollabBridge(itemId);
    }
}
