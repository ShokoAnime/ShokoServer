using System;
using System.IO;
using System.Linq;
using System.Threading;
using Moq;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Server.Services;
using Xunit;

namespace Shoko.Tests.Services;

public class PathCaseOnDiskTests
{
    private const string Root = "/media";

    private static readonly string[] _folders = [Root, "/media/The Show", "/media/The Show/Season 1"];

    private static readonly string[] _files = ["/media/The Show/Season 1/Ep 1.mkv"];

    /// <summary>
    ///   A file system holding the folders and files above, matching names
    ///   ignoring case or exactly, with either separator, as Windows joins
    ///   paths with <c>\</c>.
    /// </summary>
    private static IFileSystem FileSystem(bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.Setup(f => f.GetStat(It.IsAny<string>(), It.IsAny<bool>())).Returns((string path, bool _) =>
            _folders.Concat(_files).FirstOrDefault(entry => string.Equals(entry, Slashed(path), comparison)) is { } found
                ? new DirectoryStat { Path = found, Identity = new("volume", found), LinkCount = 1, LastWriteTime = default, LastAccessTime = default }
                : null);
        fileSystem.Setup(f => f.GetDirectoryPaths(It.IsAny<string>(), It.IsAny<FileSystemListingOptions?>(), It.IsAny<CancellationToken>()))
            .Returns((string folder, FileSystemListingOptions? _, CancellationToken _) => [.. _folders.Where(entry => string.Equals(Slashed(Path.GetDirectoryName(entry)), Slashed(folder), comparison))]);
        fileSystem.Setup(f => f.GetFilePaths(It.IsAny<string>(), It.IsAny<FileSystemListingOptions?>(), It.IsAny<CancellationToken>()))
            .Returns((string folder, FileSystemListingOptions? _, CancellationToken _) => [.. _files.Where(entry => string.Equals(Slashed(Path.GetDirectoryName(entry)), Slashed(folder), comparison))]);
        return fileSystem.Object;
    }

    private static string? Slashed(string? path)
        => path?.Replace('\\', '/');

    [Fact]
    public void APathAskedForInAnotherCaseIsSpelledAsOnDisk()
    {
        Assert.True(VideoService.TryGetSpellingOnDisk(FileSystem(ignoreCase: true), Root, "the show/SEASON 1/ep 1.MKV", out var spellingOnDisk));
        Assert.Equal("The Show/Season 1/Ep 1.mkv", spellingOnDisk);
    }

    [Fact]
    public void AnotherCaseIsAnotherPathOnACaseSensitiveFileSystem()
        => Assert.False(VideoService.TryGetSpellingOnDisk(FileSystem(ignoreCase: false), Root, "the show/Season 1/Ep 1.mkv", out _));

    [Fact]
    public void AGoneFileHasNoSpellingOnDisk()
        => Assert.False(VideoService.TryGetSpellingOnDisk(FileSystem(ignoreCase: true), Root, "the show/Season 1/Ep 2.mkv", out _));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFoldersOfAGoneFileTellWhetherCaseIsIgnored(bool ignoreCase)
        => Assert.Equal(ignoreCase, VideoService.IsCaseInsensitiveAt(FileSystem(ignoreCase), Root, "The Show/Season 1/Ep 2.mkv"));
}
