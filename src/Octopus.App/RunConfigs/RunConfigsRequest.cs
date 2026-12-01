using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Octopus.App.RunConfigs;

public sealed class RunConfigsRequestedEventArgs(RoutedEvent routedEvent, Control anchor, string? workspaceId = null)
    : RoutedEventArgs(routedEvent)
{
    public Control Anchor { get; } = anchor;
    public string? WorkspaceId { get; } = workspaceId;
}

/// <summary>
/// Raised by a project/workspace button to open the Run/Test Configurations popover anchored to it.
/// </summary>
public static class RunConfigsRequest
{
    public static readonly RoutedEvent<RunConfigsRequestedEventArgs> RequestedEvent =
        RoutedEvent.Register<Control, RunConfigsRequestedEventArgs>("RunConfigsRequested", RoutingStrategies.Bubble);

    public static void Raise(Control anchor, string? workspaceId = null) =>
        anchor.RaiseEvent(new RunConfigsRequestedEventArgs(RequestedEvent, anchor, workspaceId));
}
