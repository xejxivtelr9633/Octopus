using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ArcMarkdown = TKCode.Arc.Markdown;

namespace Octopus.App.AgentGui;

/// <summary>
/// Selection bar of the timeline: once text in a message is selected, a small bar offers to quote it into the composer
/// or to start a new session with it. The timeline only finds the selection and shows the bar; what the two actions do
/// is up to the commands the host binds (called with the selected text).
/// </summary>
public partial class AgentTimelineView
{
    private const double SelectionBarGap = 12;
    private const double SelectionBarEdge = 8;

    public static readonly StyledProperty<ICommand?> QuoteSelectionCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(QuoteSelectionCommand));

    public static readonly StyledProperty<ICommand?> SideQuestSelectionCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(SideQuestSelectionCommand));

    private string? _selectionText;

    /// <summary>Quote reply: called with the selected text (Markdown for rendered messages). No command, no button.</summary>
    public ICommand? QuoteSelectionCommand
    {
        get => GetValue(QuoteSelectionCommandProperty);
        set => SetValue(QuoteSelectionCommandProperty, value);
    }

    /// <summary>New session with the selection: called with the selected text. No command, no button.</summary>
    public ICommand? SideQuestSelectionCommand
    {
        get => GetValue(SideQuestSelectionCommandProperty);
        set => SetValue(SideQuestSelectionCommandProperty, value);
    }

    private void InitializeSelectionBar()
    {
        // The press is seen before the controls handle it, so a click that starts a new selection or clears the old one
        // always hides the bar; the release shows it again if text ended up selected.
        AddHandler(PointerPressedEvent, OnSelectionPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnSelectionPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnSelectionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsInsideSelectionBar(e.Source)) return;
        HideSelectionBar();
    }

    private void OnSelectionPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (IsInsideSelectionBar(e.Source)) return;
        if (QuoteSelectionCommand is null && SideQuestSelectionCommand is null) return;

        var source = e.Source as Visual;
        var point = e.GetPosition(this);
        // The controls settle their selection while handling the release; read it afterwards.
        Dispatcher.UIThread.Post(() => ShowSelectionBar(source, point), DispatcherPriority.Background);
    }

    private bool IsInsideSelectionBar(object? source) =>
        source is Visual visual && (ReferenceEquals(visual, SelectionBar) || SelectionBar.IsVisualAncestorOf(visual));

    private void ShowSelectionBar(Visual? source, Point pointer)
    {
        var text = ReadSelection(source);
        if (string.IsNullOrWhiteSpace(text))
        {
            HideSelectionBar();
            return;
        }

        var canQuote = QuoteSelectionCommand?.CanExecute(text) == true;
        var canSideQuest = SideQuestSelectionCommand?.CanExecute(text) == true;
        if (!canQuote && !canSideQuest)
        {
            HideSelectionBar();
            return;
        }

        _selectionText = text;
        QuoteSelectionButton.IsVisible = canQuote;
        SideQuestSelectionButton.IsVisible = canSideQuest;

        // A control that is not visible measures to nothing, so it has to be shown before its size is known.
        SelectionBar.IsVisible = true;
        SelectionBar.Measure(Size.Infinity);
        var size = SelectionBar.DesiredSize;
        var x = Math.Clamp(pointer.X - size.Width / 2, SelectionBarEdge, Math.Max(SelectionBarEdge, Bounds.Width - size.Width - SelectionBarEdge));
        var above = pointer.Y - size.Height - SelectionBarGap;
        var y = above >= SelectionBarEdge ? above : pointer.Y + SelectionBarGap;
        SelectionBar.Margin = new Thickness(x, y, 0, 0);
    }

    private void HideSelectionBar()
    {
        _selectionText = null;
        if (SelectionBar.IsVisible) SelectionBar.IsVisible = false;
    }

    /// <summary>The text selected in the message the pointer was released over: Markdown for rendered text, plain otherwise.</summary>
    private string? ReadSelection(Visual? source)
    {
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case ArcMarkdown markdown when markdown.HasSelection:
                {
                    var selected = markdown.GetSelectedMarkdown();
                    return string.IsNullOrWhiteSpace(selected) ? markdown.GetSelectedText() : selected;
                }
                case SelectableTextBlock block when block.SelectionStart != block.SelectionEnd:
                    return block.SelectedText;
            }
        }
        return null;
    }

    private void OnQuoteSelectionClick(object? sender, RoutedEventArgs e) => RunSelectionCommand(QuoteSelectionCommand);

    private void OnSideQuestSelectionClick(object? sender, RoutedEventArgs e) => RunSelectionCommand(SideQuestSelectionCommand);

    private void RunSelectionCommand(ICommand? command)
    {
        // Clicking away clears the selection in the control, so the text was taken when the bar appeared.
        var text = _selectionText;
        HideSelectionBar();
        if (command is not null && text is not null && command.CanExecute(text)) command.Execute(text);
    }

    /// <summary>Shortcuts while the bar is up: quote reply ⌘⇧R, new session ⌘⇧N (Ctrl on Windows and Linux).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !SelectionBar.IsVisible) return;

        if (e.Key == Key.Escape)
        {
            HideSelectionBar();
            return;
        }

        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != (modifier | KeyModifiers.Shift)) return;
        var command = e.Key switch
        {
            Key.R when QuoteSelectionButton.IsVisible => QuoteSelectionCommand,
            Key.N when SideQuestSelectionButton.IsVisible => SideQuestSelectionCommand,
            _ => null,
        };
        if (command is null) return;
        e.Handled = true;
        RunSelectionCommand(command);
    }
}
