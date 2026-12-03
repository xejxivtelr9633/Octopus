using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using StreamMark.Avalonia.Rendering;

namespace Octopus.App.AgentGui;

/// <summary>Opens a conversation picture (a generated image thumbnail or an image attachment) full size in StreamMark's viewer.</summary>
internal static class ConversationImageViewer
{
    /// <summary>
    /// Shows <paramref name="original"/> over <paramref name="anchor"/>'s window and releases its full-size decode when the
    /// viewer closes. Returns false (and releases it at once) when the viewer could not be shown.
    /// </summary>
    public static bool Show(Visual anchor, ConversationOriginalImage original, string? caption)
    {
        if (!anchor.IsAttachedToVisualTree())
        {
            original.Dispose();
            return false;
        }
        EnsureOverlayLayer(anchor);
        var viewer = ImageViewer.Show(anchor, original.Image, caption);
        if (viewer is null)
        {
            original.Dispose();
            return false;
        }
        viewer.Closed += (_, _) => original.Dispose();
        return true;
    }

    /// <summary>Avalonia 12 creates a window's overlay layer on demand; the image viewer mounts there, so make sure it exists.</summary>
    public static void EnsureOverlayLayer(Visual anchor)
    {
        if (OverlayLayer.GetOverlayLayer(anchor) is not null) return;
        var manager = anchor.FindAncestorOfType<VisualLayerManager>()
            ?? TopLevel.GetTopLevel(anchor)?.FindDescendantOfType<VisualLayerManager>();
        if (manager is not null && !manager.EnableOverlayLayer)
        {
            manager.EnableOverlayLayer = true;
        }
    }
}
