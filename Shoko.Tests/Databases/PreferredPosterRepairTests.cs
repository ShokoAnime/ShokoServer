using System.Collections.Generic;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Server.Databases;
using Xunit;

namespace Shoko.Tests.Databases;

/// <summary>
/// Covers how the 6.0 upgrade reads the preferred images 5.x stored.
/// </summary>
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
}
