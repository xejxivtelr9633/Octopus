using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

/// <summary>An app sets and removes the account's picture at the relay with its access token.</summary>
public class RelayAvatarUploadTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    [Fact]
    public async Task APictureIsUploadedAndComesBackAsAnAddress()
    {
        await using var relay = new FakeRelay();
        var endpoint = RelayEndpoint.TryCreate(relay.Url, FakeRelay.Token)!;

        var account = await RelayAccountClient.UploadAvatarAsync(endpoint, Png);

        Assert.StartsWith(relay.Url + "/api/avatars/id-shared?v=", account.AvatarUrl);
        Assert.Equal(account.AvatarUrl, relay.AvatarOf("shared"));
    }

    [Fact]
    public async Task RemovingItClearsTheAddress()
    {
        await using var relay = new FakeRelay();
        var endpoint = RelayEndpoint.TryCreate(relay.Url, FakeRelay.Token)!;
        await RelayAccountClient.UploadAvatarAsync(endpoint, Png);

        var account = await RelayAccountClient.RemoveAvatarAsync(endpoint);

        Assert.Null(account.AvatarUrl);
        Assert.Null(relay.AvatarOf("shared"));
    }

    [Fact]
    public async Task APictureOverTheLimitIsNotSentAtAll()
    {
        await using var relay = new FakeRelay();
        var endpoint = RelayEndpoint.TryCreate(relay.Url, FakeRelay.Token)!;

        var failure = await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.UploadAvatarAsync(endpoint, new byte[RelayAccountClient.MaxAvatarBytes + 1]));

        Assert.Equal(RelayFailure.Rejected, failure.Failure);
        Assert.Equal("avatar_too_large", failure.Code);
        Assert.Null(relay.AvatarOf("shared"));
    }

    [Fact]
    public async Task WhatTheRelayRefusesComesBackWithItsReason()
    {
        await using var relay = new FakeRelay();
        var endpoint = RelayEndpoint.TryCreate(relay.Url, FakeRelay.Token)!;

        var notAPicture = await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.UploadAvatarAsync(endpoint, "hello, not a picture"u8.ToArray()));
        var empty = await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.UploadAvatarAsync(endpoint, []));

        Assert.Equal((RelayFailure.Rejected, "unsupported_image"), (notAPicture.Failure, notAPicture.Code));
        Assert.Equal((RelayFailure.Rejected, "avatar_empty"), (empty.Failure, empty.Code));
    }

    [Fact]
    public async Task ABadTokenIsUnauthorized()
    {
        await using var relay = new FakeRelay();
        var endpoint = RelayEndpoint.TryCreate(relay.Url, "not-the-token")!;

        var failure = await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.UploadAvatarAsync(endpoint, Png));

        Assert.Equal(RelayFailure.Unauthorized, failure.Failure);
    }
}
