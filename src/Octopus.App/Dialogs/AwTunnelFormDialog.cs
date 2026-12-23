using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.Core.Projects;
using Octopus.Ssh;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Dialogs;

/// <summary>The fields of a tunnel: which way it goes, where it leads, which port it listens on.</summary>
public sealed class AwTunnelFormDialogView : Component
{
    private const string DefaultBindAddress = "127.0.0.1";
    private const string LocalValue = "local";
    private const string RemoteValue = "remote";

    private string _id = string.Empty;
    private TunnelKind _kind;
    private string _name = string.Empty;
    private string _targetHost = "localhost";
    private string _targetPort = string.Empty;
    private string _listenPort = string.Empty;
    private string _bindAddress = DefaultBindAddress;
    private bool _autoStart;
    private bool _autoReconnect = true;
    private bool _mirrorPort;
    private bool _initialized;
    private IReadOnlyList<TunnelIssue> _issues = [];

    public AwTunnelFormRequest? Request { get; set; }

    public Action<TunnelSpec>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public IReadOnlyList<TunnelIssue> Issues => _issues;

    /// <summary>What was typed. A port that is not a number is 0, which the check says is not a port.</summary>
    public TunnelSpec Spec
    {
        get
        {
            EnsureInitialized();
            return new TunnelSpec
            {
                Id = _id,
                Name = string.IsNullOrWhiteSpace(_name) ? null : _name.Trim(),
                Kind = _kind,
                BindAddress = _bindAddress.Trim(),
                ListenPort = PortOf(_listenPort),
                TargetHost = _targetHost.Trim(),
                TargetPort = PortOf(_targetPort),
                AutoStart = _autoStart,
                AutoReconnect = _autoReconnect,
            };
        }
    }

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetKind(TunnelKind kind) => Change(() => _kind = kind);

    public void SetName(string value) => Change(() => _name = value);

    public void SetTargetHost(string value) => Change(() => _targetHost = value);

    /// <summary>
    /// A new local tunnel usually has the same port on both sides: the port it listens on follows the one it leads to
    /// until it is typed.
    /// </summary>
    public void SetTargetPort(string value) => Change(() =>
    {
        _targetPort = value;
        if (_mirrorPort && _kind == TunnelKind.Local)
        {
            _listenPort = value;
        }
    });

    public void SetListenPort(string value) => Change(() =>
    {
        _listenPort = value;
        _mirrorPort = false;
    });

    public void SetBindAddress(string value) => Change(() => _bindAddress = value);

    public void SetAutoStart(bool value) => Change(() => _autoStart = value);

    public void SetAutoReconnect(bool value) => Change(() => _autoReconnect = value);

    public void PickFreePort()
    {
        if (Request?.PickPort?.Invoke() is > 0 and var port)
        {
            SetListenPort(port.ToString(CultureInfo.InvariantCulture));
        }
    }

