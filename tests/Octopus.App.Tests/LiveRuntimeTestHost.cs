using System.Diagnostics;
using AwA.Arc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;

namespace Octopus.App.Tests;

/// <summary>The real DI graph and <see cref="AwWorkbenchRuntime"/> over a temporary data folder and home.</summary>
internal sealed class LiveRuntimeTestHost : IDisposable
{
    private readonly TempAppPaths _paths = new();

    private LiveRuntimeTestHost(Action<IServiceCollection>? overrides)
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        Directory.CreateDirectory(_paths.CacheDirectory);
        Directory.CreateDirectory(_paths.Home);
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(_paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(_paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(_paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(_paths.Home)));
            // Its default reads the agent transcripts of whoever runs the tests.
            services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp => new AgentSessionService(
                sp.GetRequiredService<IAgentAccountDiscovery>(),
                sp.GetServices<ISessionSource>(),
                sp.GetServices<ISessionConverter>(),
                sp.GetRequiredService<UserHome>().Path)));
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountDiscovery>(static sp => new AgentAccountDiscovery(
                sp.GetRequiredService<ISignalHub>(),
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                home: sp.GetRequiredService<UserHome>().Path)));
            overrides?.Invoke(services);
        };
        Runtime = AwAppHost.Get<AwWorkbenchRuntime>();
    }

    public AwWorkbenchRuntime Runtime { get; }

    public string Root => _paths.Root;

    public static async Task<LiveRuntimeTestHost> StartAsync(
        CancellationToken cancellationToken,
        Action<IServiceCollection>? overrides = null)
    {
        var host = new LiveRuntimeTestHost(overrides);
        await host.Runtime.InitializeAsync(cancellationToken);
        return host;
    }

    /// <summary>Creates a committed Git repository with one tracked file and opens it as the current project.</summary>
    public async Task<string> AddGitProjectAsync(string name, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(Root, name);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "README.md"), "# Sample\n", cancellationToken);
        RunGit(directory, "init", "-b", "main");
        RunGit(directory, "config", "user.email", "test@octopus.local");
        RunGit(directory, "config", "user.name", "OctopusTest");
        RunGit(directory, "add", ".");
        RunGit(directory, "commit", "-m", "Initial commit");
        await Runtime.AddProjectAsync(directory, name, activate: true, cancellationToken);
        return directory;
    }

    public static string RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("git did not start.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0
            ? output
            : throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {error}");
    }

    public void Dispose()
    {
        Runtime.Dispose();
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
        _paths.Dispose();
    }
}
