using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.RemoteDesktop.AwAUI;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Bots.Remote;

/// <summary>
/// Pure AwAUI native-drawn Remote Desktop right pane for Octopus Cloud Bots.
/// Renders the remote XFCE4 desktop + visible Chromium directly on a zero-rebuild <see cref="RemoteDesktopSurface"/>
/// over the existing E2E encrypted <see cref="RemoteHostClient"/> channel (no WebView, zero airspace occlusion).
/// </summary>
public sealed class AwCloudDesktopPaneView : Component
{
    private RemoteDesktopSession? _session;
    private RemoteDesktopSurface? _surface;
    private readonly CancellationTokenSource _lifecycleCts = new();
    private string _boundHostId = string.Empty;
    private bool _isConnecting;
    private bool _isWaking;
    private string? _errorMessage;
    private int _remoteWidth;
    private int _remoteHeight;
    private bool _unmounted;
    private AwCloudAutoStartService? _subscribedCloudService;
    private RemoteClientRuntime? _subscribedClientRuntime;

    public CloudBotTarget Target { get; set; } = CloudBotTarget.NotCloud;
    public RemoteHostClient? Client { get; set; }
    public Func<string?, RemoteHostClient?>? ClientResolver { get; set; }
    public bool IsMaximized { get; set; }
    public Action? OnToggleMaximize { get; set; }
    public Action? OnClose { get; set; }

