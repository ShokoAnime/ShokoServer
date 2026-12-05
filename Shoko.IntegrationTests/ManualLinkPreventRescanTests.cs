using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Video.Release;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.AniDB;
using Xunit;

#pragma warning disable CS0618
namespace Shoko.IntegrationTests;

/// <summary>
/// A manual link is saved with <see cref="IReleaseInfo.PreventRescan"/> set, so
/// no release provider rescans it on its own.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class ManualLinkPreventRescanTests(DatabaseMigrationFixture fixture)
{
    private const int AnimeID = 9_870_701;

    private const int EpisodeID = 9_870_702;

    [Fact]
    public async System.Threading.Tasks.Task AManualLink_IsSavedWithPreventRescan()
    {
        Assert.True(fixture.Success, fixture.FailureMessage);
        var videos = fixture.Services.GetRequiredService<VideoLocalRepository>();
        var releases = fixture.Services.GetRequiredService<StoredReleaseInfoRepository>();
        var links = fixture.Services.GetRequiredService<CrossRef_File_EpisodeRepository>();
        var episodes = fixture.Services.GetRequiredService<AniDB_EpisodeRepository>();
        var service = fixture.Services.GetRequiredService<IVideoReleaseService>();

        var video = new VideoLocal
        {
            Hash = $"{Guid.NewGuid():N}".ToUpperInvariant(),
            FileSize = 734_003_203,
            FileName = "video.mkv",
            DateTimeCreated = DateTime.Now,
            DateTimeUpdated = DateTime.Now,
        };
        videos.Save(video, false);
        episodes.Save(new AniDB_Episode
        {
            EpisodeID = EpisodeID,
            AnimeID = AnimeID,
            EpisodeType = EpisodeType.Episode,
            EpisodeNumber = 1,
            Description = string.Empty,
            DateTimeUpdated = DateTime.Now,
        });
        try
        {
            await service.SaveReleaseForVideo(video, new ReleaseInfo { CrossReferences = [ReleaseVideoCrossReference.ForAniDB(EpisodeID)] }, skipEvents: true);

            Assert.True(releases.GetByEd2kAndFileSize(video.Hash, video.FileSize)!.PreventRescan);
        }
        finally
        {
            links.Delete(links.GetByEd2k(video.Hash).ToList());
            if (releases.GetByEd2kAndFileSize(video.Hash, video.FileSize) is { } row)
                releases.Delete(row);
            episodes.Delete(episodes.GetByAnimeID(AnimeID));
            videos.Delete(video);
        }
    }
}
