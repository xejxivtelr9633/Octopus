using Avalonia.Controls;

namespace Octopus.Mobile.Bots;

public sealed partial class BotGroupDetailPage
{
    // Leave transcript space even when the keyboard reduces the available room height.
    private void OnRoomBodySizeChanged(object? sender, SizeChangedEventArgs e) =>
        ApprovalsDock.MaxHeight = e.NewSize.Height * 0.6;
}