    public bool TrySubmit()
    {
        var spec = Spec;
        _issues = SshTunnelCommand.Validate(spec);
        if (_issues.Count > 0)
        {
            Invalidate();
            return false;
        }

        OnSubmit?.Invoke(spec);
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var isEdit = Request?.IsEdit ?? false;
        // Which side is on this computer and which on the host depends on the direction, so the labels do too.
        var local = _kind == TunnelKind.Local;

        var listenRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;",
            Children =
            [
                new Div
                {
                    Style = "flex:1;min-width:0;",
                    Children = [Input("tunnel-listen-port", _listenPort, "5173", SetListenPort)],
                },
            ],
        };
        // A free port can only be found on this computer.
        if (local && Request?.PickPort is not null)
        {
            listenRow.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => PickFreePort(),
                Rest = new AttributeDictionary { ["data-action"] = "tunnel-pick-port" },
                Children = new NodeList { new Text(L(AppLangResourceKind.TunnelPickPort)) },
            });
        }

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    L(isEdit ? AppLangResourceKind.TunnelFormTitleEdit : AppLangResourceKind.TunnelFormTitleNew),
                    string.IsNullOrWhiteSpace(Request?.HostAlias)
                        ? null
                        : AppLangResources.Format(AppLangResourceKind.TunnelFormDescription, Request.HostAlias),
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children =
                    [
                        new SegmentedControl
                        {
                            Options =
                            [
                                new SegmentedOption(LocalValue, L(AppLangResourceKind.TunnelDirectionLocal)),
                                new SegmentedOption(RemoteValue, L(AppLangResourceKind.TunnelDirectionRemote)),
                            ],
                            Value = local ? LocalValue : RemoteValue,
                            Size = ControlSize.Small,
                            ValueChanged = value => SetKind(value == RemoteValue ? TunnelKind.Remote : TunnelKind.Local),
                            Rest = new AttributeDictionary { ["aria-label"] = L(AppLangResourceKind.TunnelFieldDirection) },
                        },
                        Field(
                            L(AppLangResourceKind.TunnelFieldName),
                            Input("tunnel-name", _name, string.Empty, SetName),
                            L(AppLangResourceKind.TunnelFieldNameHint)),
                        new Div
                        {
                            Style = "display:flex;flex-direction:row;gap:8px;width:100%;",
                            Children =
                            [
                                new Div
                                {
                                    Style = "flex:1;min-width:0;",
                                    Children =
                                    [
                                        Field(
                                            L(local ? AppLangResourceKind.TunnelFieldTargetLocal : AppLangResourceKind.TunnelFieldTargetRemote),
                                            Input("tunnel-target-host", _targetHost, "localhost", SetTargetHost),
                                            L(local
                                                ? AppLangResourceKind.TunnelFieldTargetLocalHint
                                                : AppLangResourceKind.TunnelFieldTargetRemoteHint),
                                            TunnelField.TargetHost),
                                    ],
                                },
                                new Div
                                {
                                    Style = "width:96px;flex-shrink:0;",
                                    Children =
                                    [
                                        Field(
                                            L(AppLangResourceKind.TunnelFieldPort),
                                            Input("tunnel-target-port", _targetPort, "5173", SetTargetPort),
                                            null,
                                            TunnelField.TargetPort),
                                    ],
                                },
                            ],
                        },
                        Field(
                            L(local ? AppLangResourceKind.TunnelFieldListenLocal : AppLangResourceKind.TunnelFieldListenRemote),
                            listenRow,
                            local ? null : L(AppLangResourceKind.TunnelFieldListenRemoteHint),
                            TunnelField.ListenPort),
                        Field(
                            L(AppLangResourceKind.TunnelFieldBind),
                            Input("tunnel-bind", _bindAddress, DefaultBindAddress, SetBindAddress),
                            L(local ? AppLangResourceKind.TunnelFieldBindHintLocal : AppLangResourceKind.TunnelFieldBindHintRemote),
                            TunnelField.BindAddress),
                        Toggle("tunnel-autostart", AppLangResourceKind.TunnelFieldAutoStart, _autoStart, SetAutoStart),
                        Toggle("tunnel-autoreconnect", AppLangResourceKind.TunnelFieldAutoReconnect, _autoReconnect, SetAutoReconnect),
                    ],
                },
                AwDialogUiHelper.BuildFooter(
                    L(AppLangResourceKind.Cancel),
                    L(isEdit ? AppLangResourceKind.Save : AppLangResourceKind.TunnelFormCreate),
                    ButtonVariant.Primary,
                    confirmDisabled: false,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "tunnel-form-dialog-body";
        root.Attributes["data-mode"] = isEdit ? "edit" : "new";
        root.Attributes["data-kind"] = local ? LocalValue : RemoteValue;
        return root;
    }

    /// <summary>A label, its control, and under it what is wrong with the field, or else its hint.</summary>
    private Div Field(string label, Node control, string? hint, TunnelField? field = null)
    {
        var box = new Div
        {
            Class = "octo-dialog-field",
            Children = [new Text(label) { Class = "octo-dialog-label" }, control],
        };
        if (_issues.FirstOrDefault(issue => issue.Field == field) is { } found)
        {
            var problem = new Div
            {
                Class = "octo-dialog-hint",
                Style = "color:var(--arc-danger);",
                Children = [new Text(L(MessageOf(found.Problem)))],
            };
            problem.Attributes["data-field-error"] = found.Field.ToString();
            box.Children.Add(problem);
        }
        else if (hint is not null)
        {
            box.Children.Add(new Text(hint) { Class = "octo-dialog-hint" });
        }

        return box;
    }

    private UiInput Input(string id, string value, string placeholder, Action<string> onChanged)
    {
        var input = new UiInput
        {
            Value = value,
            Placeholder = placeholder,
            Class = "octo-dialog-input",
            OnInput = e => onChanged(e.Value),
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        input.Attributes["data-dialog-input"] = id;
        return input;
    }

    private static Checkbox Toggle(string id, AppLangResourceKind label, bool value, Action<bool> onChanged) => new()
    {
        Checked = value,
        Label = L(label),
        CheckedChanged = onChanged,
        Rest = new AttributeDictionary { ["data-dialog-toggle"] = id },
    };

    private void Change(Action change)
    {
        EnsureInitialized();
        change();
        _issues = [];
        Invalidate();
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var initial = Request?.Initial;
        _mirrorPort = initial is null;
        initial ??= new TunnelSpec();
        _id = initial.Id;
        _kind = initial.Kind;
        _name = initial.Name ?? string.Empty;
        _targetHost = initial.TargetHost;
        _targetPort = PortText(initial.TargetPort);
        _listenPort = PortText(initial.ListenPort);
        _bindAddress = initial.BindAddress;
        _autoStart = initial.AutoStart;
        _autoReconnect = initial.AutoReconnect;
    }

    private static AppLangResourceKind MessageOf(TunnelProblem problem) => problem switch
    {
        TunnelProblem.Required => AppLangResourceKind.SettingsSshProblemRequired,
        TunnelProblem.Port => AppLangResourceKind.SettingsSshProblemPort,
        _ => AppLangResourceKind.TunnelProblemAddress,
    };

    private static string PortText(int port) => port > 0 ? port.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private static int PortOf(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0;

    private static string L(AppLangResourceKind key) => AppLangResources.Get(key);

    protected override bool PropsEqual(Component other) =>
        other is AwTunnelFormDialogView o && ReferenceEquals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwTunnelFormDialogView)other;
        if (!ReferenceEquals(Request, o.Request))
        {
            _initialized = false;
            _issues = [];
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}
