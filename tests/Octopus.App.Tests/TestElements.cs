using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Tests;

/// <summary>Attribute lookup and real pointer clicks for mounted views.</summary>
internal static class TestElements
{
    public static Element? Find(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (Find(child, name, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    public static Element? FindByAttribute(this AwMountedNodeHandle handle, string name, string value) =>
        Find(handle.Root.RootElement, name, value);

    /// <summary>Presses and releases the left button at the center of the element, then renders.</summary>
    public static void ClickAttribute(this AwMountedNodeHandle handle, string name, string value) =>
        handle.Click(handle.FindByAttribute(name, value) ?? throw new InvalidOperationException($"No element with {name}='{value}'."));

    public static void Click(this AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        Send(RawPointerEventType.Down, PointerButtons.Left, 10);
        Send(RawPointerEventType.Up, PointerButtons.None, 30);
        handle.Session.PumpFrames(2);

        void Send(RawPointerEventType type, PointerButtons pressed, int milliseconds)
        {
            var pointer = new RawPointerEvent(
                type,
                PointerType.Mouse,
                pointerId: 1,
                center,
                PointerButtons.Left,
                pressed,
                KeyModifiers.None,
                TimeSpan.FromMilliseconds(milliseconds));
            handle.Window.SendPointer(in pointer);
        }
    }
}
