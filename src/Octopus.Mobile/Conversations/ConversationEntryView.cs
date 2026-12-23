using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// One timeline entry. While a reply streams only the entry that changed is rebuilt; the others keep their parsed Markdown.
/// </summary>
internal sealed class ConversationEntryView : AwAUI.UI.Component
{
    private readonly Dictionary<string, HashSet<string>> _questionSelections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _questionFreeText = new(StringComparer.Ordinal);

    /// <summary>A finished run of work longer than this opens folded: it is history, and laying it all out is slow on a phone.</summary>
    internal const int FoldWorkFrom = 5;

    // What the reader opened or closed by hand; anything else follows the default.
    private readonly Dictionary<string, bool> _toggled = new(StringComparer.Ordinal);

    public required ConversationEntry Entry { get; set; }
    public required IRemoteWorkspace Workspace { get; set; }
    public required Action<string, IReadOnlyDictionary<string, List<string>>?, IReadOnlyDictionary<string, string>?> OnAnswer { get; set; }
    public int LanguageRevision { get; set; }

    // The callbacks always come from the same page instance, so a new delegate is no reason to rebuild.
    protected override bool PropsEqual(Component other) =>
        other is ConversationEntryView o
        && o.Entry == Entry
        && ReferenceEquals(o.Workspace, Workspace)
        && o.LanguageRevision == LanguageRevision;

    protected override void AdoptProps(Component other)
    {
        var o = (ConversationEntryView)other;
        Entry = o.Entry;
        Workspace = o.Workspace;
        OnAnswer = o.OnAnswer;
        LanguageRevision = o.LanguageRevision;
    }

