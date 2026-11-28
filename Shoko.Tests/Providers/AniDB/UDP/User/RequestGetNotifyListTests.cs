using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Server.Providers.AniDB;
using Shoko.Server.Providers.AniDB.UDP;
using Shoko.Server.Providers.AniDB.UDP.User;
using Shoko.Server.Server;
using Xunit;

namespace Shoko.Tests.Providers.AniDB.UDP.User;

public class RequestGetNotifyListTests
{
    private static async Task<(AniDBNotifyType Type, int ID)[]> SendAsync(string rawResponse)
    {
        var handler = new Mock<IAniDbUdpRequestChannel>();
        handler.SetupGet(h => h.SessionID).Returns("session");
        handler.SetupGet(h => h.BanState).Returns(new AniDbBanState(AnidbBanType.UDP, 1, NullLogger<AniDbBanState>.Instance));
        handler.Setup(h => h.SendAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(rawResponse);
        var request = new RequestGetNotifyList(NullLoggerFactory.Instance, handler.Object);

        var response = await request.SendAsync(TestContext.Current.CancellationToken);

        return [.. response.Response.Select(notification => (notification.Type, notification.ID))];
    }

    [Fact]
    public async Task SendAsync_ReadsEveryLine()
    {
        var result = await SendAsync("291 NOTIFYLIST\nM|12345\nN|678\n");

        Assert.Equal([(AniDBNotifyType.Message, 12345), (AniDBNotifyType.Notification, 678)], result);
    }

    [Theory]
    [InlineData("291 NOTIFYLIST\nM|12345\nN|678\nM|12")]
    [InlineData("291 NOTIFYLIST\nM|12345\nN|678\nM|")]
    [InlineData("291 NOTIFYLIST\nM|12345\nN|678\nN")]
    public async Task SendAsync_LeavesOutTheLastLineOfACutResponse(string rawResponse)
    {
        var result = await SendAsync(rawResponse);

        Assert.Equal([(AniDBNotifyType.Message, 12345), (AniDBNotifyType.Notification, 678)], result);
    }

    [Fact]
    public async Task SendAsync_SkipsALineItCannotRead()
    {
        var result = await SendAsync("291 NOTIFYLIST\nM|12345\nX|1\nM|abc\nN|678\n");

        Assert.Equal([(AniDBNotifyType.Message, 12345), (AniDBNotifyType.Notification, 678)], result);
    }
}
