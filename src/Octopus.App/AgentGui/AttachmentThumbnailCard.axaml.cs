using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Octopus.App.AgentGui;

/// <summary>A picture attachment drawn as a thumbnail card; clicking it opens the picture full size in the conversation image viewer.</summary>
public partial class AttachmentThumbnailCard : UserControl
{
    /// <summary>Side of the square card (dp), inside the 48–64 dp range.</summary>
    public const double CardSize = 56;

    private bool _opening;

    public AttachmentThumbnailCard()
    {
        InitializeComponent();
        Card.Tapped += OnCardTapped;
        Card.PointerEntered += (_, _) => Card.Cursor = DataContext is AttachmentChipViewModel { CanPreview: true }
            ? new Cursor(StandardCursorType.Hand)
            : Cursor.Default;
    }

    private async void OnCardTapped(object? sender, TappedEventArgs e)
    {
        if (_opening || DataContext is not AttachmentChipViewModel { CanPreview: true } chip) return;
        // The remove button sits on the card; its own click is not a preview request.
        if (e.Source is Control source && source.FindAncestorOfType<Button>() is not null) return;
        e.Handled = true;
        _opening = true;
        try
        {
            if (await chip.LoadOriginalAsync() is { } original)
            {
                ConversationImageViewer.Show(this, original, chip.Label);
            }
        }
        finally
        {
            _opening = false;
        }
    }
}
