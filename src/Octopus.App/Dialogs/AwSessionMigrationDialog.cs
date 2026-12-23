using AwA.Arc;
using AwAUI.UI;
using Octopus.Agents.Sessions;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Dialogs;

/// <summary>
/// 1:1 Avalonia <c>SessionMigrationView</c>: choose a target agent, Native vs Handoff mode,
/// target account (when the agent has multiple), and transcript options.
/// </summary>
public sealed class AwSessionMigrationDialogView : Component
{
    public const string NativeValue = "native";
    public const string HandoffValue = "handoff";

    private AwSessionMigrationTarget? _selected;
    private string _mode = HandoffValue;
    private string? _accountDirectory;
    private bool _includeToolOutput = true;
    private bool _recentOnly;
    private bool _initialized;

    public AwSessionMigrationRequest? Request { get; set; }

    public Action<AwSessionMigrationChoice>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public AwSessionMigrationTarget? SelectedTarget
    {
        get
        {
            EnsureInitialized();
            return _selected;
        }
    }

    public bool CanNative => SelectedTarget?.Kinds.Contains(SessionMigrationKind.Native) == true;

    public bool CanHandoff => SelectedTarget?.Kinds.Contains(SessionMigrationKind.Handoff) == true;

    public bool IsNative
    {
        get
        {
            EnsureInitialized();
            return _mode == NativeValue;
        }
    }

    public bool IsHandoff
    {
        get
        {
            EnsureInitialized();
            return _mode == HandoffValue;
        }
    }

    public string? AccountDirectory
    {
        get
        {
            EnsureInitialized();
            return _accountDirectory;
        }
    }

    public bool IncludeToolOutput
    {
        get
        {
            EnsureInitialized();
            return _includeToolOutput;
        }
    }

    public bool RecentOnly
    {
        get
        {
            EnsureInitialized();
            return _recentOnly;
        }
    }

    /// <summary>The choice, or null when the selected agent cannot take the session in the chosen way.</summary>
    public AwSessionMigrationChoice? Choice
    {
        get
        {
            EnsureInitialized();
            if (_selected is not { Kinds.Count: > 0 } target)
            {
                return null;
            }

            var kind = _mode == NativeValue && target.Kinds.Contains(SessionMigrationKind.Native)
                ? SessionMigrationKind.Native
                : SessionMigrationKind.Handoff;
            if (!target.Kinds.Contains(kind))
            {
                return null;
            }

            return new AwSessionMigrationChoice(
                target.Agent,
                kind,
                _accountDirectory,
                _includeToolOutput,
                kind == SessionMigrationKind.Handoff && _recentOnly);
        }
    }

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SelectTarget(string agentId)
    {
        EnsureInitialized();
        var target = Request?.Targets.FirstOrDefault(t =>
            string.Equals(t.Agent.Id, agentId, StringComparison.OrdinalIgnoreCase));
        if (target is null || target.Kinds.Count == 0)
        {
            return;
        }

        ApplySelectedTarget(target);
        Invalidate();
    }

    public void SetMode(string mode)
    {
        EnsureInitialized();
        if (string.Equals(mode, NativeValue, StringComparison.Ordinal))
        {
            if (!CanNative)
            {
                return;
            }

            _mode = NativeValue;
        }
        else if (string.Equals(mode, HandoffValue, StringComparison.Ordinal))
        {
            if (!CanHandoff)
            {
                return;
            }

            _mode = HandoffValue;
        }
        else
        {
            return;
        }

        Invalidate();
    }

    public void SetAccountDirectory(string? directory)
    {
        EnsureInitialized();
        _accountDirectory = directory;
        Invalidate();
    }

    public void SetIncludeToolOutput(bool include)
    {
        EnsureInitialized();
        _includeToolOutput = include;
        Invalidate();
    }

    public void SetRecentOnly(bool recentOnly)
    {
        EnsureInitialized();
        _recentOnly = recentOnly;
        Invalidate();
    }

