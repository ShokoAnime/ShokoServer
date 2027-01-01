using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Direct;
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
    }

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

    public void Dispose()
    {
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
