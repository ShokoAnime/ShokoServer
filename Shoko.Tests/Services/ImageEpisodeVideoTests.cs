using System;
using System.Linq;
using Microsoft.Extensions.Logging;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
/// Covers how an episode of any source shows the images of its videos, after
/// every other linked entry's.
/// </summary>
public class ImageEpisodeVideoTests
{
    #region Harness

    private static ImageManager Manager(params ShokoImage_Entity[] xrefs)
    {
        var repository = CachedRepo.Build<ShokoImage_EntityRepository, int, ShokoImage_Entity>(xref => xref.ID, xrefs);
        var images = CachedRepo.Build<ShokoImageRepository, Guid, ShokoImage>(image => image.ID);
        var constructor = typeof(ImageManager).GetConstructors().Single();
        var arguments = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType switch
            {
                var type when type == typeof(ILogger<ImageManager>) => new Mock<ILogger<ImageManager>>().Object,
                var type when type == typeof(ShokoImage_EntityRepository) => repository,
                var type when type == typeof(ShokoImageRepository) => images,
                _ => (object?)null,
            })
            .ToArray();
        return (ImageManager)constructor.Invoke(arguments);
    }

    private static IVideo Video(string ed2k)
    {
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.ID).Returns(new MetadataGuid(MetadataSource.Shoko, MetadataEntityType.Video, $"{ed2k}+1"));
        return video.Object;
    }

    private static Mock<T> Episode<T>(MetadataGuid id, params IVideo[] videos) where T : class, IEpisode
    {
        var episode = new Mock<T>();
        episode.SetupGet(e => e.ID).Returns(id);
        episode.SetupGet(e => e.Videos).Returns(videos);
        return episode;
    }

    private static ShokoImage_Entity Xref(int id, IWithImages entity)
    {
        var image = new Mock<IImage>();
        image.SetupGet(i => i.ID).Returns(Guid.NewGuid());
        image.SetupGet(i => i.Source).Returns(entity.ID.Source);
        return new(image.Object, entity, new() { ImageType = ImageEntityType.Primary, Source = entity.ID.Source, IsEnabled = true }, 0) { ID = id };
    }

    private static readonly MetadataGuid _shokoEpisodeID = new(MetadataSource.Shoko, MetadataEntityType.Episode, "1");

    private static readonly MetadataGuid _tmdbEpisodeID = new(MetadataSource.TMDB, MetadataEntityType.Episode, "2");

    #endregion

    [Fact]
    public void ShokoEpisode_ShowsItsVideosImages_AfterItsLinkedEpisodes()
    {
        var video = Video("A");
        var second = Video("B");
        var linked = Episode<IEpisode>(_tmdbEpisodeID).Object;
        var episode = Episode<IShokoEpisode>(_shokoEpisodeID, video, second);
        episode.SetupGet(e => e.LinkedEpisodes).Returns([linked]);
        episode.SetupGet(e => e.LinkedMovies).Returns([]);
        var manager = Manager(Xref(1, video), Xref(2, linked), Xref(3, second));

        var order = manager.GetImageCrossReferencesForEntity(episode.Object).Select(xref => xref.EntityID).ToList();

        Assert.Equal([_tmdbEpisodeID, video.ID, second.ID], order);
    }

    [Fact]
    public void OtherEpisode_ShowsItsVideosImages()
    {
        var video = Video("A");
        var other = Video("B");
        var episode = Episode<IEpisode>(_tmdbEpisodeID, video).Object;
        var manager = Manager(Xref(1, video), Xref(2, episode), Xref(3, other));

        var order = manager.GetImageCrossReferencesForEntity(episode).Select(xref => xref.EntityID).ToList();

        Assert.Equal([_tmdbEpisodeID, video.ID], order);
        Assert.Equal([_tmdbEpisodeID], manager.GetImageCrossReferencesForEntity(episode, new() { LinkedEntityImages = false }).Select(xref => xref.EntityID));
    }
}