    protected override Node Build()
    {
        var entry = Entry;
        var workspace = Workspace;
        if (entry.IsUser)
        {
            return BuildUserEntry(entry);
        }

        var parts = new List<Node>();
        if (entry.Blocks is { } blocks)
        {
            AddBlocks(parts, blocks, entry.IsStreaming);
        }
        else
        {
            if (entry.Steps is { Count: > 0 } steps)
            {
                AddWork(parts, "steps", [.. steps.Select(static (s, i) => new ConversationBlock($"step-{i}", ConversationBlockKind.Step, Step: s))], isRunning: false);
            }

            if (entry.Question is null && !string.IsNullOrEmpty(entry.Markdown)) parts.Add(MobileMarkdownRenderer.Build(entry.Markdown));
        }

        if (entry.ErrorText is { } errorText)
        {
            parts.Add(new Text(errorText) { Class = "mob-turn-error" });
        }

        if (entry.Question is { } question)
        {
            parts.Add(BuildQuestionCard(question));
        }

        if (entry.Approval is { } approval)
        {
            if (approval.IsResolved)
            {
                parts.Add(new Div
                {
                    Class = "mob-step-row",
                    Children =
                    [
                        new Text($"{MobileLangResources.Get(MobileLangResourceKind.ConversationResolved)}: {approval.Resolution}")
                        {
                            Style = "flex: 1 1 0; min-width: 0; overflow-wrap: anywhere; word-break: break-word;",
                        },
                    ],
                });
            }
            else
            {
                var approvalCard = new Div
                {
                    Class = "mob-perm-strip",
                    Children =
                    [
                        new Text(approval.Title) { Class = "mob-card-title" },
                        new Div
                        {
                            Class = "mob-code-view",
                            Children =
                            [
                                new Text(approval.CommandSummary)
                                {
                                    Style = "min-width: 0; max-width: 100%; white-space: pre-wrap; overflow-wrap: anywhere; word-break: break-word;",
                                },
                            ],
                        },
                        ActivityTabView.BuildTwoColumnActionButtons(
                            leftId: $"conv-deny-{approval.Id}",
                            leftLabel: MobileLangResources.Get(MobileLangResourceKind.Cancel),
                            leftVariant: MobileButtonVariant.Tinted,
                            leftDestructive: true,
                            leftClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: false),
                            rightId: $"conv-allow-{approval.Id}",
                            rightLabel: MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit),
                            rightVariant: MobileButtonVariant.Filled,
                            rightDestructive: false,
                            rightClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: true)),
                    ],
                };
                approvalCard.Attributes["data-testid"] = $"conv-approval-{approval.Id}";
                parts.Add(approvalCard);
            }
        }

        return new Div { Class = "mob-assistant-block", Children = [.. parts] };
    }

    private static Div BuildUserEntry(ConversationEntry entry)
    {
        var children = new NodeList();
        if (!string.IsNullOrEmpty(entry.Markdown))
        {
            children.Add(new Text(entry.Markdown)
            {
                Style = "min-width: 0; max-width: 100%; white-space: pre-wrap; overflow-wrap: anywhere; word-break: break-word;",
            });
        }

        foreach (var path in entry.Attachments ?? [])
        {
            var name = Path.GetFileName(path) is { Length: > 0 } file ? file : path;
            children.Add(new Div
            {
                Class = "mob-sent-attachment",
                Children =
                [
                    new Svg(ConversationAttachments.IsImageName(name) ? ArcIcons.Image : ArcIcons.Paperclip) { Class = "mob-inline-icon" },
                    new Text(name) { Class = "mob-one-line" },
                ],
            });
        }

        return new Div { Class = "mob-user-bubble", Children = children };
    }

    private void AddBlocks(List<Node> parts, IReadOnlyList<ConversationBlock> blocks, bool isStreaming)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.IsWork)
            {
                var run = new List<ConversationBlock>();
                while (i < blocks.Count && blocks[i].IsWork) run.Add(blocks[i++]);
                AddWork(parts, $"work:{block.Id}", run, isRunning: isStreaming && i == blocks.Count);
                i--;
                continue;
            }

            switch (block.Kind)
            {
                case ConversationBlockKind.Image:
                    parts.Add(new Div
                    {
                        Class = "mob-step-row",
                        Children = [new Svg(ArcIcons.Image) { Class = "mob-inline-icon" }, new Text(block.Text) { Class = "mob-step-target" }],
                    });
                    break;
                case ConversationBlockKind.Notice:
                    parts.Add(new Text(block.Text) { Class = "mob-card-muted" });
                    break;
                default:
                    parts.Add(MobileMarkdownRenderer.Build(block.Text));
                    break;
            }
        }
    }

    /// <summary>Thinking, tool calls and plans that followed each other, under one line that folds them.</summary>
    private void AddWork(List<Node> parts, string key, List<ConversationBlock> run, bool isRunning)
    {
        var failed = run.Count(static b => b.Step?.Failed == true);
        var label = isRunning
            ? MobileLangResources.Get(MobileLangResourceKind.ConversationWorking)
            : run.Count == 1
                ? MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCompletedSingleStep)
                : MobileLangResources.Format(MobileLangResourceKind.ConversationWorkCompletedSteps, run.Count);
        if (failed > 0) label += " · " + MobileLangResources.Format(MobileLangResourceKind.ConversationWorkFailedCount, failed);

        var isOpen = IsOpen(key, isRunning || run.Count < FoldWorkFrom);
        parts.Add(Fold(key, isOpen, "mob-work-header", [new Text(label) { Class = "mob-one-line" }]));
        if (!isOpen) return;

        foreach (var block in run)
        {
            switch (block.Kind)
            {
                case ConversationBlockKind.Thought:
                    AddThought(parts, block);
                    break;
                case ConversationBlockKind.Plan:
                    AddPlan(parts, block);
                    break;
                default:
                    if (block.Step is { } step) AddStep(parts, block.Id, step);
                    break;
            }
        }
    }

    private bool IsOpen(string key, bool byDefault) => _toggled.GetValueOrDefault(key, byDefault);

    /// <summary>A row that opens and closes what comes after it.</summary>
    private Div Fold(string key, bool isOpen, string rowClass, NodeList content)
    {
        content.Add(new Svg(isOpen ? ArcIcons.ChevronDown : ArcIcons.ChevronRight) { Class = "mob-inline-icon" });
        var row = new Div
        {
            Class = rowClass,
            Children = content,
            OnClick = _ =>
            {
                _toggled[key] = !isOpen;
                if (IsMounted) Invalidate();
            },
        };
        row.Attributes["role"] = "button";
        row.Attributes["aria-expanded"] = isOpen ? "true" : "false";
        row.Attributes["data-testid"] = $"fold-{key}";
        return row;
    }

    private void AddThought(List<Node> parts, ConversationBlock block)
    {
        var isOpen = IsOpen(block.Id, byDefault: false);
        var title = MobileLangResources.Get(block.IsStreaming ? MobileLangResourceKind.ConversationStepVerbThinkActive : MobileLangResourceKind.ConversationThought);
        parts.Add(Fold(
            block.Id,
            isOpen,
            "mob-step-row",
            [new Text(title) { Class = "mob-step-verb" }, new Text(isOpen ? string.Empty : FirstLine(block.Text)) { Class = "mob-step-target mob-one-line" }]));
        if (isOpen) parts.Add(new Text(block.Text.Trim()) { Class = "mob-thought" });
    }

    private void AddStep(List<Node> parts, string key, ConversationStep step)
    {
        var content = new NodeList
        {
            new Text(VerbOf(step)) { Class = step.Failed ? "mob-step-verb mob-step-failed" : "mob-step-verb" },
            new Text(step.Target) { Class = "mob-step-target" },
        };
        if (step.Added > 0) content.Add(new Text($"+{step.Added}") { Class = "mob-diff-added" });
        if (step.Removed > 0) content.Add(new Text($"−{step.Removed}") { Class = "mob-diff-removed" });
        if (step.ExitCode is { } code and not 0)
        {
            content.Add(new Text(MobileLangResources.Format(MobileLangResourceKind.ConversationExitCode, code)) { Class = "mob-step-failed" });
        }

        if (!step.HasDetail)
        {
            parts.Add(new Div { Class = "mob-step-row", Children = content });
            return;
        }

        var isOpen = IsOpen(key, byDefault: false);
        parts.Add(Fold(key, isOpen, "mob-step-row", content));
        if (!isOpen) return;

        var detail = new NodeList();
        AddDiff(detail, step.Diff);
        if (!string.IsNullOrEmpty(step.Output)) detail.Add(new Text(step.Output.TrimEnd()) { Class = "mob-step-output" });
        parts.Add(new Div { Class = "mob-step-detail", Children = detail });
    }

    /// <summary>One element per run of equal lines, not per line: a diff can have hundreds.</summary>
    private static void AddDiff(NodeList target, IReadOnlyList<string>? diff)
    {
        if (diff is null) return;
        for (var i = 0; i < diff.Count;)
        {
            var sign = SignOf(diff[i]);
            var start = i;
            while (i < diff.Count && SignOf(diff[i]) == sign) i++;
            target.Add(new Text(string.Join('\n', diff.Skip(start).Take(i - start)))
            {
                Class = sign switch
                {
                    '+' => "mob-step-output mob-diff-added",
                    '-' => "mob-step-output mob-diff-removed",
                    _ => "mob-step-output",
                },
            });
        }

        static char SignOf(string line) => line.Length > 0 && line[0] is '+' or '-' ? line[0] : ' ';
    }

    private static void AddPlan(List<Node> parts, ConversationBlock block)
    {
        var items = block.Plan ?? [];
        var rows = new NodeList
        {
            new Text(MobileLangResources.Format(MobileLangResourceKind.ConversationPlan, items.Count(static p => p.Status == "completed"), items.Count))
            {
                Class = "mob-step-verb",
            },
        };
        foreach (var item in items) rows.Add(ConversationTaskRow.Build(item.Content, item.Status, detail: null));
        parts.Add(new Div { Class = "mob-step-detail", Children = rows });
    }

    private static string VerbOf(ConversationStep step)
    {
        if (step.Kind is null) return step.Verb;
        var (running, done) = step.Kind switch
        {
            "read" => (MobileLangResourceKind.ConversationStepVerbReadActive, MobileLangResourceKind.ConversationStepVerbReadDone),
            "edit" => (MobileLangResourceKind.ConversationStepVerbEditActive, MobileLangResourceKind.ConversationStepVerbEditDone),
            "delete" => (MobileLangResourceKind.ConversationStepVerbDeleteActive, MobileLangResourceKind.ConversationStepVerbDeleteDone),
            "move" => (MobileLangResourceKind.ConversationStepVerbMoveActive, MobileLangResourceKind.ConversationStepVerbMoveDone),
            "search" => (MobileLangResourceKind.ConversationStepVerbSearchActive, MobileLangResourceKind.ConversationStepVerbSearchDone),
            "execute" => (MobileLangResourceKind.ConversationStepVerbExecActive, MobileLangResourceKind.ConversationStepVerbExecDone),
            "think" => (MobileLangResourceKind.ConversationStepVerbThinkActive, MobileLangResourceKind.ConversationStepVerbThinkDone),
            "fetch" => (MobileLangResourceKind.ConversationStepVerbFetchActive, MobileLangResourceKind.ConversationStepVerbFetchDone),
            _ => (MobileLangResourceKind.ConversationStepVerbOtherActive, MobileLangResourceKind.ConversationStepVerbOther),
        };
        return MobileLangResources.Get(step.IsRunning ? running : done);
    }

    private static string FirstLine(string text)
    {
        var line = text.AsSpan().Trim();
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0) line = line[..end];
        return line.Length > 160 ? line[..160].ToString() : line.ToString();
    }

    private Node BuildQuestionCard(ConversationQuestion question)
    {
        if (question.IsResolved)
        {
            return new Div
            {
                Class = "mob-step-row",
                Children =
                [
                    new Text($"{question.Title} — {MobileLangResources.Get(MobileLangResourceKind.ConversationResolved)}: {question.ResolvedSummary}")
                    {
                        Style = "flex: 1 1 0; min-width: 0; overflow-wrap: anywhere; word-break: break-word;",
                    },
                ],
            };
        }

        var singleDirect = question.Fields.Count == 1 && !question.Fields[0].MultiSelect && !question.Fields[0].AllowFreeText;
        var cardChildren = new List<Node>
        {
            new Text(question.Title) { Class = "mob-card-title" },
        };

        foreach (var field in question.Fields)
        {
            var capturedField = field;
            if (!string.IsNullOrWhiteSpace(capturedField.Prompt))
            {
                cardChildren.Add(new Text(capturedField.Prompt) { Class = "mob-card-muted" });
            }

            var key = capturedField.Id;
            _questionSelections.TryGetValue(key, out var selectedSet);

            foreach (var choice in capturedField.Choices)
            {
                var capturedChoice = choice;
                var isSelected = selectedSet is not null && selectedSet.Contains(capturedChoice.Id);
                var label = string.IsNullOrWhiteSpace(capturedChoice.Detail)
                    ? capturedChoice.Label
                    : $"{capturedChoice.Label} — {capturedChoice.Detail}";

                cardChildren.Add(new MobileButton
                {
                    Label = label,
                    Variant = isSelected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-choice-btn",
                    OnClick = ev =>
                    {
                        if (singleDirect)
                        {
                            var payload = new Dictionary<string, List<string>>(StringComparer.Ordinal)
                            {
                                [capturedField.Id] = [capturedChoice.Id],
                            };
                            OnAnswer(question.EntryId, payload, null);
                            return;
                        }

                        if (!_questionSelections.TryGetValue(key, out var set))
                        {
                            set = new HashSet<string>(StringComparer.Ordinal);
                            _questionSelections[key] = set;
                        }

                        if (capturedField.MultiSelect)
                        {
                            if (!set.Add(capturedChoice.Id))
                            {
                                set.Remove(capturedChoice.Id);
                            }
                        }
                        else
                        {
                            set.Clear();
                            set.Add(capturedChoice.Id);
                        }

                        if (IsMounted) Invalidate();
                    },
                });
            }

            if (capturedField.AllowFreeText)
            {
                _questionFreeText.TryGetValue(key, out var currentText);
                cardChildren.Add(new TextField
                {
                    Placeholder = MobileLangResources.Get(MobileLangResourceKind.ReplyPlaceholder),
                    Value = currentText ?? string.Empty,
                    ValueChanged = v =>
                    {
                        _questionFreeText[key] = v;
                        if (IsMounted) Invalidate();
                    },
                });
            }
        }

        if (!singleDirect)
        {
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => SubmitQuestion(question),
            });
        }

        var card = new Div
        {
            Class = "mob-perm-strip",
            Children = [.. cardChildren],
        };
        card.Attributes["data-testid"] = $"conv-question-{question.EntryId}";
        return card;
    }

    private void SubmitQuestion(ConversationQuestion question)
    {
        var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var freeText = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in question.Fields)
        {
            var key = field.Id;
            if (_questionSelections.TryGetValue(key, out var set) && set.Count > 0)
            {
                answers[field.Id] = [.. set];
            }
            if (_questionFreeText.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text))
            {
                freeText[field.Id] = text.Trim();
            }
        }

        OnAnswer(question.EntryId, answers, freeText.Count > 0 ? freeText : null);
    }
}
