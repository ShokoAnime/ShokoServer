using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Release;
using Shoko.Abstractions.Video.Services;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Builder;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.AniDB;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Server.Services;
using Xunit;

#pragma warning disable CS0618
namespace Shoko.IntegrationTests;

/// <summary>
///   A video whose file is moved or renamed on disk keeps its record, found
///   again at its new path by the file watcher, a scan for new files or a full
///   scan.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class MovedVideoFileTests : IDisposable
{
    private const int AnimeID = 9_870_801;

    private const int EpisodeID = 9_870_802;

    private readonly DatabaseMigrationFixture _fixture;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shoko-moved-{Guid.NewGuid():N}");

    private readonly ShokoManagedFolder _folder;

    public MovedVideoFileTests(DatabaseMigrationFixture fixture)
    {
        _fixture = fixture;
        Assert.True(fixture.Success, fixture.FailureMessage);
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        _folder = new() { Name = $"moved-{Guid.NewGuid():N}", Path = _root + Path.DirectorySeparatorChar };
        Get<ShokoManagedFolderRepository>().Save(_folder);

        // The hashing a scan queues waits, so only the test hashes its files.
        Get<IQueueScheduler>().SetJobTypeHeld(HashFileJobKey, true);
    }

    private static readonly string HashFileJobKey = JobTypeNames.Key(typeof(HashFileJob));

    private T Get<T>() where T : notnull
        => _fixture.Services.GetRequiredService<T>();

    private VideoService VideoService
        => (VideoService)Get<IVideoService>();

    private string PathOf(string relativePath)
        => Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    ///   Writes a file of its own content and hashes it, as the import does.
    /// </summary>
    private async Task<VideoLocal> Import(string relativePath, int size = 64 * 1024)
    {
        var content = new byte[size];
        Random.Shared.NextBytes(content);
        await File.WriteAllBytesAsync(PathOf(relativePath), content, TestContext.Current.CancellationToken);
        var result = await Get<IVideoHashingService>().GetHashesForPath(PathOf(relativePath), skipFindRelease: true, skipEvents: true, cancellationToken: TestContext.Current.CancellationToken);
        return (VideoLocal)result.Video;
    }

    private void Move(string from, string to)
        => File.Move(PathOf(from), PathOf(to));

    private VideoLocal? Reload(VideoLocal video)
        => Get<VideoLocalRepository>().GetByID(video.VideoLocalID);

    private static string[] PathsOf(VideoLocal video)
        => video.Places.Select(place => place.RelativePath.Replace('\\', '/')).Order().ToArray();

    private Task FullScan()
        => VideoService.ScanManagedFolder(_folder, new() { OnlyNewFiles = false, SkipEvents = true, CleanUpStructure = false });

    [Fact]
    public async Task AMovedFile_FoundByItsNewPath_KeepsItsVideo()
    {
        var video = await Import("a/video.mkv");
        Move("a/video.mkv", "b/video.mkv");

        await VideoService.NotifyVideoFileChangeDetected(_folder, "b/video.mkv", updateMylist: false);

        var kept = Reload(video);
        Assert.NotNull(kept);
        Assert.Equal(["b/video.mkv"], PathsOf(kept));
    }

    [Fact]
    public async Task AMovedFile_FoundByAScanForNewFiles_KeepsItsVideo()
    {
        var video = await Import("a/video.mkv");
        Move("a/video.mkv", "b/video.mkv");

        await VideoService.ScanManagedFolder(_folder, new() { OnlyNewFiles = true, SkipEvents = true, CleanUpStructure = false });

        var kept = Reload(video);
        Assert.NotNull(kept);
        Assert.Equal(["b/video.mkv"], PathsOf(kept));
    }

    [Fact]
    public async Task AMovedFile_FoundByAFullScan_KeepsItsVideo()
    {
        var video = await Import("a/video.mkv");
        Move("a/video.mkv", "b/video.mkv");

        await FullScan();

        var kept = Reload(video);
        Assert.NotNull(kept);
        Assert.Equal(["b/video.mkv"], PathsOf(kept));
    }

    [Fact]
    public async Task ARenamedFile_KeepsItsVideoThroughAFullScan_UntilHashingTakesTheLocationOver()
    {
        var video = await Import("a/video.mkv");
        Move("a/video.mkv", "a/renamed.mkv");

        await FullScan();

        Assert.Equal(["a/video.mkv"], PathsOf(Reload(video)!));

        await Get<IVideoHashingService>().GetHashesForPath(PathOf("a/renamed.mkv"), skipFindRelease: true, skipEvents: true, cancellationToken: TestContext.Current.CancellationToken);

        var kept = Reload(video);
        Assert.NotNull(kept);
        Assert.Equal(["a/renamed.mkv"], PathsOf(kept));
    }

    [Fact]
    public async Task ADeletedFile_IsRemovedByAFullScan_WhenNoNewFileCouldBeIt()
    {
        var video = await Import("a/video.mkv");
        var other = await Import("a/other.mkv", size: 32 * 1024);
        File.Delete(PathOf("a/video.mkv"));
        await File.WriteAllBytesAsync(PathOf("b/new.mkv"), new byte[48 * 1024], TestContext.Current.CancellationToken);

        await FullScan();

        Assert.Null(Reload(video));
        Assert.NotNull(Reload(other));
    }

    [Fact]
    public async Task AVideoRecognizedByItsStoredRelease_IsMarkedImported_WhenItComesBack()
    {
        var episodes = Get<AniDB_EpisodeRepository>();
        episodes.Save(new AniDB_Episode
        {
            EpisodeID = EpisodeID,
            AnimeID = AnimeID,
            EpisodeType = EpisodeType.Episode,
            EpisodeNumber = 1,
            Description = string.Empty,
            DateTimeUpdated = DateTime.Now,
        });
        var video = await Import("a/video.mkv");
        var (hash, size) = (video.Hash, video.FileSize);
        try
        {
            await Get<IVideoReleaseService>().SaveReleaseForVideo(video, new ReleaseInfo { CrossReferences = [ReleaseVideoCrossReference.ForAniDB(EpisodeID)] }, skipEvents: true);
            await VideoService.RemoveRecord(video.Places.Single(), skipEvents: true);
            Assert.Null(Reload(video));

            var result = await Get<IVideoHashingService>().GetHashesForPath(PathOf("a/video.mkv"), skipFindRelease: true, skipEvents: true, cancellationToken: TestContext.Current.CancellationToken);

            var back = (VideoLocal)result.Video;
            Assert.NotEqual(video.VideoLocalID, back.VideoLocalID);
            Assert.True(back.IsRecognized);
            Assert.NotNull(Get<VideoLocalRepository>().GetByID(back.VideoLocalID)?.DateTimeImported);
        }
        finally
        {
            var links = Get<CrossRef_File_EpisodeRepository>();
            links.Delete(links.GetByEd2k(hash).ToList());
            var releases = Get<StoredReleaseInfoRepository>();
            if (releases.GetByEd2kAndFileSize(hash, size) is { } row)
                releases.Delete(row);
            episodes.Delete(episodes.GetByAnimeID(AnimeID));
        }
    }

    public void Dispose()
    {
        ((VideoHashingService)Get<IVideoHashingService>()).RemoveQueuedHashJobsForFolder(_folder.Path).GetAwaiter().GetResult();
        Get<IQueueScheduler>().SetJobTypeHeld(HashFileJobKey, false);

        var places = Get<VideoLocal_PlaceRepository>();
        var fileNameHashes = Get<FileNameHashRepository>();
        foreach (var place in places.GetByManagedFolderID(_folder.ID).ToList())
        {
            if (place.VideoLocal is { } video)
                fileNameHashes.Delete(fileNameHashes.GetByHash(video.Hash));
            VideoService.RemoveRecord(place, skipEvents: true).GetAwaiter().GetResult();
        }

        Get<ShokoManagedFolderRepository>().Delete(_folder);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
