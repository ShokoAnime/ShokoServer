using System;
using System.Collections.Generic;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Server.Databases;
using Shoko.Server.Models.CrossReference;
using Shoko.Server.Models.Metadata;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.Metadata;
using Shoko.Tests.Infrastructure;
using Xunit;

#pragma warning disable CS0618
namespace Shoko.Tests.Databases;

/// <summary>
/// Covers how the 6.0 upgrade reads the preferred images 5.x stored, and the
/// repair of the preferred posters it mixed up.
/// </summary>
[Collection(nameof(RepoFactoryCollection))]
public class PreferredPosterRepairTests
{
    #region Legacy Sources

    private static readonly HashSet<int> _tmdbImageIDs = [42, 7000];

    [Theory]
    [InlineData(1, 42, null, "anidb")]   // 5.x AniDB poster of anime 42, while TMDB image 42 exists
    [InlineData(1, 43, null, "anidb")]   // 5.x AniDB poster naming no TMDB image
    [InlineData(4, 7000, null, "tmdb")]  // 5.x TMDB poster
    [InlineData(0, 42, null, "anidb")]   // early 6.0 AniDB poster
    [InlineData(1, 7000, null, "tmdb")]  // early 6.0 TMDB poster
    [InlineData(1, 42, 5, "tmdb")]       // an episode's image is never AniDB
    [InlineData(2, 42, null, null)]      // TvDB
    public void TheSourceOfAnOldPreferredPosterIsReadForBothNumberings(int imageSource, int imageID, int? anidbEpisodeID, string? expected)
    {
        var source = DatabaseFixes.GetLegacyPreferredImageSource(imageSource, ImageEntityType.Primary, 42, anidbEpisodeID, imageID, _tmdbImageIDs.Contains);

        Assert.Equal(expected, source?.Value);
    }

    [Fact]
    public void AnOldBackdropIsNeverAnAnidbImage()
        => Assert.Equal(MetadataSource.TMDB, DatabaseFixes.GetLegacyPreferredImageSource(1, ImageEntityType.Backdrop, 42, null, 7000, _tmdbImageIDs.Contains));

    #endregion

    #region Repair

    private const int AnimeID = 42;

    private const int SeriesID = 7;

    private static readonly Guid _anidbPoster = Guid.Parse("0a000000-0000-0000-0000-000000000000");

    private static readonly Guid _showPoster = Guid.Parse("0b000000-0000-0000-0000-000000000000");

    private static readonly Guid _seasonPoster = Guid.Parse("0c000000-0000-0000-0000-000000000000");

    private static readonly Guid _otherShowPoster = Guid.Parse("0d000000-0000-0000-0000-000000000000");

    private static ShokoImage_Entity Xref(int id, Guid imageID, MetadataSource imageSource, MetadataGuid entity, MetadataSource source, bool preferred = false)
        => new()
        {
            ID = id,
            ImageID = imageID,
            PrimaryImageID = imageID,
            ImageType = ImageEntityType.Primary,
            ImageSource = imageSource,
            EntitySource = entity.Source,
            EntityType = entity.EntityType,
            EntityID = entity.ID,
            IsPreferred = preferred,
            IsEnabled = true,
            IsDesired = true,
            Source = source,
        };

    private static ShokoImage_Entity Preferred(int id, Guid imageID)
        => Xref(id, imageID, MetadataSource.TMDB, new(MetadataSource.Shoko, MetadataEntityType.Series, SeriesID.ToString()), MetadataSource.User, preferred: true);

    private static RepoFactoryScope Scope(bool withAnidbPoster, params ShokoImage_Entity[] preferred)
    {
        var xrefs = new List<ShokoImage_Entity>(preferred)
        {
            Xref(100, _showPoster, MetadataSource.TMDB, new(MetadataSource.TMDB, MetadataEntityType.Series, "300"), MetadataSource.TMDB),
            Xref(101, _seasonPoster, MetadataSource.TMDB, new(MetadataSource.TMDB, MetadataEntityType.Season, "301"), MetadataSource.TMDB),
            Xref(102, _otherShowPoster, MetadataSource.TMDB, new(MetadataSource.TMDB, MetadataEntityType.Series, "900"), MetadataSource.TMDB),
        };
        if (withAnidbPoster)
            xrefs.Add(Xref(103, _anidbPoster, MetadataSource.AniDB, new(MetadataSource.AniDB, MetadataEntityType.Series, AnimeID.ToString()), MetadataSource.AniDB));

        return new RepoFactoryScope()
            .With<ShokoImage_EntityRepository, int, ShokoImage_Entity>(xref => xref.ID, xrefs)
            .With<AnimeSeriesRepository, int, AnimeSeries>(series => series.AnimeSeriesID, [new() { AnimeSeriesID = SeriesID, AniDB_ID = AnimeID }])
            .With<CrossRef_AniDB_Metadata_SeriesRepository, int, CrossRef_AniDB_Metadata_Series>(xref => xref.CrossRef_AniDB_Metadata_SeriesID,
                [new() { CrossRef_AniDB_Metadata_SeriesID = 1, Source = MetadataSource.TMDB, AnidbAnimeID = AnimeID, ProviderID = "300" }])
            .With<CrossRef_AniDB_Metadata_MovieRepository, int, CrossRef_AniDB_Metadata_Movie>(xref => xref.CrossRef_AniDB_Metadata_MovieID, [])
            .With<Metadata_SeasonRepository, int, Metadata_Season>(season => season.Metadata_SeasonID,
                [new() { Metadata_SeasonID = 1, Source = MetadataSource.TMDB, ProviderID = "301", SeriesID = "300" }]);
    }

    [Fact]
    public void APreferredPosterOfAnotherShowGoesBackToTheAnidbPoster()
    {
        using var _ = Scope(true, Preferred(1, _otherShowPoster));

        var (xref, anidbPoster) = Assert.Single(DatabaseFixes.FindMixedUpPreferredPosters());

        Assert.Equal(1, xref.ID);
        Assert.Equal(_anidbPoster, anidbPoster?.ImageID);
    }

    [Fact]
    public void APreferredPosterNoEntryHasIsMixedUpToo()
    {
        using var _ = Scope(false, Preferred(1, Guid.Parse("0e000000-0000-0000-0000-000000000000")));

        var (_, anidbPoster) = Assert.Single(DatabaseFixes.FindMixedUpPreferredPosters());

        Assert.Null(anidbPoster);
    }

    [Theory]
    [InlineData("0b000000-0000-0000-0000-000000000000")] // the linked show's poster
    [InlineData("0c000000-0000-0000-0000-000000000000")] // a poster of the linked show's season
    public void APreferredPosterOfALinkedEntryIsKept(string imageID)
    {
        using var _ = Scope(true, Preferred(1, Guid.Parse(imageID)));

        Assert.Empty(DatabaseFixes.FindMixedUpPreferredPosters());
    }

    [Fact]
    public void APreferredAnidbPosterIsKept()
    {
        var preferred = Preferred(1, _anidbPoster);
        preferred.ImageSource = MetadataSource.AniDB;
        using var _ = Scope(true, preferred);

        Assert.Empty(DatabaseFixes.FindMixedUpPreferredPosters());
    }

    #endregion
}
