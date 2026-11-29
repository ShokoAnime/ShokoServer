using System;
using System.IO;
using Shoko.Abstractions.Video;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Video;

/// <summary>
/// Covers reading the path of a location whose managed folder is gone.
/// </summary>
[Collection(nameof(RepoFactoryCollection))]
public class PathlessVideoFileTests
{
    // A rooted path on every platform; "/mnt/tv" is not one on Windows.
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\tv" : "/mnt/tv";

    [Fact]
    public void ALocationWithoutItsFolder_HasNoPath()
    {
        using var scope = new RepoFactoryScope()
            .With<ShokoManagedFolderRepository, int, ShokoManagedFolder>(folder => folder.ID);
        IVideoFile location = new VideoLocal_Place { ID = 1, ManagedFolderID = 5, RelativePath = "show/episode.mkv" };

        Assert.Null(location.TryGetPath());
        Assert.Null(location.TryGetManagedFolder());
        Assert.Throws<NullReferenceException>(() => location.Path);
    }

    [Fact]
    public void ALocationInItsFolder_HasItsPath()
    {
        using var scope = new RepoFactoryScope()
            .With<ShokoManagedFolderRepository, int, ShokoManagedFolder>(folder => folder.ID, [new() { ID = 5, Path = Root }]);
        IVideoFile location = new VideoLocal_Place { ID = 1, ManagedFolderID = 5, RelativePath = "show/episode.mkv" };

        Assert.Equal(Path.Combine(Root, "show", "episode.mkv"), location.TryGetPath());
        Assert.Equal(5, location.TryGetManagedFolder()?.ID);
    }
}
