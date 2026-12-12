using System.Linq;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Repositories;

[Collection(nameof(RepoFactoryCollection))]
public class VideoLocationCaseTests
{
    private const int FolderID = 1;

    private static VideoLocal_Place Location(int id, int videoID, string path, bool isKept = false)
        => new() { ID = id, VideoID = videoID, ManagedFolderID = FolderID, RelativePath = path, IsKept = isKept };

    private static (RepoFactoryScope Scope, VideoLocal_PlaceRepository Repository) Create(int[] videoIDs, params VideoLocal_Place[] locations)
    {
        var repository = CachedRepo.BuildWritable<VideoLocal_PlaceRepository, int, VideoLocal_Place>(location => location.ID, locations).Object;
        var scope = new RepoFactoryScope()
            .With<VideoLocalRepository, int, VideoLocal>(video => video.VideoLocalID, videoIDs.Select(id => new VideoLocal { VideoLocalID = id, Hash = $"hash{id}", FileSize = 1 }))
            .Set(repository);
        return (scope, repository);
    }

    [Fact]
    public void EverySpellingBelowTheFolderFollowsTheDisk()
    {
        var (scope, repository) = Create([1, 2, 3, 4],
            Location(1, 1, "the show/a.mkv"), Location(2, 2, "The Show/b.mkv"), Location(3, 3, "THE SHOW/extra/c.mkv"), Location(4, 4, "other/d.mkv"));
        using var _ = scope;

        repository.RespellFolder(FolderID, "The Show");

        Assert.Equal(["The Show/a.mkv", "The Show/b.mkv", "The Show/extra/c.mkv", "other/d.mkv"], repository.GetByManagedFolderID(FolderID).OrderBy(l => l.ID).Select(l => l.RelativePath));
    }

    [Fact]
    public void WithAPreviousSpellingOnlyThatFolderFollows()
    {
        var (scope, repository) = Create([1, 2], Location(1, 1, "the show/a.mkv"), Location(2, 2, "THE SHOW/b.mkv"));
        using var _ = scope;

        repository.RespellFolder(FolderID, "The Show", "the show");

        Assert.Equal(["The Show/a.mkv", "THE SHOW/b.mkv"], repository.GetByManagedFolderID(FolderID).OrderBy(l => l.ID).Select(l => l.RelativePath));
    }

    [Fact]
    public void LocationsThatBecomeOneAreMerged()
    {
        // 1 and 2 are one file of one video, 3 has lost its video, 4 is another file.
        var (scope, repository) = Create([1, 4],
            Location(1, 1, "The Show/a.mkv"), Location(2, 1, "the show/a.mkv", isKept: true), Location(3, 9, "THE SHOW/a.mkv"), Location(4, 4, "the show/b.mkv"));
        using var _ = scope;

        repository.RespellFolder(FolderID, "The Show");

        var left = repository.GetByManagedFolderID(FolderID).OrderBy(l => l.ID).ToList();
        Assert.Equal([1, 4], left.Select(l => l.ID));
        Assert.True(left[0].IsKept);
        Assert.Equal("The Show/b.mkv", left[1].RelativePath);
    }

    [Fact]
    public void ALocationFollowsTheDiskWithTheFoldersAboveIt()
    {
        var (scope, repository) = Create([1, 2], Location(1, 1, "the show/season 1/Ep 1.MKV"), Location(2, 2, "the show/b.mkv"));
        using var _ = scope;

        var location = repository.RespellLocation(repository.GetByID(1)!, "The Show/Season 1/Ep 1.mkv");

        Assert.Equal(1, location?.ID);
        Assert.Equal(["The Show/Season 1/Ep 1.mkv", "The Show/b.mkv"], repository.GetByManagedFolderID(FolderID).OrderBy(l => l.ID).Select(l => l.RelativePath));
    }

    [Fact]
    public void OnlyOtherSpellingsOfAPathAreFoundIgnoringCase()
    {
        var (scope, repository) = Create([2], Location(1, 9, "the show/a.mkv"), Location(2, 2, "THE SHOW/a.mkv"), Location(3, 3, "The Show/a.mkv"));
        using var _ = scope;

        Assert.Equal([2, 1], repository.GetByRelativePathIgnoringCase(FolderID, "The Show/a.mkv").Select(l => l.ID));
    }
}
