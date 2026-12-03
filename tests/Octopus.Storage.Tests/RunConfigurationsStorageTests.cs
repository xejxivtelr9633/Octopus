using Octopus.Core.Projects;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class RunConfigurationsStorageTests
{
    [Fact]
    public async Task RunConfigurations_round_trip_through_JsonProjectStore_without_secret_values()
    {
        using var paths = new TempPaths();
        var config1 = new ProjectRunConfiguration
        {
            Id = "rc-dev",
            Name = "Dev server",
            Command = "npm run dev",
            WorkingDirectory = "apps/web",
            Env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PORT"] = "5173",
                ["API_TOKEN"] = "SHOULD-BE-STRIPPED",
            },
            SecretEnvKeys = ["API_TOKEN"],
        };
        var config2 = new ProjectRunConfiguration
        {
            Id = "rc-test",
            Name = "Unit tests",
            Command = "npm test",
            WorkingDirectory = null,
            Env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CI"] = "true",
            },
        };

        var doc = new ProjectsDocument
        {
            ActiveProjectId = "p1",
            Projects =
            [
                new Project
                {
                    Id = "p1",
                    Name = "Demo",
                    Path = "/tmp/demo",
                    PreviousPaths = ["/tmp/demo-before-rename"],
                    RunConfigurations = [config1, config2],
                },
            ],
        };

        await new JsonProjectStore(paths).SaveAsync(doc, TestContext.Current.CancellationToken);
        var loaded = await new JsonProjectStore(paths).LoadAsync(TestContext.Current.CancellationToken);

        var rawJson = await File.ReadAllTextAsync(paths.ProjectsFile, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("SHOULD-BE-STRIPPED", rawJson, StringComparison.Ordinal);

        var project = Assert.Single(loaded.Projects);
        Assert.Equal(["/tmp/demo-before-rename"], project.PreviousPaths);
        Assert.Equal(2, project.RunConfigurations.Count);

        var dev = project.RunConfigurations[0];
        Assert.Equal("rc-dev", dev.Id);
        Assert.Equal("Dev server", dev.Name);
        Assert.Equal("npm run dev", dev.Command);
        Assert.Equal("apps/web", dev.WorkingDirectory);
        Assert.Equal("5173", dev.Env["PORT"]);
        Assert.False(dev.Env.ContainsKey("API_TOKEN"));
        Assert.Equal(["API_TOKEN"], dev.SecretEnvKeys);

        var test = project.RunConfigurations[1];
        Assert.Equal("rc-test", test.Id);
        Assert.Equal("Unit tests", test.Name);
        Assert.Equal("npm test", test.Command);
        Assert.Null(test.WorkingDirectory);
        Assert.Equal("true", test.Env["CI"]);
        Assert.Empty(test.SecretEnvKeys);
    }

    [Fact]
    public async Task Existing_projects_json_without_runConfigurations_loads_cleanly()
    {
        using var paths = new TempPaths();
        Directory.CreateDirectory(paths.DataDirectory);
        await File.WriteAllTextAsync(
            paths.ProjectsFile,
            """{ "version": 1, "projects": [ { "id": "p1", "name": "Legacy", "path": "/tmp/legacy" } ] }""",
            TestContext.Current.CancellationToken);

        var loaded = await new JsonProjectStore(paths).LoadAsync(TestContext.Current.CancellationToken);
        var project = Assert.Single(loaded.Projects);
        Assert.NotNull(project.RunConfigurations);
        Assert.Empty(project.RunConfigurations);
    }
}
