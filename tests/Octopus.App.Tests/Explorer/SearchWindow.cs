using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.FileSystem;
using Xunit;

namespace Octopus.App.Tests.Explorer;

internal sealed class SearchWindow : IDisposable
{
    private readonly IsolatedHostEnv _env = new();

    public SearchWindow(IFileSearchService? search = null)
    {
        Root = Directory.CreateDirectory(Path.Combine(_env.Root, "workspace")).FullName;
        _env.ConfigureHost(extraOverrides: services =>
        {
            if (search is not null) services.Replace(ServiceDescriptor.Singleton(search));
        });
        Runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        Runtime.ExplorerState.ProjectPath = Root;
    }

    public AwTestSession Session { get; } = AwTestApp.Fresh();
    public AwWorkbenchRuntime Runtime { get; }
    public string Root { get; }

    public static Element? Find(Element root, string slot)
    {
        if (root.GetAttribute("data-slot") == slot) return root;
        foreach (var child in root.Children)
        {
            if (Find(child, slot) is { } found) return found;
        }

        return null;
    }

    public static int CountRows(Element root, string slot)
    {
        var count = root.GetAttribute("data-slot") == slot ? 1 : 0;
        foreach (var child in root.Children) count += CountRows(child, slot);
        return count;
    }

    public static void Click(AwMountedNodeHandle view, string slot)
    {
        var element = Find(view.Root.RootElement, slot);
        Assert.NotNull(element);
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2));
        view.Window.SendPointer(new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10)));
        view.Window.SendPointer(new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20)));
    }

    public void Dispose()
    {
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AwAppHost.PlatformBackend = null;
        Session.Dispose();
        _env.Dispose();
    }
}
