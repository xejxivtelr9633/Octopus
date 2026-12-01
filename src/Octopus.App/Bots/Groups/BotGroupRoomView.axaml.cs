using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Services;
using StreamMark.Avalonia.Extensions;

namespace Octopus.App.Bots.Groups;

public partial class BotGroupRoomView : UserControl
{
    private BotGroupRoomViewModel? _model;
    private ScrollViewer? _transcriptScroller;

    public BotGroupRoomView()
    {
        InitializeComponent();
        MarkdownServices.SetServices(this, MarkdownImageCacheService.TryCurrent?.DefaultServices ?? AgentMarkdownLinks.DefaultServices);
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        TranscriptList.TemplateApplied += (_, _) => HookTranscriptScroller();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _model.FocusComposerRequested -= OnFocusComposerRequested;
        }
        _model = DataContext as BotGroupRoomViewModel;
        if (_model is not null)
        {
            _model.ScrollToBottomRequested += OnScrollToBottomRequested;
            _model.FocusComposerRequested += OnFocusComposerRequested;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(HookTranscriptScroller, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _transcriptScroller?.ScrollChanged -= OnTranscriptScrollChanged;
        _transcriptScroller = null;
        _model?.IsMentionPopupOpen = false;
    }

    private ScrollViewer? FindTranscriptScrollViewer() =>
        _transcriptScroller ??= TranscriptList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void HookTranscriptScroller()
    {
        var scroller = TranscriptList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (ReferenceEquals(scroller, _transcriptScroller))
        {
            UpdateScrollToBottomButton();
            return;
        }
        _transcriptScroller?.ScrollChanged -= OnTranscriptScrollChanged;
        _transcriptScroller = scroller;
        _transcriptScroller?.ScrollChanged += OnTranscriptScrollChanged;
        UpdateScrollToBottomButton();
    }

    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateScrollToBottomButton();

    private void UpdateScrollToBottomButton()
    {
        if (_transcriptScroller is null)
        {
            ScrollToBottomButton.IsVisible = false;
            return;
        }
        var remaining = _transcriptScroller.Extent.Height - _transcriptScroller.Viewport.Height - _transcriptScroller.Offset.Y;
        ScrollToBottomButton.IsVisible = remaining > 90;
    }

    private void OnScrollToBottomButtonClick(object? sender, RoutedEventArgs e)
    {
        FindTranscriptScrollViewer()?.ScrollToEnd();
        ScrollToBottomButton.IsVisible = false;
    }

    private void OnScrollToBottomRequested(object? sender, bool force)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (FindTranscriptScrollViewer() is not { } scroller)
            {
                return;
            }
            var remaining = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;
            if (force || remaining < 120)
            {
                scroller.ScrollToEnd();
                ScrollToBottomButton.IsVisible = false;
            }
            else
            {
                UpdateScrollToBottomButton();
            }
        }, DispatcherPriority.Background);
    }

    private void OnFocusComposerRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ComposerInput.Focus();
            var textLen = ComposerInput.Text?.Length ?? 0;
            var caret = _model is not null ? Math.Clamp(_model.ComposerCaretIndex, 0, textLen) : textLen;
            ComposerInput.CaretIndex = caret;
        }, DispatcherPriority.Input);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_model.IsMentionPopupOpen || _model.IsReplyPickerOpen || _model.IsPermissionPickerOpen || _model.IsImpactedFilesOpen)
            {
                _model.IsMentionPopupOpen = false;
                _model.IsReplyPickerOpen = false;
                _model.IsPermissionPickerOpen = false;
                _model.IsImpactedFilesOpen = false;
                e.Handled = true;
                return;
            }
        }

        if (_model.IsMentionPopupOpen)
        {
            if (e.Key == Key.Up && _model.MoveMentionSelection(-1))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.MoveMentionSelection(1))
            {
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Tab || (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
                && _model.CommitSelectedMention())
            {
                e.Handled = true;
                return;
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Key == Key.Up && _model.NavigateHistoryUp())
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.NavigateHistoryDown())
            {
                e.Handled = true;
                return;
            }
        }

        var quickApproveModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.Enter
            && e.KeyModifiers.HasFlag(quickApproveModifier)
            && string.IsNullOrWhiteSpace(_model.ComposerText)
            && _model.TryApproveSelectedPrimary())
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (e.KeyModifiers == KeyModifiers.None && _model.CanSend)
            {
                e.Handled = true;
                _ = _model.SendAsync();
            }
        }
    }
}
