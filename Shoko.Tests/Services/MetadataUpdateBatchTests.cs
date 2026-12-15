using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Events;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Storage;
using Shoko.Abstractions.Metadata.Text;
using Shoko.Abstractions.User;
using Shoko.Server;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.Metadata.Text;
using Shoko.Server.Services;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
/// Covers how the text writes of a flow are told of: one update per entry per
/// batch, through the event of the entry's own kind, for the actor who began
/// the batch.
/// </summary>
[Collection(nameof(RepoFactoryCollection))]
public class MetadataUpdateBatchTests
{
    #region Helpers

    private const int ShokoSeriesID = 9101;

    private static readonly MetadataGuid _shokoSeries = new(MetadataSource.Shoko, MetadataEntityType.Series, ShokoSeriesID.ToString());

    private static readonly MetadataGuid _anidbSeries = new(MetadataSource.AniDB, MetadataEntityType.Series, ShokoSeriesID.ToString());

    private static readonly MetadataGuid _pluginSeries = new(TestSources.Plugin, MetadataEntityType.Series, "batch-1");

    private static readonly MetadataGuid _pluginMovie = new(TestSources.Plugin, MetadataEntityType.Movie, "batch-m1");

    private static TextData Title(string value)
        => new() { Kind = TextKind.Title, Value = value, LanguageCode = "en" };

    private static TextData Overview(string value)
        => new() { Kind = TextKind.Overview, Value = value, LanguageCode = "en" };

    /// <summary>
    /// A text manager over an in-memory store, a Shoko series it can save and
    /// a plugin series, movie and AniDB anime it can find, recording the
    /// updates told of these entries only, as the event handler is shared by
    /// every test.
    /// </summary>
    private sealed class Harness : IDisposable
    {
        private readonly RepoFactoryScope _scope;

        public AnimeSeries Series { get; } = new() { AnimeSeriesID = ShokoSeriesID, AniDB_ID = ShokoSeriesID };

        public Mock<AnimeSeriesRepository> SeriesRepository { get; }

        public MetadataTextStore Store { get; } = new(new TextCache(), new CacheOnlyRowWriter());

        public MetadataTextManager Manager { get; }

        public List<SeriesInfoUpdatedEventArgs> SeriesUpdates { get; } = [];

        public List<MovieInfoUpdatedEventArgs> MovieUpdates { get; } = [];

        public Harness()
        {
            SeriesRepository = CachedRepo.BuildWritable<AnimeSeriesRepository, int, AnimeSeries>(series => series.AnimeSeriesID, [Series]);
            _scope = new RepoFactoryScope().Set(SeriesRepository.Object);

            var service = new Mock<IMetadataService>();
            service.Setup(s => s.GetShokoSeriesByID(ShokoSeriesID)).Returns(Series);
            service.Setup(s => s.GetEntry(_shokoSeries)).Returns(Series);
            service.Setup(s => s.GetEntry(_anidbSeries)).Returns(Mock.Of<ISeries>(series => series.ID == _anidbSeries));
            service.Setup(s => s.GetEntry(_pluginSeries)).Returns(Mock.Of<ISeries>(series => series.ID == _pluginSeries));
            service.Setup(s => s.GetEntry(_pluginMovie)).Returns(Mock.Of<IMovie>(movie => movie.ID == _pluginMovie));
            Manager = TestTextManager.Build(Store, service.Object);

            ShokoEventHandler.Instance.SeriesUpdated += OnSeries;
            ShokoEventHandler.Instance.MovieUpdated += OnMovie;
        }

        public int Updates(MetadataGuid entry)
            => SeriesUpdates.Count(update => update.SeriesInfo.ID == entry) + MovieUpdates.Count(update => update.MovieInfo.ID == entry);

        private void OnSeries(object? sender, SeriesInfoUpdatedEventArgs args)
        {
            var id = args.SeriesInfo.ID;
            if (id == _shokoSeries || id == _anidbSeries || id == _pluginSeries)
                SeriesUpdates.Add(args);
        }

        private void OnMovie(object? sender, MovieInfoUpdatedEventArgs args)
        {
            if (args.MovieInfo.ID == _pluginMovie)
                MovieUpdates.Add(args);
        }

        public void Dispose()
        {
            ShokoEventHandler.Instance.SeriesUpdated -= OnSeries;
            ShokoEventHandler.Instance.MovieUpdated -= OnMovie;
            _scope.Dispose();
        }
    }

    #endregion

    #region Outside a Batch

    [Fact]
    public void EachGenericWriteOnAShokoSeriesSavesItAndRaisesOneUpdate()
    {
        using var harness = new Harness();
        var manager = harness.Manager;

        var text = manager.AddText(_shokoSeries, Title("Added"));
        Assert.Equal(1, harness.Updates(_shokoSeries));

        manager.UpdateText(text, new() { IsEnabled = false });
        Assert.Equal(2, harness.Updates(_shokoSeries));

        manager.SetPreferredTitle(_shokoSeries, (ITitle)text);
        Assert.Equal(3, harness.Updates(_shokoSeries));

        Assert.All(harness.SeriesUpdates, update => Assert.Equal(UpdateReason.Updated, update.Reason));
        harness.SeriesRepository.Verify(repository => repository.Save(harness.Series), Times.Exactly(3));
    }

