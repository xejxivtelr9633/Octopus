using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

/// <summary>The picture address a relay reports for an account: kept only when it is something worth fetching.</summary>
public class RelayAvatarUrlTests
{
    [Theory]
    [InlineData("https://octoterm.si/api/avatars/abc?v=0123456789abcdef", "https://octoterm.si/api/avatars/abc?v=0123456789abcdef")]
    [InlineData("http://127.0.0.1:8080/api/avatars/abc", "http://127.0.0.1:8080/api/avatars/abc")]
    [InlineData("https://avatars.githubusercontent.com/u/1?v=4", "https://avatars.githubusercontent.com/u/1?v=4")]
    public void AnAbsoluteWebAddressIsKept(string value, string expected)
    {
        Assert.Equal(expected, RelayAccountInfo.CleanAvatarUrl(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/api/avatars/abc")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("https://user:secret@example.com/a.png")]
    public void AnythingElseIsDropped(string? value)
    {
        Assert.Null(RelayAccountInfo.CleanAvatarUrl(value));
    }

    [Fact]
    public void AnAddressThatIsTooLongIsDropped()
    {
        Assert.Null(RelayAccountInfo.CleanAvatarUrl("https://example.com/" + new string('a', RelayAccountInfo.MaxAvatarUrlLength)));
    }
}
