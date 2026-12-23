using System;
using Shoko.Abstractions.User;
using Shoko.Server.API.v3.Models.Shoko;
using Shoko.Server.Models.CrossReference;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.API;

/// <summary>
/// Covers the <c>LastVideoPlayedAt</c> of a series' user data: the latest watched date of its files, or <c>null</c> when none is watched.
/// </summary>
[Collection(nameof(RepoFactoryCollection))]
public class SeriesUserDataLastVideoPlayedAtTests
{
    private const int UserID = 3;

    private const int SeriesID = 21;

    private const int AnimeID = 31;

    private static RepoFactoryScope Library(params VideoLocal_User[] videoRows)
        => new RepoFactoryScope()
            .With<AnimeSeriesRepository, int, AnimeSeries>(row => row.AnimeSeriesID, [new() { AnimeSeriesID = SeriesID, AniDB_ID = AnimeID }])
            .With<VideoLocalRepository, int, VideoLocal>(row => row.VideoLocalID,
                [new() { VideoLocalID = 1, Hash = "A", FileSize = 1 }, new() { VideoLocalID = 2, Hash = "B", FileSize = 1 }])
            .With<CrossRef_File_EpisodeRepository, int, CrossRef_File_Episode>(row => row.CrossRef_File_EpisodeID,
                [
                    new() { CrossRef_File_EpisodeID = 1, AnimeID = AnimeID, EpisodeID = 1, Hash = "A", FileSize = 1 },
                    new() { CrossRef_File_EpisodeID = 2, AnimeID = AnimeID, EpisodeID = 2, Hash = "B", FileSize = 1 },
                ])
            .With<VideoLocal_UserRepository, int, VideoLocal_User>(row => row.VideoLocal_UserID, videoRows);

    private static Series.SeriesUserData UserData()
        => new((ISeriesUserData)new AnimeSeries_User { UserID = UserID, AnimeSeriesID = SeriesID });

    [Fact]
    public void ASeriesWithNoWatchedFileHasNone()
    {
        using var scope = Library(new VideoLocal_User { VideoLocal_UserID = 1, UserID = UserID, VideoLocalID = 1 });

        Assert.Null(UserData().LastVideoPlayedAt);
    }

    [Fact]
    public void TheLatestWatchedDateOfItsFilesIsGiven()
    {
        var earlier = new DateTime(2024, 5, 1, 20, 0, 0, DateTimeKind.Local);
        var later = earlier.AddDays(2);
        using var scope = Library(
            new VideoLocal_User { VideoLocal_UserID = 1, UserID = UserID, VideoLocalID = 1, WatchedDate = later },
            new VideoLocal_User { VideoLocal_UserID = 2, UserID = UserID, VideoLocalID = 2, WatchedDate = earlier }
        );

        Assert.Equal(later.ToUniversalTime(), UserData().LastVideoPlayedAt);
    }
}
