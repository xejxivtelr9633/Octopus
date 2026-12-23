using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileDialog = AwA.Arc.Mobile.Dialog;
using MobileSwitch = AwA.Arc.Mobile.Switch;

namespace Octopus.Mobile.Conversations;

/// <summary>The sheets the composer opens: attach, model and effort, mode and permissions, and clearing the queue.</summary>
internal sealed class ConversationSheets : AwAUI.UI.Component
{
    /// <summary>Some agents offer hundreds of models. The search narrows them; the sheet never lays out more than this.</summary>
    internal const int MaxListedModels = 60;
    private const int SearchFromModels = 8;

    private string _search = string.Empty;
    private ComposerSheet _shown;
    private ConversationDetails? _shownDetails;

    public required ConversationComposerState State { get; set; }
    public required Action<bool> OnAttach { get; set; }
    public required Action<string, string, string?> OnSetOption { get; set; }
    public required Action OnClearQueue { get; set; }
    public int LanguageRevision { get; set; }

    protected override bool PropsEqual(AwAUI.UI.Component other) =>
        other is ConversationSheets o && ReferenceEquals(o.State, State) && o.LanguageRevision == LanguageRevision;

    protected override void AdoptProps(AwAUI.UI.Component other)
    {
        var o = (ConversationSheets)other;
        if (IsMounted) State.Changed -= OnStateChanged;
        State = o.State;
        OnAttach = o.OnAttach;
        OnSetOption = o.OnSetOption;
        OnClearQueue = o.OnClearQueue;
        LanguageRevision = o.LanguageRevision;
        if (IsMounted) State.Changed += OnStateChanged;
    }

    protected override void OnMount() => State.Changed += OnStateChanged;

    protected override void OnUnmount() => State.Changed -= OnStateChanged;

    private void OnStateChanged()
    {
        // Typing changes the state too, and must not rebuild a closed sheet.
        if (_shown == State.Sheet && (_shown == ComposerSheet.None || ReferenceEquals(_shownDetails, State.Details))) return;
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        if (_shown != State.Sheet) _search = string.Empty;
        _shown = State.Sheet;
        _shownDetails = State.Details;
        return _shown switch
        {
            ComposerSheet.Attach => BuildAttach(),
            ComposerSheet.Model => BuildOptions(MobileLangResourceKind.ConversationModel, ModelSections()),
            ComposerSheet.Mode => BuildOptions(MobileLangResourceKind.ConversationMode, ModeSections()),
            ComposerSheet.ClearQueue => BuildClearQueue(),
            _ => new Div { Style = "display: none;" },
        };
    }

    private void OnOpenChanged(bool open)
    {
        if (!open) State.SetSheet(ComposerSheet.None);
    }