    protected override void OnMount()
    {
        _unmounted = false;
        AppLangResources.LanguageChanged += OnLanguageChanged;
        if (AwAppHost.IsInitialized)
        {
            _subscribedCloudService = AwAppHost.TryGetExisting<AwCloudAutoStartService>();
            _subscribedCloudService?.Changed += OnCloudServiceChanged;

            _subscribedClientRuntime = AwAppHost.TryGetExisting<RemoteClientRuntime>();
            _subscribedClientRuntime?.StateChanged += OnClientRuntimeStateChanged;
        }

        SyncTarget();
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        _subscribedCloudService?.Changed -= OnCloudServiceChanged;
        _subscribedCloudService = null;

        _subscribedClientRuntime?.StateChanged -= OnClientRuntimeStateChanged;
        _subscribedClientRuntime = null;

        try { _lifecycleCts.Cancel(); } catch (ObjectDisposedException) { }
        _lifecycleCts.Dispose();
        _ = DisconnectAsync();
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwCloudDesktopPaneView)other;
        var hostChanged = !string.Equals(Target.HostDeviceId, o.Target.HostDeviceId, StringComparison.Ordinal);
        Target = o.Target;
        Client = o.Client;
        ClientResolver = o.ClientResolver;
        IsMaximized = o.IsMaximized;
        OnToggleMaximize = o.OnToggleMaximize;
        OnClose = o.OnClose;
        if (hostChanged)
        {
            _errorMessage = null;
            SyncTarget();
        }
        else if (_session is null && !_isConnecting && !_isWaking && Target.IsCloud)
        {
            var resolved = ResolveEffectiveClient();
            if (resolved is not null)
            {
                _ = ConnectAsync(resolved);
            }
        }
    }

    protected override Node Build()
    {
        var isConnected = _session is not null;
        var statusLabel = ResolveStatusText(isConnected);

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "cloud-desktop-pane",
                ["data-connected"] = isConnected ? "true" : "false",
                ["data-entitled"] = "true",
            },
            Style = "display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0; "
                + "height: 100%; background-color: var(--arc-background); border-left: 1px solid var(--arc-border-subtle);",
            Children =
            {
                BuildTopBar(isConnected, statusLabel),
                BuildBody(isConnected),
                BuildTrafficNoticeBar(),
            },
        };

        return root;
    }

    private Node BuildTopBar(bool isConnected, string statusLabel)
    {
        var left = new Div
        {
            Class = "octo-row-inline",
            Style = "gap: 7px; min-width: 0; flex: 1;",
            Children =
            {
                new Icon { Document = ArcIcons.Monitor, Size = "14px" },
                new Text(AppLangResources.Get(AppLangResourceKind.CloudDesktopTitle))
                {
                    Style = "font-size: 13px; font-weight: 600; white-space: nowrap;",
                },
                new Badge
                {
                    Variant = isConnected ? BadgeVariant.Accent : BadgeVariant.Secondary,
                    Children = new NodeList { new Text(statusLabel) },
                },
            },
        };

        if (isConnected && _remoteWidth > 0 && _remoteHeight > 0)
        {
            left.Children.Add(new Text($"{_remoteWidth}×{_remoteHeight}")
            {
                Style = "font-size: 11px; color: var(--arc-text-muted); white-space: nowrap;",
            });
        }

        var right = new Div
        {
            Class = "octo-row-inline",
            Style = "gap: 4px; flex-shrink: 0;",
        };

        if (isConnected)
        {
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev => { _ = OpenChromeAsync(); },
                Rest = new AttributeDictionary { ["data-slot"] = "cloud-desktop-open-chrome" },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.Globe, Size = "13px" },
                    new Span { Style = "margin-left: 4px;", Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CloudDesktopOpenChrome)) } },
                },
            });
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev => { _ = PushLocalClipboardAsync(); },
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "cloud-desktop-clipboard",
                    ["title"] = AppLangResources.Get(AppLangResourceKind.CloudDesktopSyncClipboard),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Copy, Size = "13px" } },
            });
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev => { _ = StopRemoteDesktopAsync(); },
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "cloud-desktop-stop",
                    ["title"] = AppLangResources.Get(AppLangResourceKind.CloudDesktopStop),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Square, Size = "13px" } },
            });
        }
        else if (!_isConnecting && !_isWaking)
        {
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => HandleConnectOrWakeClick(),
                Rest = new AttributeDictionary { ["data-slot"] = "cloud-desktop-reconnect" },
                Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "13px" } },
            });
        }

        if (OnToggleMaximize is not null)
        {
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleMaximize.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "cloud-desktop-maximize",
                    ["title"] = AppLangResources.Get(IsMaximized ? AppLangResourceKind.CloudDesktopRestore : AppLangResourceKind.CloudDesktopMaximize),
                },
                Children = new NodeList { new Icon { Document = IsMaximized ? ArcIcons.Minimize2 : ArcIcons.Maximize2, Size = "13px" } },
            });
        }

        if (OnClose is not null)
        {
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnClose.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "cloud-desktop-close",
                    ["title"] = AppLangResources.Get(AppLangResourceKind.CloudDesktopHide),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "13px" } },
            });
        }

        return new Div
        {
            Class = "octo-bots-topbar",
            Attributes = { ["data-slot"] = "cloud-desktop-header" },
            Children = { left, right },
        };
    }

    private Node BuildBody(bool isConnected)
    {
        if (isConnected && _session is { } session)
        {
            var surface = new RemoteDesktopSurface
            {
                Client = session.Rfb,
                InputMode = RemoteDesktopInputMode.Direct,
                AutoResizeRemote = true,
                OnServerClipboard = HandleServerClipboard,
            };
            _surface = surface;

            return new Div
            {
                Attributes = { ["data-slot"] = "cloud-desktop-stage" },
                Style = "display: flex; flex: 1; min-width: 0; min-height: 0; width: 100%; height: 100%; background: #101216;",
                Children = { surface },
            };
        }

        if (_isWaking || _isConnecting)
        {
            return new Div
            {
                Class = "octo-bots-workspace-empty",
                Attributes = { ["data-slot"] = "cloud-desktop-loading" },
                Children =
                {
                    new ProgressRing { Indeterminate = true, Size = 24f },
                    new Text(AppLangResources.Get(_isWaking ? AppLangResourceKind.CloudDesktopWaking : AppLangResourceKind.CloudDesktopConnecting))
                    {
                        Style = "font-size: 13px; color: var(--arc-text-secondary); margin-top: 8px;",
                    },
                },
            };
        }

        var emptyChildren = new NodeList
        {
            new Div
            {
                Class = "octo-bots-empty-icon-box",
                Children = { new Icon { Document = ArcIcons.Monitor, Size = "20px" } },
            },
            new Text(AppLangResources.Get(AppLangResourceKind.CloudDesktopTitle))
            {
                Style = "font-size: 14px; font-weight: 600;",
            },
            new Text(string.IsNullOrWhiteSpace(_errorMessage)
                ? AppLangResources.Get(AppLangResourceKind.CloudDesktopOfflineHint)
                : _errorMessage!)
            {
                Style = "font-size: 12px; color: var(--arc-text-secondary); max-width: 320px; text-align: center; line-height: 1.5;",
            },
            new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                OnClick = _ => HandleConnectOrWakeClick(),
                Rest = new AttributeDictionary { ["data-slot"] = "cloud-desktop-connect-btn" },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.Play, Size = "13px" },
                    new Span
                    {
                        Style = "margin-left: 5px;",
                        Children = new NodeList
                        {
                            new Text(AppLangResources.Get(Target.IsHibernated
                                ? AppLangResourceKind.CloudDesktopWakeAction
                                : AppLangResourceKind.CloudDesktopConnect)),
                        },
                    },
                },
            },
        };

        return new Div
        {
            Class = "octo-bots-workspace-empty",
            Attributes = { ["data-slot"] = "cloud-desktop-disconnected" },
            Children = emptyChildren,
        };
    }

    private static Node BuildTrafficNoticeBar() =>
        new Div
        {
            Attributes = { ["data-slot"] = "cloud-desktop-traffic-notice" },
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 5px 12px; "
                + "border-top: 1px solid var(--arc-border-subtle); background-color: var(--arc-surface-subtle, var(--arc-surface)); "
                + "color: var(--arc-text-muted); font-size: 11px; flex-shrink: 0;",
            Children =
            {
                new Icon { Document = ArcIcons.Info, Size = "12px" },
                new Text(AppLangResources.Get(AppLangResourceKind.CloudDesktopTrafficNotice))
                {
                    Style = "font-size: 11px; color: var(--arc-text-muted); line-height: 1.35; flex: 1; min-width: 0;",
                },
            },
        };

    private string ResolveStatusText(bool isConnected)
    {
        if (isConnected) return AppLangResources.Get(AppLangResourceKind.CloudDesktopConnected);
        if (_isWaking) return AppLangResources.Get(AppLangResourceKind.CloudDesktopWaking);
        if (_isConnecting) return AppLangResources.Get(AppLangResourceKind.CloudDesktopConnecting);
        return AppLangResources.Get(AppLangResourceKind.CloudDesktopDisconnect);
    }

    private void SyncTarget()
    {
        if (!string.Equals(_boundHostId, Target.HostDeviceId, StringComparison.Ordinal))
        {
            _ = DisconnectAsync();
            _boundHostId = Target.HostDeviceId;
        }

        if (!Target.IsCloud)
        {
            PostInvalidate();
            return;
        }

        var client = ResolveEffectiveClient();
        if (client is not null)
        {
            _ = ConnectAsync(client);
        }
        else
        {
            PostInvalidate();
        }
    }

    private RemoteHostClient? ResolveEffectiveClient() =>
        Client ?? CloudBotTargetResolver.ResolveClient(Target.HostDeviceId, ClientResolver);

    private void HandleConnectOrWakeClick()
    {
        var client = ResolveEffectiveClient();
        if (client is not null)
        {
            _ = ConnectAsync(client);
            return;
        }

        if (!AwAppHost.IsInitialized)
        {
            return;
        }

        var cloud = AwAppHost.TryGetExisting<AwCloudAutoStartService>();
        var clientRuntime = AwAppHost.TryGetExisting<RemoteClientRuntime>();

        // Personal cloud machine: connect directly if already running, otherwise wake first.
        if (string.IsNullOrWhiteSpace(Target.TeamId) && cloud is not null)
        {
            var isAlreadyRunning = string.Equals(cloud.Machine?.State, "running", StringComparison.OrdinalIgnoreCase)
                || (!Target.IsHibernated && string.Equals(Target.CloudState, "running", StringComparison.OrdinalIgnoreCase));
            var hostId = !string.IsNullOrWhiteSpace(Target.HostDeviceId)
                ? Target.HostDeviceId
                : cloud.Machine?.DeviceId;

            if (isAlreadyRunning && clientRuntime is not null && !string.IsNullOrWhiteSpace(hostId))
            {
                _ = ConnectCloudThenAttachAsync(clientRuntime, hostId, isWaking: false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(Target.MachineId))
            {
                _ = WakeThenConnectAsync(cloud, clientRuntime, Target.MachineId);
                return;
            }

            if (clientRuntime is not null && !string.IsNullOrWhiteSpace(hostId))
            {
                _ = ConnectCloudThenAttachAsync(clientRuntime, hostId, isWaking: Target.IsHibernated);
                return;
            }
        }

        // Team cloud machine (or fallback when personal cloud service is absent): wake/connect via RemoteClientRuntime.
        if (clientRuntime is not null && !string.IsNullOrWhiteSpace(Target.HostDeviceId))
        {
            _ = ConnectCloudThenAttachAsync(clientRuntime, Target.HostDeviceId, isWaking: Target.IsHibernated);
        }
    }

    private async Task WakeThenConnectAsync(AwCloudAutoStartService cloud, RemoteClientRuntime? clientRuntime, string machineId)
    {
        if (_isWaking || _isConnecting) return;
        _isWaking = true;
        _errorMessage = null;
        PostInvalidate();

        var keepWakingStatus = false;
        try
        {
            var machine = await cloud.WakeAndConnectAsync(machineId, _lifecycleCts.Token).ConfigureAwait(false);
            var client = ResolveEffectiveClient();
            if (client is null
                && string.Equals(machine?.State, "running", StringComparison.OrdinalIgnoreCase)
                && clientRuntime is not null)
            {
                var targetHostId = machine is { DeviceId: { Length: > 0 } machineDeviceId }
                    ? machineDeviceId
                    : Target.HostDeviceId;
                if (!string.IsNullOrWhiteSpace(targetHostId))
                {
                    client = await clientRuntime.ConnectCloudAsync(targetHostId, _lifecycleCts.Token).ConfigureAwait(false);
                }
            }

            if (client is not null)
            {
                await ConnectAsync(client).ConfigureAwait(false);
            }
            else if (IsTransitioningCloudState(machine?.State))
            {
                keepWakingStatus = true;
                _errorMessage = null;
            }
            else
            {
                _errorMessage = AppLangResources.Get(AppLangResourceKind.CloudDesktopOfflineHint);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            if (!keepWakingStatus)
            {
                _isWaking = false;
            }

            PostInvalidate();
        }
    }

    private async Task ConnectCloudThenAttachAsync(RemoteClientRuntime clientRuntime, string hostId, bool isWaking)
    {
        if (_isWaking || _isConnecting || _unmounted) return;
        if (isWaking)
        {
            _isWaking = true;
        }
        else
        {
            _isConnecting = true;
        }

        _errorMessage = null;
        PostInvalidate();

        try
        {
            var client = await clientRuntime.ConnectCloudAsync(hostId, _lifecycleCts.Token).ConfigureAwait(false);
            _isWaking = false;
            _isConnecting = false;
            await ConnectAsync(client).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errorMessage = ex.Message;
            _isWaking = false;
            _isConnecting = false;
            PostInvalidate();
        }
    }

    private static bool IsTransitioningCloudState(string? state) =>
        string.Equals(state, "starting", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "provisioning", StringComparison.OrdinalIgnoreCase);

    private void OnCloudServiceChanged(object? sender, EventArgs e)
    {
        if (_unmounted || !Target.IsCloud) return;
        var client = ResolveEffectiveClient();
        if (client is not null && _session is null && !_isConnecting)
        {
            _isWaking = false;
            _ = ConnectAsync(client);
            return;
        }

        if (_isWaking && _subscribedCloudService?.Machine is { } machine && !IsTransitioningCloudState(machine.State))
        {
            if (string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase)
                && _subscribedClientRuntime is { } rt
                && !string.IsNullOrWhiteSpace(Target.HostDeviceId))
            {
                _isWaking = false;
                _ = ConnectCloudThenAttachAsync(rt, Target.HostDeviceId, isWaking: false);
            }
            else
            {
                _isWaking = false;
                _errorMessage = AppLangResources.Get(AppLangResourceKind.CloudDesktopOfflineHint);
                PostInvalidate();
            }
        }
    }

    private void OnClientRuntimeStateChanged(string hostId)
    {
        if (_unmounted || !Target.IsCloud || string.IsNullOrWhiteSpace(Target.HostDeviceId)) return;
        if (!string.Equals(hostId, Target.HostDeviceId, StringComparison.Ordinal)) return;
        var client = ResolveEffectiveClient();
        if (client is not null && _session is null && !_isConnecting)
        {
            _isWaking = false;
            _ = ConnectAsync(client);
        }
    }

    private async Task ConnectAsync(RemoteHostClient client)
    {
        if (_isConnecting || _unmounted) return;
        _isConnecting = true;
        _errorMessage = null;
        PostInvalidate();

        await DisconnectAsync().ConfigureAwait(false);

        try
        {
            var session = await RemoteDesktopSession.AttachAsync(
                client,
                width: 1280,
                height: 800,
                launchChrome: true,
                cancellationToken: _lifecycleCts.Token).ConfigureAwait(false);

            if (_unmounted)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return;
            }

            session.Rfb.DesktopResized += OnRemoteResized;
            session.Rfb.Disconnected += OnRemoteDisconnected;
            _session = session;
            _remoteWidth = session.Framebuffer.Width;
            _remoteHeight = session.Framebuffer.Height;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _isConnecting = false;
            PostInvalidate();
        }
    }

    private async Task DisconnectAsync()
    {
        var prev = Interlocked.Exchange(ref _session, null);
        _surface = null;
        if (prev is not null)
        {
            prev.Rfb.DesktopResized -= OnRemoteResized;
            prev.Rfb.Disconnected -= OnRemoteDisconnected;
            await prev.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task OpenChromeAsync()
    {
        var client = ResolveEffectiveClient();
        if (client is null) return;
        try
        {
            await client.OpenDesktopUrlAsync("about:blank", _lifecycleCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
        {
            _errorMessage = ex.Message;
            PostInvalidate();
        }
    }

    private async Task StopRemoteDesktopAsync()
    {
        var client = ResolveEffectiveClient();
        await DisconnectAsync().ConfigureAwait(false);
        if (client is not null)
        {
            try
            {
                await client.StopDesktopAsync(_lifecycleCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
            {
                _errorMessage = ex.Message;
            }
        }

        PostInvalidate();
    }

    private async Task PushLocalClipboardAsync()
    {
        if (_surface is null || Root?.Input.Clipboard is not { } clipboard) return;
        try
        {
            var text = await clipboard.GetTextAsync().ConfigureAwait(false);
            if (!string.IsNullOrEmpty(text))
            {
                _surface.SendClipboard(text, andPaste: false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
        }
    }

    private void HandleServerClipboard(string text)
    {
        if (string.IsNullOrEmpty(text) || Root?.Input.Clipboard is not { } clipboard) return;
        _ = clipboard.SetTextAsync(text);
    }

    private void OnRemoteResized(int w, int h)
    {
        _remoteWidth = w;
        _remoteHeight = h;
        PostInvalidate();
    }

    private void OnRemoteDisconnected(string? reason)
    {
        _ = DisconnectAsync();
        if (!string.IsNullOrWhiteSpace(reason))
        {
            _errorMessage = reason;
        }

        PostInvalidate();
    }

    private void OnLanguageChanged(object? sender, string _) => PostInvalidate();

    private void PostInvalidate()
    {
        if (_unmounted || !IsMounted) return;
        var dispatcher = Root?.Host?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(() => { if (!_unmounted && IsMounted) Invalidate(); });
        }
        else
        {
            Invalidate();
        }
    }
}
