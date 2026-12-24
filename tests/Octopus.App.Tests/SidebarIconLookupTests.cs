using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Sidebar;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SidebarIconLookupTests
{
    private sealed class CountingPaths(string root) : IAppPaths
    {
        public int DataReads { get; private set; }

        public string DataDirectory
        {
            get
            {
                DataReads++;
                return Path.Combine(root, "data");
            }
        }

        public string CacheDirectory => Path.Combine(root, "cache");
    }

    /// <summary>Reading the data directory creates it, and the rail looks up every icon on the UI thread each time it is rebuilt.</summary>
    [Fact]
    public void IconLookup_AsksForTheDataDirectoryOncePerHost()
    {
        using var session = AwTestApp.Fresh();
        var first = new CountingPaths(session.Paths.Root);
        var second = new CountingPaths(session.Paths.Root);

        try
        {
            foreach (var paths in new[] { first, second })
            {
                AwAppHost.Reset();
                AwAppHost.PlatformBackend = null;
                AwAppHost.ConfigureOverrides = services => services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
                _ = AwAppHost.Get<IAppPaths>();
                var before = paths.DataReads;

                for (var i = 0; i < 50; i++) _ = AwSidebarStyles.TryLoadIconImage(null, $"project-{i % 5}");

                Assert.Equal(before + 1, paths.DataReads);
            }
        }
        finally
        {
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.Reset();
        }
    }
}
