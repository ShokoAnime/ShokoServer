using Shoko.Server.Providers.AniDB.HTTP;
using Xunit;

namespace Shoko.Tests.Providers.AniDB;

/// <summary>
///   Which AniDB HTTP answers are read as a coded error, the kind that can
///   refuse a request.
/// </summary>
public class AnidbHttpErrorTests
{
    [Theory]
    [InlineData("<error code=\"310\">illegal input or access denied</error>", 310, "illegal input or access denied")]
    [InlineData("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<error code=\"330\">mylist empty</error>", 330, "mylist empty")]
    [InlineData("<error code=\"500\">server busy</error>", 500, "server busy")]
    public void ACodedError_IsRead(string response, int code, string text)
    {
        Assert.True(HttpRequest<string>.TryReadError(response, out var errorCode, out var errorText));
        Assert.Equal(code, errorCode);
        Assert.Equal(text, errorText);
    }

    [Theory]
    [InlineData("<error>Banned</error>")]
    [InlineData("<error>Anime not found</error>")]
    [InlineData("<mylist uid=\"1\"><error code=\"310\">nested</error></mylist>")]
    [InlineData("<anime id=\"1\"><title>error</title></anime>")]
    [InlineData("<error code=\"310\">unclosed")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElse_IsNotACodedError(string? response)
        => Assert.False(HttpRequest<string>.TryReadError(response, out _, out _));
}