    public bool TrySubmit()
    {
        if (Choice is not { } choice)
        {
            return false;
        }

        OnSubmit?.Invoke(choice);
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
        var request = Request;
        var session = request?.Session;
        var sourceName = request?.SourceName ?? string.Empty;
        var sourceAccount = request?.SourceAccount ?? string.Empty;
        var sourceMeta = session is null
            ? string.Empty
            : $"{sourceName} · {sourceAccount} · {AppLangResources.Format(AppLangResourceKind.SessionsMessages, session.MessageCount)}";

        var targetRows = new NodeList();
        if (request is not null)
        {
            foreach (var target in request.Targets)
            {
                var captured = target;
                var available = captured.Kinds.Count > 0;
                var isSelected = ReferenceEquals(_selected, captured);
                var kindText = captured.Kinds switch
                {
                    [] => L(AppLangResourceKind.MigrateKindUnavailable),
                    var k when k.Contains(SessionMigrationKind.Native) && k.Contains(SessionMigrationKind.Handoff) =>
                        L(AppLangResourceKind.MigrateKindBoth),
                    var k when k.Contains(SessionMigrationKind.Native) => L(AppLangResourceKind.MigrateNative),
                    _ => L(AppLangResourceKind.MigrateHandoff),
                };
                var badgeVariant = captured.Kinds.Contains(SessionMigrationKind.Native)
                    ? BadgeVariant.Success
                    : available
                        ? BadgeVariant.Accent
                        : BadgeVariant.Secondary;

                var row = new Div
                {
                    Key = captured.Agent.Id,
                    Style = "display:flex;flex-direction:row;align-items:center;gap:9px;padding:7px 10px;"
                        + (isSelected ? "background-color:var(--arc-border);" : string.Empty)
                        + (available ? "cursor:pointer;" : "opacity:0.5;"),
                    OnClick = _ =>
                    {
                        if (available)
                        {
                            SelectTarget(captured.Agent.Id);
                        }
                    },
                    Children =
                    [
                        new Div
                        {
                            Style = "width:14px;height:14px;border-radius:7px;display:flex;align-items:center;justify-content:center;flex-shrink:0;border:1.5px solid "
                                + (isSelected ? "var(--arc-accent);" : "var(--arc-border-strong);"),
                            Children = isSelected
                                ? [new Div { Style = "width:6px;height:6px;border-radius:3px;background-color:var(--arc-accent);" }]
                                : [],
                        },
                        new AgentIcon { AgentId = captured.Agent.Id, AgentName = captured.Agent.Name, Size = 18 },
                        new Span
                        {
                            Style = "flex:1;min-width:0;font-size:var(--arc-type-sm,13px);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                            Children = [new Text(captured.Agent.Name)],
                        },
                        new Badge
                        {
                            Variant = badgeVariant,
                            Children = [new Text(kindText)],
                        },
                    ],
                };
                row.Attributes["data-slot"] = "migration-target-row";
                row.Attributes["data-agent"] = captured.Agent.Id;
                row.Attributes["data-selected"] = isSelected ? "true" : "false";
                row.Attributes["data-available"] = available ? "true" : "false";
                targetRows.Add(row);
            }
        }

        var contentChildren = new NodeList();
        if (session is not null)
        {
            contentChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:10px;padding:8px 10px;border-radius:var(--arc-radius-control,6px);background-color:var(--arc-surface-muted);border:1px solid var(--arc-border);",
                Attributes = { ["data-slot"] = "migration-source-card" },
                Children =
                [
                    new AgentIcon { AgentId = session.AgentId, AgentName = sourceName, Size = 20 },
                    new Div
                    {
                        Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;",
                        Children =
                        [
                            new Span
                            {
                                Style = "font-size:var(--arc-type-sm,13px);font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                                Children = [new Text(string.IsNullOrWhiteSpace(session.Title) ? session.SessionId : session.Title)],
                            },
                            new Span
                            {
                                Class = "octo-dialog-hint",
                                Children = [new Text(sourceMeta)],
                            },
                        ],
                    },
                ],
            });
        }

        contentChildren.Add(new Div
        {
            Class = "octo-dialog-field",
            Children =
            [
                new Text(L(AppLangResourceKind.MigrateTarget)) { Class = "octo-dialog-label" },
                new Div
                {
                    Style = "border:1px solid var(--arc-border);border-radius:var(--arc-radius-control,6px);overflow:hidden;max-height:220px;display:flex;flex-direction:column;",
                    Children =
                    [
                        new ScrollArea
                        {
                            Orientation = ScrollOrientation.Vertical,
                            ShowFadeMask = false,
                            Class = "flex-1 min-h-0",
                            Children = new NodeList
                            {
                                new Div
                                {
                                    Style = "display:flex;flex-direction:column;",
                                    Children = targetRows,
                                },
                            },
                        },
                    ],
                },
            ],
        });

        var modeChildren = new NodeList
        {
            new Text(L(AppLangResourceKind.MigrateKind)) { Class = "octo-dialog-label" },
            new SegmentedControl
            {
                Options =
                [
                    new SegmentedOption(NativeValue, L(AppLangResourceKind.MigrateNative)),
                    new SegmentedOption(HandoffValue, L(AppLangResourceKind.MigrateHandoff)),
                ],
                Value = _mode,
                Size = ControlSize.Small,
                ValueChanged = SetMode,
                Rest = new AttributeDictionary { ["aria-label"] = L(AppLangResourceKind.MigrateKind) },
            },
        };

        var nativeHint = _selected is null
            ? string.Empty
            : CanNative
                ? AppLangResources.Format(AppLangResourceKind.MigrateNativeHint, _selected.Agent.Name)
                : AppLangResources.Format(AppLangResourceKind.MigrateNativeMissing, sourceName, _selected.Agent.Name);

        if (_mode == NativeValue && !string.IsNullOrWhiteSpace(nativeHint))
        {
            modeChildren.Add(new Text(nativeHint) { Class = "octo-dialog-hint" });
        }

        if (_mode == HandoffValue)
        {
            modeChildren.Add(new Text(L(AppLangResourceKind.MigrateHandoffHint)) { Class = "octo-dialog-hint" });
        }

        if (!CanNative && !string.IsNullOrWhiteSpace(nativeHint))
        {
            modeChildren.Add(new Text(nativeHint) { Class = "octo-dialog-hint" });
        }

        contentChildren.Add(new Div { Class = "octo-dialog-field", Children = modeChildren });

        if (_selected is { Accounts.Count: > 1 } selectedTarget)
        {
            var accountOptions = selectedTarget.Accounts
                .Select(static a => new SelectOption(a.Directory, a.Label))
                .ToList();
            contentChildren.Add(new Div
            {
                Class = "octo-dialog-field",
                Attributes = { ["data-slot"] = "migration-account-field" },
                Children =
                [
                    new Text(L(AppLangResourceKind.MigrateAccount)) { Class = "octo-dialog-label" },
                    new Select
                    {
                        Options = accountOptions,
                        Value = _accountDirectory ?? accountOptions[0].Value,
                        Size = ControlSize.Small,
                        ValueChanged = SetAccountDirectory,
                        Rest = new AttributeDictionary { ["aria-label"] = L(AppLangResourceKind.MigrateAccount) },
                    },
                ],
            });
        }

        contentChildren.Add(new Checkbox
        {
            Checked = _includeToolOutput,
            Label = L(AppLangResourceKind.MigrateToolOutput),
            CheckedChanged = SetIncludeToolOutput,
            Rest = new AttributeDictionary { ["data-dialog-toggle"] = "migration-tool-output" },
        });

        if (_mode == HandoffValue)
        {
            contentChildren.Add(new Checkbox
            {
                Checked = _recentOnly,
                Label = L(AppLangResourceKind.MigrateRecentOnly),
                CheckedChanged = SetRecentOnly,
                Rest = new AttributeDictionary { ["data-dialog-toggle"] = "migration-recent-only" },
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
                    L(AppLangResourceKind.MigrateTitle),
                    L(AppLangResourceKind.MigrateDescription),
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                AwDialogUiHelper.BuildFooter(
                    L(AppLangResourceKind.Cancel),
                    L(AppLangResourceKind.MigrateConfirm),
                    ButtonVariant.Primary,
                    confirmDisabled: Choice is null,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "session-migration-dialog-body";
        root.Attributes["data-mode"] = _mode;
        return root;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _includeToolOutput = true;
        _recentOnly = false;
        _selected = null;
        _mode = HandoffValue;
        _accountDirectory = null;

        if (Request?.Targets is { Count: > 0 } targets)
        {
            // Prefer the first target that supports full native history, else the first available target.
            var first = targets.FirstOrDefault(static t => t.Kinds.Contains(SessionMigrationKind.Native))
                ?? targets.FirstOrDefault(static t => t.Kinds.Count > 0);
            if (first is not null)
            {
                ApplySelectedTarget(first);
            }
        }
    }

    private void ApplySelectedTarget(AwSessionMigrationTarget target)
    {
        _selected = target;
        _mode = target.Kinds.Contains(SessionMigrationKind.Native) ? NativeValue : HandoffValue;
        _accountDirectory = target.Accounts.FirstOrDefault()?.Directory;
    }

    private static string L(AppLangResourceKind key) => AppLangResources.Get(key);

    protected override bool PropsEqual(Component other) =>
        other is AwSessionMigrationDialogView o && ReferenceEquals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwSessionMigrationDialogView)other;
        if (!ReferenceEquals(Request, o.Request))
        {
            _initialized = false;
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}
