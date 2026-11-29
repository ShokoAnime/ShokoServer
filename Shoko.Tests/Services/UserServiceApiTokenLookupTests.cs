using System;
using System.Threading.Tasks;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
///   A plugin looking up an API token by its value and recording its use, as for a request to its own listener.
/// </summary>
public class UserServiceApiTokenLookupTests
{
    [Fact]
    public async Task AKnownTokenIsFoundWithItsUser()
    {
        var harness = new UserServiceApiTokenEventTests.Harness();
        var token = await harness.Service.GenerateApiTokenForUser(harness.Users[0], "jellyfin-web");

        var found = harness.Service.GetApiToken(token.Token);

        Assert.Equal((token.Token, "jellyfin-web", 1), (found?.Token, found?.Device, found?.User.LocalID));
        Assert.Null(harness.Service.GetApiToken(Guid.NewGuid().ToString()));
        Assert.Null(harness.Service.GetApiToken("not a token"));
    }

    [Fact]
    public async Task RecordingAUseWritesWhenItWasLastUsed()
    {
        var harness = new UserServiceApiTokenEventTests.Harness();
        var token = await harness.Service.GenerateApiTokenForUser(harness.Users[0], "jellyfin-web");
        var before = DateTime.UtcNow.AddSeconds(-1);
        Assert.Null(harness.Service.GetApiToken(token.Token)?.LastUsedAt);

        Assert.True(harness.Service.RecordApiTokenUse(token));
        Assert.True(harness.Service.GetApiToken(token.Token)?.LastUsedAt >= before);

        await harness.Service.InvalidateApiToken(token);
        Assert.False(harness.Service.RecordApiTokenUse(token));
    }
}
