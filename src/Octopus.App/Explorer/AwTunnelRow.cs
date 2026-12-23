using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Ssh;

namespace Octopus.App.Explorer;

/// <summary>
/// One tunnel in the panel: its name and route, and what is wrong with it, if anything. The state is read from the run
/// itself each time, so a row can never claim a connection that is not there.
/// </summary>
public sealed partial class AwTunnelRow(TunnelSpec spec, TunnelRun? run = null, string? host = null) : ObservableObject
{
    public TunnelSpec Spec { get; } = spec;

    public TunnelStatus Status => run?.Status ?? TunnelStatus.Stopped;

    /// <summary>The switch: on while the tunnel is being connected, runs, or is being connected again.</summary>
    public bool IsOn => Status.IsActive;

    public bool IsRunning => Status.State == TunnelState.Running;

    public bool IsBusy => Status.State is TunnelState.Connecting or TunnelState.Reconnecting or TunnelState.Waiting;

    public bool IsFailed => Status.State == TunnelState.Failed;

    /// <summary>A connection through a running tunnel failed.</summary>
    public bool IsWarning => IsRunning && Status.Warning != TunnelWarning.None;

    [ObservableProperty]
    public partial bool IsLogOpen { get; set; }

    /// <summary>The name the person gave, or one made from where the tunnel leads.</summary>
    public string Title => string.IsNullOrWhiteSpace(Spec.Name)
        ? AppLangResources.Format(
            Spec.Kind == TunnelKind.Local ? AppLangResourceKind.TunnelsNameLocal : AppLangResourceKind.TunnelsNameRemote,
            Target)
        : Spec.Name.Trim();

    /// <summary>Which way connections go, with the places named; the bind address only when others can reach it.</summary>
    public string Route
    {
        get
        {
            var route = AppLangResources.Format(
                Spec.Kind == TunnelKind.Local ? AppLangResourceKind.TunnelsRouteLocal : AppLangResourceKind.TunnelsRouteRemote,
                Target,
                Spec.ListenPort);
            return SshTunnelCommand.IsLoopback(Spec.BindAddress) ? route : route + "  ·  " + Spec.BindAddress;
        }
    }

    /// <summary>The line under the route: what is going on when it is not simply running or stopped.</summary>
    public string? Message
    {
        get
        {
            var status = Status;
            return status.State switch
            {
                TunnelState.Connecting => AppLangResources.Get(AppLangResourceKind.TunnelsStatusConnecting),
                TunnelState.Reconnecting =>
                    AppLangResources.Format(AppLangResourceKind.TunnelsStatusReconnecting, status.Attempt) + " " + FailureText(status),
                TunnelState.Waiting => AppLangResources.Format(AppLangResourceKind.TunnelsStatusWaiting, host ?? string.Empty),
                TunnelState.Failed => FailureText(status),
                TunnelState.Running when status.Warning == TunnelWarning.TargetUnreachable =>
                    AppLangResources.Get(AppLangResourceKind.TunnelsWarnTarget),
                TunnelState.Running when status.Warning == TunnelWarning.ForwardingProhibited =>
                    AppLangResources.Get(AppLangResourceKind.TunnelsWarnProhibited),
                TunnelState.Running when status.Shared => AppLangResources.Get(AppLangResourceKind.TunnelsStatusShared),
                _ => null,
            };
        }
    }

    public string LogText => run?.Log() is { Count: > 0 } lines
        ? string.Join('\n', lines)
        : AppLangResources.Get(AppLangResourceKind.TunnelsLogEmpty);

    /// <summary>The address to use the tunnel at, as the side that listens sees it.</summary>
    public string Address
    {
        get
        {
            var name = Spec.Kind == TunnelKind.Remote || Spec.BindAddress is "0.0.0.0" or "*" or "127.0.0.1" or "[::]"
                ? "localhost"
                : Spec.BindAddress;
            return string.Create(CultureInfo.InvariantCulture, $"{name}:{Spec.ListenPort}");
        }
    }

    /// <summary>Only a local tunnel leads to something that can be opened here.</summary>
    public string? LocalPreviewUrl => Spec.Kind == TunnelKind.Local && Spec.ListenPort > 0 ? "http://" + Address : null;

    /// <summary>The target as "host:port"; the host itself and this computer are left out, as ":5173".</summary>
    private string Target => string.Create(
        CultureInfo.InvariantCulture,
        $"{(Spec.TargetHost is "localhost" or "127.0.0.1" ? string.Empty : Spec.TargetHost)}:{Spec.TargetPort}");

    private string FailureText(TunnelStatus status) => status.Failure switch
    {
        TunnelFailure.InvalidSetup => AppLangResources.Get(AppLangResourceKind.TunnelsFailInvalid),
        TunnelFailure.LocalPortInUse => AppLangResources.Format(AppLangResourceKind.TunnelsFailLocalPort, Spec.ListenPort),
        TunnelFailure.PortUsedByTunnel => AppLangResources.Format(AppLangResourceKind.TunnelsFailPortTunnel, Spec.ListenPort),
        TunnelFailure.RemoteForwardRefused => AppLangResources.Format(AppLangResourceKind.TunnelsFailRemoteForward, Spec.ListenPort),
        TunnelFailure.LoginDenied => AppLangResources.Get(AppLangResourceKind.TunnelsFailLogin),
        TunnelFailure.HostKeyRejected => AppLangResources.Get(AppLangResourceKind.TunnelsFailHostKey),
        TunnelFailure.ConnectionLost => AppLangResources.Get(AppLangResourceKind.TunnelsFailLost),
        TunnelFailure.TimedOut => AppLangResources.Get(AppLangResourceKind.TunnelsFailTimeout),
        TunnelFailure.StartFailed => AppLangResources.Format(AppLangResourceKind.TunnelsFailStart, status.Detail ?? string.Empty),
        TunnelFailure.Exited => AppLangResources.Get(AppLangResourceKind.TunnelsFailExited),
        TunnelFailure.SharedForwardFailed => AppLangResources.Format(AppLangResourceKind.TunnelsFailShared, status.Detail ?? string.Empty),
        _ => string.Empty,
    };
}
