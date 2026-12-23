using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Desktop;
using Octopus.Remote.Protocol;
using Octopus.RemoteDesktop.AwAUI;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextField = AwA.Arc.Mobile.TextField;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Full-screen AwAUI native-drawn Remote Desktop page for Octopus Cloud hosts &amp; Cloud Bots on mobile
/// (Android, iOS, HarmonyOS, and Desktop preview). Uses the shared <see cref="RemoteDesktopSurface"/>
/// with Trackpad/Direct touch modes, shortcut keys, zoom, and a UTF-8/Chinese IME text sender.
/// </summary>
public sealed class CloudDesktopPage : AwAUI.UI.Component, IClosablePage
{
    private RemoteDesktopSession? _session;
    private RemoteDesktopSurface? _surface;
    private readonly CancellationTokenSource _cts = new();
    private RemoteDesktopInputMode _inputMode = RemoteDesktopInputMode.Trackpad;
    private float _zoom = 1f;
    private bool _connecting;
    private bool _keyboardOpen;
    private string _textInputDraft = string.Empty;
    private string? _errorText;
    private bool _unmounted;
    private int _ctsDisposed;

    public required RemoteHost Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        _unmounted = false;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        _ = ConnectAsync();
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        CancelLifecycle();
        _ = DisconnectAsync();
    }

    public void OnClosed()
    {
        _unmounted = true;
        CancelLifecycle();
        _ = DisconnectAsync();
    }

    private void CancelLifecycle()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) != 0) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) => PostInvalidate();
    private void OnLanguageChanged(object? sender, string _) => PostInvalidate();

    protected override Node Build()
    {
        var isConnected = _session is not null;
        var subtitle = isConnected
            ? MobileLangResources.Get(MobileLangResourceKind.CloudDesktopConnected)
            : _connecting
                ? MobileLangResources.Get(MobileLangResourceKind.CloudDesktopConnecting)
                : MobileLangResources.Get(MobileLangResourceKind.CloudDesktopDisconnected);

        var trailing = new List<Node>();
        if (isConnected)
        {
            trailing.Add(new IconButton
            {
                Icon = ArcIcons.Globe,
                Variant = IconButtonVariant.Plain,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopOpenChrome),
                OnClick = ev => { _ = OpenChromeAsync(); },
            });
            trailing.Add(new IconButton
            {
                Icon = _inputMode == RemoteDesktopInputMode.Trackpad ? ArcIcons.Command : ArcIcons.Monitor,
                Variant = IconButtonVariant.Plain,
                AriaLabel = MobileLangResources.Get(_inputMode == RemoteDesktopInputMode.Trackpad
                    ? MobileLangResourceKind.CloudDesktopModeTrackpad
                    : MobileLangResourceKind.CloudDesktopModeDirect),
                OnClick = ev =>
                {
                    _inputMode = _inputMode == RemoteDesktopInputMode.Trackpad
                        ? RemoteDesktopInputMode.Direct
                        : RemoteDesktopInputMode.Trackpad;
                    if (IsMounted) Invalidate();
                },
            });
        }
        else if (!_connecting)
        {
            trailing.Add(new IconButton
            {
                Icon = ArcIcons.RefreshCw,
                Variant = IconButtonVariant.Plain,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationReconnect),
                OnClick = ev => { _ = ConnectAsync(); },
            });
        }

        return new Page
        {
            Title = Host.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = false,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopTitle),
                Subtitle = $"{Host.Name} · {subtitle}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new Div { Class = "mob-header-actions", Children = [.. trailing] },
            },
            Footer = isConnected ? BuildControlFooter() : null,
            Children = [BuildStage(isConnected)],
        };
    }

    private Node BuildStage(bool isConnected)
    {
        if (isConnected && _session is { } session)
        {
            var surface = new RemoteDesktopSurface
            {
                Client = session.Rfb,
                InputMode = _inputMode,
                AutoResizeRemote = false,
                Zoom = _zoom,
            };
            _surface = surface;

            var wrap = new Div
            {
                Style = "display: flex; flex: 1; width: 100%; height: 100%; min-height: 0; background: #101216;",
                Children = [surface],
            };
            wrap.Attributes["data-testid"] = "mobile-cloud-desktop-surface";
            return wrap;
        }

        var cardChildren = new List<Node>
        {
            new Text(_connecting
                ? MobileLangResources.Get(MobileLangResourceKind.CloudDesktopConnecting)
                : (_errorText ?? MobileLangResources.Get(MobileLangResourceKind.CloudDesktopDisconnected)))
            {
                Class = "mob-card-muted",
            },
            new Text(MobileLangResources.Get(MobileLangResourceKind.CloudDesktopTrafficNotice))
            {
                Class = "mob-card-muted",
                Attributes = { ["data-testid"] = "mobile-cloud-desktop-traffic-notice" },
            },
        };

        if (!_connecting)
        {
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopOpenAction),
                Icon = ArcIcons.Play,
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev => { _ = ConnectAsync(); },
            });
        }

        return new Div
        {
            Class = "mob-body",
            Children = [new Div { Class = "mob-card", Children = [.. cardChildren] }],
        };
    }

    private Node BuildControlFooter()
    {
        var rows = new List<Node>();

        if (_keyboardOpen)
        {
            rows.Add(new Div
            {
                Class = "mob-composer-row",
                Children =
                [
                    new Div
                    {
                        Style = "flex: 1; min-width: 0;",
                        Children =
                        [
                            new MobileTextField
                            {
                                Value = _textInputDraft,
                                Placeholder = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopInputPlaceholder),
                                ValueChanged = v =>
                                {
                                    _textInputDraft = v;
                                    if (IsMounted) Invalidate();
                                },
                            },
                        ],
                    },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopSendText),
                        Variant = MobileButtonVariant.Filled,
                        OnClick = _ => SendDraftText(),
                    },
                ],
            });
        }

        rows.Add(new Div
        {
            Class = "mob-chip-wrap",
            Children =
            [
                BuildQuickAction(_keyboardOpen ? "⌨ ✓" : "⌨", () => { _keyboardOpen = !_keyboardOpen; if (IsMounted) Invalidate(); }),
                BuildQuickAction(MobileLangResources.Get(MobileLangResourceKind.CloudDesktopRightClick), () => _surface?.TapRightClick()),
                BuildQuickAction("Esc", () => _surface?.SendChord(RfbKeySyms.Escape)),
                BuildQuickAction("Tab", () => _surface?.SendChord(RfbKeySyms.Tab)),
                BuildQuickAction("Enter", () => _surface?.SendChord(RfbKeySyms.Return)),
                BuildQuickAction("↑", () => _surface?.Scroll(3)),
                BuildQuickAction("↓", () => _surface?.Scroll(-3)),
                BuildQuickAction("+", () => { _zoom = MathF.Min(2.5f, _zoom + 0.25f); if (IsMounted) Invalidate(); }),
                BuildQuickAction("−", () => { _zoom = MathF.Max(0.75f, _zoom - 0.25f); if (IsMounted) Invalidate(); }),
            ],
        });

        return new Div { Class = "mob-composer", Children = [.. rows] };
    }

    private static Node BuildQuickAction(string label, Action onClick) =>
        new MobileButton
        {
            Label = label,
            Variant = MobileButtonVariant.Tinted,
            Class = "mob-chip",
            OnClick = _ => onClick(),
        };

    private void SendDraftText()
    {
        var text = _textInputDraft;
        if (string.IsNullOrEmpty(text) || _surface is null) return;
        _surface.SendText(text);
        _textInputDraft = string.Empty;
        if (IsMounted) Invalidate();
    }

    private async Task ConnectAsync()
    {
        if (_connecting || _unmounted) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        _connecting = true;
        _errorText = null;
        PostInvalidate();

        await DisconnectAsync().ConfigureAwait(false);

        try
        {
            var session = await workspace.AttachCloudDesktopAsync(
                Host,
                width: 1280,
                height: 800,
                launchChrome: true,
                cancellationToken: _cts.Token).ConfigureAwait(false);

            if (_unmounted)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return;
            }

            session.Rfb.Disconnected += OnDisconnected;
            _session = session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errorText = ex.Message;
        }
        finally
        {
            _connecting = false;
            PostInvalidate();
        }
    }

    private async Task OpenChromeAsync()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            await workspace.OpenCloudDesktopUrlAsync(Host, "about:blank", _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
        {
            _errorText = ex.Message;
            PostInvalidate();
        }
    }

    private async Task DisconnectAsync()
    {
        var prev = Interlocked.Exchange(ref _session, null);
        _surface = null;
        if (prev is not null)
        {
            prev.Rfb.Disconnected -= OnDisconnected;
            await prev.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnDisconnected(string? reason)
    {
        _ = DisconnectAsync();
        if (!string.IsNullOrWhiteSpace(reason))
        {
            _errorText = reason;
        }

        PostInvalidate();
    }

    private void PostInvalidate() =>
        MobileUiDispatcher.Post(() => { if (!_unmounted && IsMounted) Invalidate(); });
}
