using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Server.Models.Release;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
/// Covers the guards <see cref="VideoRelocationService.DirectlyRelocateFile"/> applies before it
/// moves a user's file. Each one is the last thing standing between a bad request and a file being
/// written somewhere it should not be, and none of them had a test.
/// </summary>
/// <remarks>
/// The file system is reached through the injected <see cref="IFileSystem"/>, so these run
/// against a mock and never touch a disk — a rejected request is proven by the mock never being
/// asked to move anything.
/// </remarks>
[Collection(nameof(RepoFactoryCollection))]
public class VideoRelocationGuardTests
{
    private const int VideoID = 1;
    private const int SourceFolderID = 1;
    private const int DestinationFolderID = 2;
    private const string SourcePath = "/media/anime";
    private const string DestinationPath = "/media/sorted";
    private const string RelativePath = "Show/episode.mkv";

    private static ShokoManagedFolder Folder(int id, string path, bool isDropSource = true, bool isDropDestination = false)
        => new() { ID = id, Name = $"folder-{id}", Path = path, IsDropSource = isDropSource, IsDropDestination = isDropDestination };

    private sealed class Harness : IDisposable
    {
        public Mock<IFileSystem> FileSystem { get; } = new(MockBehavior.Loose);

        public VideoRelocationService Service { get; }

        public VideoLocal_Place Place { get; }

        /// <summary>
        /// The source folder as the service sees it, with its platform-normalized path.
        /// </summary>
        public ShokoManagedFolder SourceFolder { get; }

        private readonly RepoFactoryScope _scope;

        public Harness(
            ShokoManagedFolder sourceFolder,
            ShokoManagedFolder destinationFolder,
            VideoLocal[]? otherVideos = null,
            VideoLocal_Place[]? otherPlaces = null,
            StoredReleaseInfo[]? releases = null
        )
        {
            SourceFolder = sourceFolder;
            Place = new VideoLocal_Place { ID = 1, VideoID = VideoID, ManagedFolderID = sourceFolder.ID, RelativePath = RelativePath };

            _scope = new RepoFactoryScope()
                .With<VideoLocalRepository, int, VideoLocal>(v => v.VideoLocalID,
                    [new VideoLocal { VideoLocalID = VideoID, Hash = "abc", FileSize = 100 }, .. otherVideos ?? []])
                .With<ShokoManagedFolderRepository, int, ShokoManagedFolder>(f => f.ID, [sourceFolder, destinationFolder])
                .With<VideoLocal_PlaceRepository, int, VideoLocal_Place>(p => p.ID, [Place, .. otherPlaces ?? []])
                .With<StoredReleaseInfoRepository, int, StoredReleaseInfo>(r => r.StoredReleaseInfoID, releases ?? []);

            // The file is present unless a test says otherwise.
            FileSystem.Setup(f => f.FileExists(It.IsAny<string>())).Returns(true);

            Service = new VideoRelocationService(
                NullLogger<VideoRelocationService>.Instance,
                serviceProvider: null!,
                pluginManager: null!,
                settingsProvider: null!,
                schedulerFactory: null!,
                configurationService: null!,
                videoLocalPlace: RepoFactory.VideoLocalPlace,
                storedRelocationPresetRepository: null!,
                fileNameHash: null!,
                managedFolders: null!,
                fileSystem: FileSystem.Object,
                suspensionService: null!);
        }

