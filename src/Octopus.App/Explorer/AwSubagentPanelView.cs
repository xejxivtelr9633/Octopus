using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.UI;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Localization;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>SubagentPanelView</c>: compact single-line header with status icon, sibling switcher dropdown,
/// elapsed time and close button; the same <see cref="AwAgentTimelineView"/> as the main conversation; minimal footer
/// with metadata, stop and copy-conclusion actions.
/// </summary>
public sealed class AwSubagentPanelView : Component
{
    private AwSubagentPanelState? _subscribed;

    public AwSubagentPanelState State { get; set; } = new();

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        AwAgentGuiStyles.EnsureRegistered();
        Subscribe();
    }

    protected override void OnUnmount() => Unsubscribe();

    protected override Node Build()
    {
        var body = new NodeList();
        if (State.Messages.Count == 0)
        {
            body.Add(BuildEmptyHint());
        }
        else
        {
            body.Add(new AwAgentTimelineView
            {
                Key = "subagent-timeline",
                State = State.Conversation,
                MarkdownServices = AwMarkdownServicesFactory.Shared,
                StreamPadding = "10px 12px 14px 12px",
                ShowQuoteActions = State.CanQuote,
                OnQuoteMessage = quote => State.OnQuote?.Invoke(State.ParentItemId!, quote),
                OnLinkClicked = target => State.OnLinkClicked?.Invoke(target, State.Conversation.WorkingDirectory),
                OnOpenDiff = step => State.OnOpenDiff?.Invoke(step),
                OnCopyMessageText = text => State.OnCopyText?.Invoke(text),
            });
        }

        if (State.IsSwitcherOpen && State.HasMultipleSiblings)
        {
            body.Add(BuildSwitcherOverlay());
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "subagent-panel-view",
                ["data-subagent-id"] = State.SubagentId ?? string.Empty,
                ["data-state"] = StateName(State.State),
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0; background-color: var(--arc-background);",
            Children =
            {
                BuildHeader(),
                new Div
                {
                    Style = "position: relative; display: flex; flex-direction: column; flex: 1; min-height: 0; overflow: hidden;",
                    Children = body,
                },
                BuildFooter(),
            },
        };
    }

    private Div BuildEmptyHint()
    {
        var children = new NodeList();
        if (State.IsRunning)
        {
            children.Add(new AwArcSpinner { Size = 14f });
        }

        children.Add(new Span
        {
            Class = "octopus-explorer-hint",
            Children = { new Text(AppLangResources.Get(AppLangResourceKind.SubagentPanelNoMessages)) },
        });
        return new Div
        {
            Class = "octopus-subagent-empty",
            Attributes = { ["data-slot"] = "subagent-empty-hint" },
            Children = children,
        };
    }

    private Div BuildHeader()
    {
        var closeTip = AppLangResources.Get(AppLangResourceKind.SubagentPanelCloseTooltip);
        var switcherChildren = new NodeList
        {
            BuildStateIcon(State.State, size: 12),
            new Span
            {
                Class = "octopus-subagent-title",
                Attributes = { ["data-slot"] = "subagent-title" },
                Children = { new Text(State.DisplayTitle) },
            },
        };
        if (State.HasMultipleSiblings)
        {
            switcherChildren.Add(new Span
            {
                Style = "display: inline-flex; color: var(--arc-text-muted); flex-shrink: 0;",
                Children = [new Icon { Document = ArcIcons.ChevronDown, Size = "12px" }],
            });
        }

        return new Div
        {
            Class = "octopus-explorer-header octopus-subagent-header",
            Attributes = { ["data-slot"] = "subagent-panel-header" },
            Children =
            {
                new Div
                {
                    Class = State.HasMultipleSiblings ? "octopus-subagent-switcher clickable" : "octopus-subagent-switcher",
                    Attributes =
                    {
                        ["data-action"] = "subagent-switcher-toggle",
                        ["title"] = State.DisplayTitle,
                    },
                    OnClick = _ =>
                    {
                        if (State.HasMultipleSiblings)
                        {
                            State.IsSwitcherOpen = !State.IsSwitcherOpen;
                        }
                    },
                    Children = switcherChildren,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-subagent-meta",
                            Attributes = { ["data-slot"] = "subagent-elapsed" },
                            Children = { new Text(State.ElapsedText) },
                        },
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-action"] = "subagent-panel-close",
                                ["title"] = closeTip,
                                ["aria-label"] = closeTip,
                            },
                            OnClick = _ => State.Close(),
                            Children = [new Icon { Document = ArcIcons.X, Size = "13px" }],
                        },
                    },
                },
            },
        };
    }

    private Div BuildSwitcherOverlay()
    {
        var items = new NodeList();
        foreach (var sibling in State.Siblings)
        {
            var captured = sibling;
            items.Add(new Div
            {
                Key = captured.Id,
                Class = captured.IsSelected ? "octopus-subagent-sibling selected" : "octopus-subagent-sibling",
                Attributes =
                {
                    ["data-subagent-sibling"] = captured.Id,
                    ["data-selected"] = captured.IsSelected ? "true" : "false",
                },
                OnClick = _ => State.SelectSibling(captured.Id),
                Children =
                {
                    BuildStateIcon(captured.State, size: 11),
                    new Span
                    {
                        Class = "octopus-subagent-sibling-type",
                        Children = { new Text(captured.AgentType) },
                    },
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Style = "flex: 1; min-width: 0; font-size: var(--arc-type-xs, 11px);",
                        Children = { new Text(captured.Title) },
                    },
                    new Span
                    {
                        Class = "octopus-subagent-meta",
                        Style = "font-size: 10px; flex-shrink: 0;",
                        Children = { new Text(captured.MetaText) },
                    },
                },
            });
        }

        return new Div
        {
            Key = "subagent-switcher",
            Class = "octopus-subagent-switcher-overlay",
            Attributes = { ["data-slot"] = "subagent-switcher-menu" },
            Children = items,
        };
    }

    private Div BuildFooter()
    {
        var left = new NodeList();
        AddPart(State.AgentType, "octopus-subagent-meta accent", "flex-shrink: 0;");
        AddPart(State.Model, "octopus-subagent-meta", "max-width: 110px;");
        AddPart(State.ToolsText, "octopus-subagent-meta", "flex-shrink: 0;");
        AddPart(State.WorktreeIsolation, "octopus-subagent-meta accent", "max-width: 96px;");

        var right = new NodeList();
        if (State.CanStop)
        {
            right.Add(new Div
            {
                Attributes = { ["data-action"] = "subagent-stop" },
                Children =
                {
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ => State.Stop(),
                        Children = new NodeList
                        {
                            new Span
                            {
                                Style = "display: inline-flex; margin-right: 4px; color: var(--arc-danger);",
                                Children = [new Icon { Document = ArcIcons.Square, Size = "10px" }],
                            },
                            new Span
                            {
                                Style = "font-size: 11px;",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.AgentGuiSubagentStop)) },
                            },
                        },
                    },
                },
            });
        }

        if (State.HasCopyableConclusion)
        {
            right.Add(new Div
            {
                Attributes =
                {
                    ["data-action"] = "subagent-copy-conclusion",
                    ["title"] = AppLangResources.Get(AppLangResourceKind.SubagentPanelCopyConclusion),
                },
                Children =
                {
                    new CopyButton
                    {
                        Text = State.CopyableConclusion!,
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnCopy = _ => State.CopyConclusion(),
                    },
                },
            });
        }

        return new Div
        {
            Class = "octopus-subagent-footer",
            Attributes = { ["data-slot"] = "subagent-panel-footer" },
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0; overflow: hidden;",
                    Children = left,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children = right,
                },
            },
        };

        void AddPart(string? text, string cssClass, string style)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (left.Count > 0)
            {
                left.Add(new Span { Class = "octopus-explorer-hint", Children = { new Text("·") } });
            }

            left.Add(new Span { Class = cssClass, Style = style, Children = { new Text(text) } });
        }
    }

    private static Span BuildStateIcon(SubagentState state, int size) => new()
    {
        Class = state == SubagentState.Running ? "octopus-subagent-state" : $"octopus-subagent-state {StateName(state)}",
        Children =
        [
            state switch
            {
                SubagentState.Done => new Icon { Document = ArcIcons.Check, Size = $"{size}px" },
                SubagentState.Failed => new Icon { Document = ArcIcons.X, Size = $"{size}px" },
                SubagentState.Interrupted => new Icon { Document = ArcIcons.Minus, Size = $"{size}px" },
                _ => new AwArcSpinner { Size = 10f },
            },
        ],
    };

    private static string StateName(SubagentState state) => state switch
    {
        SubagentState.Done => "done",
        SubagentState.Failed => "failed",
        SubagentState.Interrupted => "interrupted",
        _ => "running",
    };

    private void Subscribe()
    {
        if (ReferenceEquals(_subscribed, State))
        {
            return;
        }

        Unsubscribe();
        _subscribed = State;
        _subscribed.PropertyChanged += OnStatePropertyChanged;
        _subscribed.Updated += OnStateUpdated;
        _subscribed.Messages.CollectionChanged += OnMessagesChanged;
        _subscribed.Activate(this);
    }

    private void Unsubscribe()
    {
        if (_subscribed is not { } state)
        {
            return;
        }

        _subscribed = null;
        state.PropertyChanged -= OnStatePropertyChanged;
        state.Updated -= OnStateUpdated;
        state.Messages.CollectionChanged -= OnMessagesChanged;
        state.Deactivate(this);
    }

    private void OnStatePropertyChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void OnStateUpdated(object? sender, EventArgs e) => Invalidate();

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    protected override bool PropsEqual(Component other) => other is AwSubagentPanelView next && ReferenceEquals(State, next.State);

    protected override void AdoptProps(Component other)
    {
        State = ((AwSubagentPanelView)other).State;
        if (IsMounted)
        {
            Subscribe();
        }
    }
}
