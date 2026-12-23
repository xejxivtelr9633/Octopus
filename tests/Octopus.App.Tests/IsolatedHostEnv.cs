using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

internal sealed class IsolatedHostEnv : IDisposable
{
    public IsolatedHostEnv()
    {
        Paths = new TempAppPaths();
        Directory.CreateDirectory(Paths.DataDirectory);
        Directory.CreateDirectory(Paths.CacheDirectory);
        Directory.CreateDirectory(Paths.Home);

        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
    }

    public TempAppPaths Paths { get; }

    public string Root => Paths.Root;

    public void ConfigureHost(PlatformBackend? platform = null, Action<IServiceCollection>? extraOverrides = null)
    {
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = platform;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
            extraOverrides?.Invoke(services);
        };
    }

    public void Dispose() => Paths.Dispose();
}
