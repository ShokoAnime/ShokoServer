using System;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;

namespace Shoko.Server.Databases;

public partial class DatabaseFixes
{
    #region Preferred Posters | Legacy Sources

    /// <summary>
    ///   Tells which source an old preferred image row names. 5.x wrote the
    ///   <c>DataSourceType</c> of <c>Shoko.Models</c> (<c>1</c> for AniDB,
    ///   <c>4</c> for TMDB), and the 6.0 builds before the unified images the
    ///   <c>DataSource</c> of the abstractions (<c>0</c> for AniDB, <c>1</c>
    ///   for TMDB). A <c>1</c> is an AniDB poster when it is an anime's poster
    ///   naming that anime, as 5.x stored them, or naming no TMDB image.
    /// </summary>
    /// <param name="imageSource">The stored source number.</param>
    /// <param name="imageType">The image type, already converted.</param>
    /// <param name="anidbAnimeID">The anime the row is for.</param>
    /// <param name="anidbEpisodeID">The episode the row is for, if any.</param>
    /// <param name="imageID">The stored image ID.</param>
    /// <param name="isTmdbImageID">Whether an ID is an old TMDB image ID.</param>
    /// <returns><see cref="MetadataSource.AniDB"/>, <see cref="MetadataSource.TMDB"/>, or <c>null</c> for any other source.</returns>
    internal static MetadataSource? GetLegacyPreferredImageSource(
        int imageSource,
        ImageEntityType imageType,
        int anidbAnimeID,
        int? anidbEpisodeID,
        int imageID,
        Func<int, bool> isTmdbImageID
    )
    {
        var isAnimePoster = imageType is ImageEntityType.Primary && anidbEpisodeID is null or 0;
        return imageSource switch
        {
            0 when isAnimePoster => MetadataSource.AniDB,
            1 when isAnimePoster && (imageID == anidbAnimeID || !isTmdbImageID(imageID)) => MetadataSource.AniDB,
            1 or 4 => MetadataSource.TMDB,
            _ => null,
        };
    }

    #endregion
}
