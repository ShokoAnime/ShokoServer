using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Repositories;

/// <summary>
/// Covers finding the managed folder of an absolute path.
/// </summary>
public class ManagedFolderPathTests
{
    private static ShokoManagedFolderRepository Folders()
        => CachedRepo.Build<ShokoManagedFolderRepository, int, ShokoManagedFolder>(folder => folder.ID, new ShokoManagedFolder { ID = 1, Path = "/mnt/tv" });

    [Fact]
    public void AFileInTheFolder_IsFound()
    {
        var (folder, relativePath) = Folders().GetFromAbsolutePath("/mnt/tv/show/episode.mkv");

        Assert.Equal(1, folder?.ID);
        Assert.Equal("show/episode.mkv", relativePath);
    }

    [Fact]
    public void AFileInASiblingFolderSharingTheName_IsNotFound()
    {
        var (folder, relativePath) = Folders().GetFromAbsolutePath("/mnt/tv shows/show/episode.mkv");

        Assert.Null(folder);
        Assert.Null(relativePath);
    }

    [Fact]
    public void TheFolderItself_IsFoundWithoutARelativePath()
    {
        var (folder, relativePath) = Folders().GetFromAbsolutePath("/mnt/tv");

        Assert.Equal(1, folder?.ID);
        Assert.Null(relativePath);
    }

    [Theory]
    [InlineData("/mnt/tv", "/mnt/tv/a.mkv", true, "/a.mkv")]
    [InlineData("/mnt/tv/", "/mnt/tv/a.mkv", true, "/a.mkv")]
    [InlineData("/mnt/tv", "/mnt/tv", true, "")]
    [InlineData("/mnt/tv/", "/mnt/tv", true, "")]
    [InlineData("/mnt/tv", "/mnt/tv shows/a.mkv", false, "")]
    [InlineData("/mnt/tv/", "/mnt/tv shows/a.mkv", false, "")]
    [InlineData("/mnt/tv", "/mnt/tva.mkv", false, "")]
    public void APath_IsWithinAFolderOnASeparatorBoundary(string folderPath, string path, bool expected, string expectedRest)
    {
        Assert.Equal(expected, ShokoManagedFolderRepository.TryGetPathWithinFolder(path, folderPath, out var rest));
        Assert.Equal(expectedRest, rest);
    }
}
