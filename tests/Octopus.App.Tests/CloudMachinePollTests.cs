using Octopus.App.Remote;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudMachinePollTests
{
    [Fact]
    public async Task Poll_outlives_an_unreachable_relay_and_the_fast_rounds()
    {
        var asked = 0;
        var seen = new List<string>();
        var settled = await AwCloudAutoStartService.PollUntilSettledAsync(
            _ => ++asked switch
            {
                1 => Task.FromResult(Machine("starting")),
                2 => throw new RelayException(RelayFailure.Unreachable, "The relay cannot be reached."),
                <= AwCloudAutoStartService.FastPolls + 5 => Task.FromResult(Machine("starting")),
                _ => Task.FromResult(Machine("running")),
            },
            machine => seen.Add(machine.State),
            TimeSpan.Zero,
            TimeSpan.Zero,
            TestContext.Current.CancellationToken);

        Assert.Equal("running", settled.State);
        Assert.Equal("running", seen[^1]);
        Assert.Equal(AwCloudAutoStartService.FastPolls + 6, asked);
    }

    [Theory]
    [InlineData(RelayFailure.Unauthorized)]
    [InlineData(RelayFailure.HostOffline)]
    public async Task Poll_ends_when_asking_again_cannot_help(RelayFailure failure)
    {
        var asked = 0;
        var error = await Assert.ThrowsAsync<RelayException>(() => AwCloudAutoStartService.PollUntilSettledAsync(
            _ =>
            {
                asked++;
                throw new RelayException(failure, "no");
            },
            static _ => { },
            TimeSpan.Zero,
            TimeSpan.Zero,
            TestContext.Current.CancellationToken));

        Assert.Equal(failure, error.Failure);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Poll_stops_when_cancelled()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AwCloudAutoStartService.PollUntilSettledAsync(
            ct =>
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(Machine("starting"));
            },
            static _ => { },
            TimeSpan.Zero,
            TimeSpan.Zero,
            stop.Token));
    }

    private static CloudMachineInfo Machine(string state)
    {
        var at = DateTimeOffset.UnixEpoch;
        return new CloudMachineInfo(
            "machine-1", "Cloud", "free", "device-1", null, "slug", state, state, Online: false, Throttled: false, AgentBusy: false, "1", null,
            new CloudPlanInfo("free", "Free", 1000, 1024, 10, 10, 30, false, "free", 0, "CNY", "month", 1, true),
            new CloudUsageInfo("2026-12", 0, 0, 0, 0, 0, 0, 0, at),
            at, at, null, null);
    }
}