    [Fact]
    public void AWriteThatChangesNothingRaisesNothing()
    {
        using var harness = new Harness();
        var text = harness.Manager.AddText(_shokoSeries, Title("Added"));

        harness.Manager.UpdateText(text, new() { IsEnabled = true });

        Assert.Equal(1, harness.Updates(_shokoSeries));
    }

    #endregion

    #region Batches

    [Fact]
    public void WritesInABatchRaiseOneUpdatePerEntryOnceItEnds()
    {
        using var harness = new Harness();
        var manager = harness.Manager;

        using (manager.Updates.Begin())
        {
            var title = manager.AddText(_shokoSeries, Title("First"));
            manager.AddText(_shokoSeries, Overview("About it."));
            manager.UpdateText(title, new() { Ordering = 3 });
            manager.AddText(_pluginSeries, Title("Plugin"));
            manager.AddText(_pluginSeries, Title("Plugin, again"));

            Assert.Empty(harness.SeriesUpdates);
        }

        Assert.Equal(1, harness.Updates(_shokoSeries));
        Assert.Equal(1, harness.Updates(_pluginSeries));
    }

    [Fact]
    public void ANestedBatchJoinsTheOuterOne()
    {
        using var harness = new Harness();
        var manager = harness.Manager;

        using (manager.Updates.Begin())
        {
            using (manager.Updates.Begin())
                manager.AddText(_shokoSeries, Title("Inner"));

            Assert.Empty(harness.SeriesUpdates);
            manager.AddText(_shokoSeries, Title("Outer"));
        }

        Assert.Equal(1, harness.Updates(_shokoSeries));
    }

    [Fact]
    public void ATextAddedAndRemovedInOneBatchRaisesNothing()
    {
        using var harness = new Harness();
        var manager = harness.Manager;

        using (manager.Updates.Begin())
        {
            var text = manager.AddText(_shokoSeries, Title("Fleeting"));
            manager.UpdateText(text, new() { Ordering = 2 });
            manager.RemoveText(text);
        }

        Assert.Equal(0, harness.Updates(_shokoSeries));
        harness.SeriesRepository.Verify(repository => repository.Save(It.IsAny<AnimeSeries>()), Times.Never);
    }

    [Fact]
    public void AStoredTextChangedThenRemovedInOneBatchRaisesOnce()
    {
        using var harness = new Harness();
        var manager = harness.Manager;
        var text = manager.AddText(_shokoSeries, Title("Kept for a while"));

        using (manager.Updates.Begin())
        {
            manager.UpdateText(text, new() { Ordering = 2 });
            manager.RemoveText(text);
        }

        Assert.Equal(2, harness.Updates(_shokoSeries));
    }

    [Fact]
    public void TheBatchRaisesForTheActorWhoBeganIt()
    {
        using var harness = new Harness();
        var token = new ApiToken(Mock.Of<IUser>(), "device", "key", null);

        IDisposable batch;
        using (ActorContext.Begin(token))
            batch = harness.Manager.Updates.Begin();
        harness.Manager.AddText(_shokoSeries, Title("Written later"));
        batch.Dispose();

        var update = Assert.Single(harness.SeriesUpdates);
        Assert.Same(token, update.Actor);
    }

    #endregion

    #region Kinds of Entry

    [Fact]
    public void APluginEntryRaisesTheEventOfItsKind()
    {
        using var harness = new Harness();

        harness.Manager.AddText(_pluginSeries, Title("Series"));
        harness.Manager.AddText(_pluginMovie, Title("Movie"));

        Assert.Equal(_pluginSeries, Assert.Single(harness.SeriesUpdates).SeriesInfo.ID);
        Assert.Equal(1, harness.Updates(_pluginMovie));
    }

    [Fact]
    public void AnAnidbEntryRaisesItsOwnUpdateAndNotTheShokoSeries()
    {
        using var harness = new Harness();

        harness.Manager.AddText(_anidbSeries, Title("AniDB"));

        Assert.Equal(1, harness.Updates(_anidbSeries));
        Assert.Equal(0, harness.Updates(_shokoSeries));
        harness.SeriesRepository.Verify(repository => repository.Save(It.IsAny<AnimeSeries>()), Times.Never);
    }

    #endregion

    #region Metadata Batches

