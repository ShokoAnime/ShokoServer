using Moq;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.User;
using Shoko.Abstractions.Video;
using Shoko.Server.API.SignalR.Aggregate;
using Xunit;

namespace Shoko.Tests.API.SignalR;

/// <summary>
///   A video's events reach the users the API shows the video to: a video
///   linked to no known anime is kept from restricted users but admins.
/// </summary>
public class VideoEventAudienceTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void AVideoLinkedToNoAnime_IsHiddenFromRestrictedUsersButAdmins(bool restricted, bool admin, bool visible)
    {
        var video = Mock.Of<IVideo>(v => v.CrossReferences == new IVideoCrossReference[0]);

        Assert.Equal(visible, EventAudience.ForVideo(video, _ => null).IsVisibleTo(User(restricted, admin)));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void AVideoLinkedOnlyToUnknownAnime_IsHiddenFromRestrictedUsersButAdmins(bool restricted, bool admin, bool visible)
    {
        var video = Mock.Of<IVideo>(v => v.CrossReferences == new[] { Mock.Of<IVideoCrossReference>(xref => xref.AnidbAnimeID == 1) });

        Assert.Equal(visible, EventAudience.ForVideo(video, _ => null).IsVisibleTo(User(restricted, admin)));
    }

    private static IUser User(bool restricted, bool admin)
        => Mock.Of<IUser>(u => u.IsAdmin == admin && u.RestrictedTags == (restricted ? new IAnidbTag[] { Mock.Of<IAnidbTag>() } : new IAnidbTag[0]));
}
