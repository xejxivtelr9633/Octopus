using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

public class OnboardingStorageTests
{
    private sealed class TestPaths(string dataDir) : IAppPaths
    {
        public string DataDirectory => dataDir;
        public string CacheDirectory => Path.Combine(dataDir, "cache");
    }

    [Fact]
    public void OnboardingProgressRoundTripsAsReadableStrings()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-onboarding-storage-");
        try
        {
            var paths = new TestPaths(dir.FullName);
            using (var store = new JsonSettingsStore(paths))
            {
                store.Update(s =>
                {
                    s.Onboarding.Status = OnboardingStatus.InProgress;
                    s.Onboarding.Step = OnboardingStep.Backend;
                    s.Onboarding.ProjectId = "p1";
                    s.Onboarding.AgentId = "claude";
                    s.Onboarding.BackendRef = "provider:abc";
                    s.Onboarding.Surface = AgentSurface.Gui;
                });
                store.Flush();
            }

            var json = File.ReadAllText(Path.Combine(dir.FullName, "settings.json"));
            Assert.Contains("\"status\": \"inProgress\"", json);
            Assert.Contains("\"step\": \"backend\"", json);

            using var reloaded = new JsonSettingsStore(paths);
            reloaded.Load();
            var o = reloaded.Current.Onboarding;
            Assert.Equal(OnboardingStatus.InProgress, o.Status);
            Assert.Equal(OnboardingStep.Backend, o.Step);
            Assert.Equal("p1", o.ProjectId);
            Assert.Equal("claude", o.AgentId);
            Assert.Equal("provider:abc", o.BackendRef);
            Assert.Equal(AgentSurface.Gui, o.Surface);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void MissingOnboardingBlockLoadsAsNotStarted()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-onboarding-storage-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "settings.json"), "{ \"version\": 1, \"onboarding\": null }");
            using var store = new JsonSettingsStore(new TestPaths(dir.FullName));
            store.Load();
            Assert.NotNull(store.Current.Onboarding);
            Assert.Equal(OnboardingStatus.NotStarted, store.Current.Onboarding.Status);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