    /// <summary>
    /// The metadata service, for its batches, over the harness' update batch
    /// and a link change tracker of its own.
    /// </summary>
    private static MetadataService Service(Harness harness, MetadataLinkChangeTracker links)
        => new(
            groupRepository: null!,
            seriesRepository: null!,
            episodeRepository: null!,
            videoRepository: null!,
            userRepository: null!,
            filterRepository: null!,
            channelRepository: null!,
            anidbSeriesRepository: null!,
            anidbEpisodeRepository: null!,
            anidbCreatorRepository: null!,
            anidbCharacterRepository: null!,
            anidbTagRepository: null!,
            seriesStore: null!,
            movieStore: null!,
            collectionStore: Mock.Of<IMetadataCollectionStore>(),
            peopleStore: null!,
            tagStore: null!,
            studioStore: null!,
            orderings: null!,
            customTagRepository: null!,
            xrefCustomTagRepository: null!,
            crossReferences: Mock.Of<IMetadataCrossReferenceStore>(),
            providerManager: new(() => Mock.Of<IMetadataProviderManager>()),
            logger: NullLogger<MetadataService>.Instance,
            linkChanges: links,
            updates: harness.Store.Updates
        );

    private static MetadataLinkChangeTracker.LinkRowChange Link(string providerID)
        => new(MetadataEntityType.Series, TestSources.Plugin, ShokoSeriesID, null, new(TestSources.Plugin, MetadataEntityType.Series, providerID), null, MatchRating.UserVerified);

    [Fact]
    public void AMetadataBatchTellsOfItsTextsAndLinksTogether()
    {
        using var harness = new Harness();
        var links = new MetadataLinkChangeTracker();
        var reports = new List<MetadataLinksChangedEventArgs>();
        links.Changed += (_, args) => reports.Add(args);
        var service = Service(harness, links);

        using (service.BeginBatch())
        {
            harness.Manager.AddText(_pluginSeries, Title("One"));
            links.Record([Link("batch-1")]);
            using (service.BeginBatch())
            {
                harness.Manager.AddText(_pluginSeries, Overview("Two."));
                links.Record([Link("batch-2")]);
            }

            harness.Manager.AddText(_pluginMovie, Title("Three"));
            Assert.Empty(reports);
            Assert.Empty(harness.SeriesUpdates);
        }

        Assert.Equal(1, harness.Updates(_pluginSeries));
        Assert.Equal(1, harness.Updates(_pluginMovie));
        var report = Assert.Single(reports);
        Assert.Equal(["batch-1", "batch-2"], report.Changes.Select(change => change.ProviderID!.ID));
    }

    [Fact]
    public void AnInnerBatchGivesTheOuterOneTheReasonItLeftOut()
    {
        using var harness = new Harness();
        var links = new MetadataLinkChangeTracker();
        var reports = new List<MetadataLinksChangedEventArgs>();
        links.Changed += (_, args) => reports.Add(args);
        var service = Service(harness, links);

        using (service.BeginBatch())
        {
            using (service.BeginBatch(new() { LinkChangeReason = MetadataLinkChangeReason.Manual }))
                links.Record([Link("batch-1")]);

            using (service.BeginBatch(new() { LinkChangeReason = MetadataLinkChangeReason.AutoLink }))
                links.Record([Link("batch-2")]);
        }

        Assert.Equal(MetadataLinkChangeReason.Manual, Assert.Single(reports).Reason);
    }

    #endregion

    #region Custom Texts

    [Fact]
    public void EachCustomTextSetterRaisesOnce()
    {
        using var harness = new Harness();
        var manager = harness.Manager;

        Assert.True(manager.SetCustomTitle(_shokoSeries, "Named"));
        Assert.Equal(1, harness.Updates(_shokoSeries));

        Assert.True(manager.SetCustomTitle(_shokoSeries, "Renamed"));
        Assert.Equal(2, harness.Updates(_shokoSeries));

        Assert.True(manager.SetCustomOverview(_shokoSeries, "Told."));
        Assert.Equal(3, harness.Updates(_shokoSeries));

        Assert.True(manager.SetCustomSortTitle(_shokoSeries, "Sorted"));
        Assert.Equal(4, harness.Updates(_shokoSeries));

        Assert.True(manager.SetCustomTitle(_shokoSeries, null));
        Assert.Equal(5, harness.Updates(_shokoSeries));

        Assert.False(manager.SetCustomOverview(_shokoSeries, "Told."));
        Assert.Equal(5, harness.Updates(_shokoSeries));
    }

    [Fact]
    public void ACustomTitleReplacingAnotherPickRaisesOnce()
    {
        using var harness = new Harness();
        var manager = harness.Manager;
        var picked = manager.AddText(_pluginSeries, Title("Picked elsewhere"));
        manager.SetPreferredTitle(_shokoSeries, (ITitle)picked);
        var before = harness.Updates(_shokoSeries);

        // The pick gives way to the typed title: two writes, one update.
        Assert.True(manager.SetCustomTitle(_shokoSeries, "Typed"));

        Assert.Equal(before + 1, harness.Updates(_shokoSeries));
    }

    [Fact]
    public void ACustomTitleOnAMissingShokoEntryIsRefused()
    {
        using var harness = new Harness();

        Assert.Throws<ArgumentException>(() => harness.Manager.SetCustomTitle(new(MetadataSource.Shoko, MetadataEntityType.Series, "404"), "Nobody"));
        Assert.Throws<ArgumentException>(() => harness.Manager.SetCustomTitle(_pluginSeries, "Not Shoko"));
    }

    #endregion
}