        /// <summary>Asserts that nothing was written to, moved on, or removed from disk.</summary>
        public void AssertNothingWasMoved()
        {
            FileSystem.Verify(f => f.MoveFile(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
            FileSystem.Verify(f => f.DeleteFile(It.IsAny<string>()), Times.Never);
            FileSystem.Verify(f => f.CreateDirectory(It.IsAny<string>()), Times.Never);
        }

        public void Dispose() => _scope.Dispose();
    }

    private static Harness Create(bool sourceIsDropSource = true, bool sourceIsDropDestination = false)
        => new(Folder(SourceFolderID, SourcePath, sourceIsDropSource, sourceIsDropDestination), Folder(DestinationFolderID, DestinationPath, false, true));

    private static DirectlyRelocateRequest Request(ShokoManagedFolder? folder, string? relativePath, bool allowInsideDestination = true)
        => new()
        {
            ManagedFolder = folder,
            RelativePath = relativePath,
            AllowRelocationInsideDestination = allowInsideDestination,
        };

    #region Request validation

    [Fact]
    public async Task ARequestWithoutAManagedFolderIsRejected()
    {
        using var harness = Create();

        var response = await harness.Service.DirectlyRelocateFile(harness.Place, Request(null, RelativePath));

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ARequestWithoutARelativePathIsRejected(string? relativePath)
    {
        using var harness = Create();

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), relativePath));

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    [Fact]
    public async Task ACancelledRequestIsRejected()
    {
        using var harness = Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var request = Request(Folder(DestinationFolderID, DestinationPath), RelativePath) with { CancellationToken = cancellation.Token };
        var response = await harness.Service.DirectlyRelocateFile(harness.Place, request);

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    #endregion

    #region Escaping the managed folder

    [Theory]
    [InlineData("../outside/episode.mkv")]
    [InlineData("Show/../../outside/episode.mkv")]
    [InlineData("../../../etc/episode.mkv")]
    public async Task ARelativePathThatClimbsOutOfTheManagedFolderIsRejected(string relativePath)
    {
        using var harness = Create();

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), relativePath));

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    [Fact]
    public async Task ARelativePathLeadingIntoASiblingFolderWithASharedPrefixIsRejected()
    {
        using var harness = Create();

        // "/media/anime" and "/media/animeX" share a prefix. The containment check only holds
        // because ShokoManagedFolder.Path always ends in a directory separator; a plain prefix
        // comparison would let this through and write the file outside the managed folder.
        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, "/media/anime"), "../animeX/episode.mkv"));

        Assert.False(response.Success);
        Assert.Contains("outside the managed folder", response.Error?.Message ?? string.Empty);
        harness.AssertNothingWasMoved();
    }

    [Fact]
    public void AManagedFolderPathAlwaysEndsInASeparator()
    {
        // The containment check above depends on this, so it is pinned here rather than left to
        // chance in ShokoManagedFolder.
        Assert.EndsWith(Path.DirectorySeparatorChar.ToString(), Folder(SourceFolderID, SourcePath).Path);
    }

    [Fact]
    public async Task ARelativePathStayingInsideTheManagedFolderPassesTheContainmentCheck()
    {
        using var harness = Create();

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), "Show/Season 1/../episode.mkv"));

        // It may still fail later for other reasons, but not for leaving the folder.
        Assert.DoesNotContain("outside the managed folder", response.Error?.Message ?? string.Empty);
    }

    #endregion

    #region Drop folder rules

    [Fact]
    public async Task AFileInAnExcludedFolderIsNotRelocated()
    {
        using var harness = Create(sourceIsDropSource: false, sourceIsDropDestination: false);

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), RelativePath));

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    [Fact]
    public async Task AFileInADropDestinationIsNotRelocatedWhenRelocatingInsideDestinationsIsDisabled()
    {
        using var harness = Create(sourceIsDropSource: false, sourceIsDropDestination: true);

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), RelativePath, allowInsideDestination: false));

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    [Fact]
    public async Task AFileInAFolderThatIsBothSourceAndDestinationIsAllowedThrough()
    {
        using var harness = Create(sourceIsDropSource: true, sourceIsDropDestination: true);

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), RelativePath, allowInsideDestination: false));

        Assert.DoesNotContain("drop destination", response.Error?.Message ?? string.Empty);
    }

    #endregion

    #region File system state

    [Fact]
    public async Task AMissingSourceFileIsReportedRatherThanMoved()
    {
        using var harness = Create();
        harness.FileSystem.Setup(f => f.FileExists(It.IsAny<string>())).Returns(false);

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), RelativePath));

        Assert.False(response.Success);
        harness.AssertNothingWasMoved();
    }

    [Fact]
    public async Task TheSourceFileIsLookedForAtItsCurrentLocation()
    {
        using var harness = Create();
        harness.FileSystem.Setup(f => f.FileExists(It.IsAny<string>())).Returns(false);

        await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(Folder(DestinationFolderID, DestinationPath), RelativePath));

        harness.FileSystem.Verify(f => f.FileExists(Path.GetFullPath(Path.Combine(harness.SourceFolder.Path, RelativePath))), Times.AtLeastOnce);
    }

    #endregion

    #region Case-only changes

    [Fact]
    public void AFolderOnDiskInAnotherCaseIsRenamedToTheRenamersSpelling()
    {
        using var harness = Create();
        harness.FileSystem
            .Setup(f => f.GetDirectoryPaths(It.IsAny<string>(), It.IsAny<FileSystemListingOptions?>(), It.IsAny<CancellationToken>()))
            .Returns([Path.Combine(SourcePath, "show")]);

        var result = harness.Service.ApplyFolderCase(harness.SourceFolder, SourcePath, Path.Combine("Show", "episode.mkv"));

        Assert.Equal(Path.Combine("Show", "episode.mkv"), result);
        harness.FileSystem.Verify(f => f.MoveDirectory(Path.Combine(SourcePath, "show"), Path.Combine(SourcePath, "Show"), false), Times.Once);
    }

    [Fact]
    public void AFolderThatCannotBeRenamedKeepsItsSpellingOnDisk()
    {
        using var harness = Create();
        harness.FileSystem
            .Setup(f => f.GetDirectoryPaths(It.IsAny<string>(), It.IsAny<FileSystemListingOptions?>(), It.IsAny<CancellationToken>()))
            .Returns([Path.Combine(SourcePath, "show")]);
        harness.FileSystem
            .Setup(f => f.MoveDirectory(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Throws(new IOException("in use"));

        var result = harness.Service.ApplyFolderCase(harness.SourceFolder, SourcePath, Path.Combine("Show", "episode.mkv"));

        Assert.Equal(Path.Combine("show", "episode.mkv"), result);
    }

    [Fact]
    public void AFolderWithoutAnExistingMatchKeepsItsCase()
    {
        using var harness = Create();

        Assert.Equal(Path.Combine("show", "episode.mkv"), harness.Service.ApplyFolderCase(harness.SourceFolder, SourcePath, Path.Combine("show", "episode.mkv")));
        harness.FileSystem.Verify(f => f.MoveDirectory(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task ACaseOnlyRenameWithAnUnverifiableFileIsRejected()
    {
        using var harness = Create();
        harness.FileSystem.Setup(f => f.GetStat(It.IsAny<string>(), It.IsAny<bool>())).Returns((FileSystemStat?)null);

        var response = await harness.Service.DirectlyRelocateFile(
            harness.Place, Request(harness.SourceFolder, "Show/Episode.mkv"));

        Assert.False(response.Success);
        Assert.Contains("could not verify", response.Error?.Message ?? string.Empty);
        harness.AssertNothingWasMoved();
    }

    #endregion

    #region Case-only preview

    [Fact]
    public void ConvertToResponse_DetectsCaseOnlyFileRename()
    {
        var folder = Folder(SourceFolderID, SourcePath);
        var file = new Mock<IVideoFile>();
        file.SetupGet(f => f.ManagedFolder).Returns(folder);
        file.SetupGet(f => f.FileName).Returns("episode.mkv");
        file.SetupGet(f => f.RelativePath).Returns("/Show/episode.mkv");
        file.SetupGet(f => f.Path).Returns(Path.Combine(folder.Path, "Show", "episode.mkv"));

        var result = VideoRelocationService.ConvertToResponse(
            file.Object,
            new RelocationResult { ManagedFolder = folder, Path = "Show", FileName = "Episode.mkv" },
            shouldMove: true,
            shouldRename: true
        );

        Assert.True(result.Renamed);
        Assert.False(result.Moved);
    }

    [Fact]
    public void ConvertToResponse_DetectsCaseOnlyFolderMove()
    {
        var folder = Folder(SourceFolderID, SourcePath);
        var file = new Mock<IVideoFile>();
        file.SetupGet(f => f.ManagedFolder).Returns(folder);
        file.SetupGet(f => f.FileName).Returns("episode.mkv");
        file.SetupGet(f => f.RelativePath).Returns("/show/episode.mkv");
        file.SetupGet(f => f.Path).Returns(Path.Combine(folder.Path, "show", "episode.mkv"));

        var result = VideoRelocationService.ConvertToResponse(
            file.Object,
            new RelocationResult { ManagedFolder = folder, Path = "Show", FileName = "episode.mkv" },
            shouldMove: true,
            shouldRename: true
        );

        Assert.False(result.Renamed);
        Assert.True(result.Moved);
    }

    [Fact]
    public void ConvertToResponse_ReportsNoChangeWhenPathAndCaseMatch()
    {
        var folder = Folder(SourceFolderID, SourcePath);
        var file = new Mock<IVideoFile>();
        file.SetupGet(f => f.ManagedFolder).Returns(folder);
        file.SetupGet(f => f.FileName).Returns("episode.mkv");
        file.SetupGet(f => f.RelativePath).Returns("/Show/episode.mkv");
        file.SetupGet(f => f.Path).Returns(Path.Combine(folder.Path, "Show", "episode.mkv"));

        var result = VideoRelocationService.ConvertToResponse(
            file.Object,
            new RelocationResult { ManagedFolder = folder, Path = "Show", FileName = "episode.mkv" },
            shouldMove: true,
            shouldRename: true
        );

        Assert.False(result.Renamed);
        Assert.False(result.Moved);
    }

    [Fact]
    public void ConvertToResponse_PreservesDirectoryWhenNotMovingWithoutLeadingSlash()
    {
        var folder = Folder(SourceFolderID, SourcePath);
        var file = new Mock<IVideoFile>();
        file.SetupGet(f => f.ManagedFolder).Returns(folder);
        file.SetupGet(f => f.FileName).Returns("episode.mkv");
        file.SetupGet(f => f.RelativePath).Returns("Show/episode.mkv");
        file.SetupGet(f => f.Path).Returns(Path.Combine(folder.Path, "Show", "episode.mkv"));

        var result = VideoRelocationService.ConvertToResponse(
            file.Object,
            new RelocationResult { ManagedFolder = folder, Path = "Other", FileName = "Episode.mkv" },
            shouldMove: false,
            shouldRename: true
        );

        Assert.True(result.Renamed);
        Assert.False(result.Moved);
        Assert.Equal(Path.Combine("Show", "Episode.mkv"), result.RelativePath);
    }

    #endregion

    #region Destination taken

    [Fact]
    public async Task ADifferentReleaseAtTheDestinationIsReportedRatherThanPassedOver()
    {
        // Renamed within its own folder, onto another video's file from another release group.
        const string destination = "Show/Episode 01.mkv";
        var folder = Folder(SourceFolderID, SourcePath);
        using var harness = new Harness(
            folder,
            Folder(DestinationFolderID, DestinationPath, false, true),
            otherVideos: [new VideoLocal { VideoLocalID = 2, Hash = "def", FileSize = 200 }],
            otherPlaces: [new VideoLocal_Place { ID = 2, VideoID = 2, ManagedFolderID = SourceFolderID, RelativePath = destination }],
            releases:
            [
                new StoredReleaseInfo { StoredReleaseInfoID = 1, ED2K = "abc", FileSize = 100, GroupID = "1", GroupSource = "AniDB", Version = 2 },
                new StoredReleaseInfo { StoredReleaseInfoID = 2, ED2K = "def", FileSize = 200, GroupID = "2", GroupSource = "AniDB", Version = 1 },
            ]
        );

        var response = await harness.Service.DirectlyRelocateFile(harness.Place, Request(harness.SourceFolder, destination));

        Assert.False(response.Success);
        Assert.Contains("already exists at the new location", response.Error?.Message ?? string.Empty);
        harness.FileSystem.Verify(f => f.MoveFile(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        Assert.Equal(RelativePath, harness.Place.RelativePath);
    }

    #endregion
}