    private ActionSheet BuildAttach() => new()
    {
        Class = "mob-overlay-interactive",
        Open = true,
        OpenChanged = OnOpenChanged,
        CancelLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
        Actions =
        [
            new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.ConversationAttachImage), ArcIcons.Image, OnClick: () => Attach(isImage: true)),
            new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.ConversationAttachFile), ArcIcons.Paperclip, OnClick: () => Attach(isImage: false)),
        ],
    };

    private void Attach(bool isImage)
    {
        State.SetSheet(ComposerSheet.None);
        OnAttach(isImage);
    }

    private MobileDialog BuildClearQueue() => new()
    {
        Class = "mob-overlay-interactive",
        Open = true,
        OpenChanged = OnOpenChanged,
        DismissOnBackdrop = true,
        Title = MobileLangResources.Get(MobileLangResourceKind.ConversationQueueClearConfirmTitle),
        Message = MobileLangResources.Format(MobileLangResourceKind.ConversationQueueClearConfirmBody, State.Details.QueuedCount),
        Actions =
        [
            new DialogAction(MobileLangResources.Get(MobileLangResourceKind.Cancel), MobileButtonVariant.Tinted),
            new DialogAction(MobileLangResources.Get(MobileLangResourceKind.ConversationQueueClear), Destructive: true, OnClick: OnClearQueue),
        ],
    };

    private Sheet BuildOptions(MobileLangResourceKind title, List<Node> sections)
    {
        var body = new Div { Class = "mob-body", Children = [.. sections] };
        body.Attributes["data-testid"] = "conversation-options";
        return new Sheet
        {
            Class = "mob-overlay-interactive",
            Open = true,
            OpenChanged = OnOpenChanged,
            Title = MobileLangResources.Get(title),
            ShowGrabber = true,
            Detents = [0.7],
            Children = [body],
        };
    }

    private List<Node> ModelSections()
    {
        var choices = State.Details.Choices;
        var sections = new List<Node>();

        // Effort and the switches come first: below a long list of models nobody would find them.
        AddSection(sections, MobileLangResourceKind.ConversationEffort, AcpOptionKinds.Effort, choices.Efforts, choices.Effort);
        AddSwitch(sections, MobileLangResources.Get(MobileLangResourceKind.ConversationFastMode), null, choices.FastMode, AcpOptionKinds.Fast, null);
        AddSwitch(sections, MobileLangResources.Get(MobileLangResourceKind.ConversationThinkingMode), null, choices.ThinkingEnabled, AcpOptionKinds.Thinking, null);
        foreach (var option in choices.CustomOptions)
        {
            if (option.IsBoolean) AddSwitch(sections, option.Name, option.Description, option.BoolValue, AcpOptionKinds.Custom, option.Id);
            else AddSection(sections, option.Name, AcpOptionKinds.Custom, option.Choices, option.SelectedValue, option.Id);
        }

        var models = choices.Models;
        if (models.Count > SearchFromModels)
        {
            sections.Add(new TextField
            {
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.ConversationModelSearch),
                Value = _search,
                ValueChanged = value =>
                {
                    _search = value;
                    if (IsMounted) Invalidate();
                },
            });
            var query = _search.Trim();
            models =
            [
                .. models
                    .Where(m => m.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m => m.Id == choices.Model)
                    .Take(MaxListedModels),
            ];
        }

        AddSection(sections, MobileLangResourceKind.ConversationModel, AcpOptionKinds.Model, models, choices.Model);
        return sections;
    }

    private List<Node> ModeSections()
    {
        var choices = State.Details.Choices;
        var sections = new List<Node>();
        AddSection(
            sections,
            choices.Permissions.Count > 0 ? MobileLangResourceKind.ConversationAgentMode : MobileLangResourceKind.ConversationMode,
            AcpOptionKinds.Mode,
            choices.Modes,
            choices.Mode);
        AddSection(sections, MobileLangResourceKind.ConversationMode, AcpOptionKinds.Permission, choices.Permissions, choices.Permission);
        return sections;
    }

    private void AddSection(List<Node> sections, MobileLangResourceKind title, string kind, IReadOnlyList<ConversationOption> options, string? selected) =>
        AddSection(sections, MobileLangResources.Get(title), kind, options, selected, null);

    private void AddSection(
        List<Node> sections,
        string title,
        string kind,
        IReadOnlyList<ConversationOption> options,
        string? selected,
        string? configId)
    {
        if (options.Count == 0) return;
        var rows = new NodeList();
        foreach (var option in options)
        {
            var isSelected = string.Equals(option.Id, selected, StringComparison.Ordinal);
            var row = new ListItem
            {
                Key = option.Id,
                Title = option.Label,
                Description = string.Equals(option.Detail, option.Label, StringComparison.OrdinalIgnoreCase) ? null : option.Detail,
                Selected = isSelected,
                Rest = new AttributeDictionary { ["data-testid"] = $"option-{kind}-{option.Id}" },
                OnClick = _ =>
                {
                    State.SetSheet(ComposerSheet.None);
                    if (!isSelected) OnSetOption(kind, option.Id, configId);
                },
            };
            rows.Add(row);
        }

        sections.Add(new Div
        {
            Key = $"{kind}:{configId}",
            Class = "mob-option-section",
            Children = [new Text(title) { Class = "mob-card-muted" }, new ListGroup { Inset = false, Children = rows }],
        });
    }

    private void AddSwitch(List<Node> sections, string title, string? description, bool? value, string kind, string? configId)
    {
        if (value is not { } isOn) return;
        sections.Add(new MobileSwitch
        {
            Key = $"{kind}:{configId}",
            Label = title,
            Description = description,
            Checked = isOn,
            CheckedChanged = next => OnSetOption(kind, next ? "true" : "false", configId),
        });
    }
}
