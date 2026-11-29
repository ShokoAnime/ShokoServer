using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;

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

    #region Preferred Posters | Repair

    /// <summary>
    ///   Repairs the preferred posters the 6.0 upgrade mixed up. It read the
    ///   AniDB posters 5.x users picked as TMDB image IDs, so each series got
    ///   whichever TMDB image had its anime's ID. Such a poster belongs to none
    ///   of the entries the series is linked to: it goes back to the anime's
    ///   AniDB poster, or is removed when the anime has none.
    /// </summary>
    public static void RepairMixedUpPreferredPosters()
    {
        var repairs = FindMixedUpPreferredPosters();
        if (repairs.Count is 0)
        {
            _logger.Info("Repaired preferred posters: none were mixed up.");
            return;
        }

        var restored = 0;
        var removed = 0;
        foreach (var (xref, anidbPoster) in repairs)
        {
            if (anidbPoster is null)
            {
                RepoFactory.ShokoImage_Entity.Delete(xref);
                removed++;
                continue;
            }

            var existing = RepoFactory.ShokoImage_Entity.GetByEntityForType(xref.EntitySource, xref.EntityType, xref.EntityID, xref.ImageType)
                .FirstOrDefault(other => other.ID != xref.ID && other.ImageID == anidbPoster.ImageID && other.Source == xref.Source);
            if (existing is not null)
            {
                RepoFactory.ShokoImage_Entity.Delete(xref);
                existing.IsPreferred = true;
                existing.IsEnabled = true;
                existing.IsDesired = true;
                existing.LastUpdatedAt = DateTime.Now;
                RepoFactory.ShokoImage_Entity.Save(existing);
            }
            else
            {
                xref.ImageID = anidbPoster.ImageID;
                xref.PrimaryImageID = anidbPoster.PrimaryImageID;
                xref.ImageSource = anidbPoster.ImageSource;
                xref.LastUpdatedAt = DateTime.Now;
                RepoFactory.ShokoImage_Entity.Save(xref);
            }

            restored++;
        }

        _logger.Info("Repaired {Count} mixed up preferred posters: {Restored} back to the AniDB poster, {Removed} removed.", repairs.Count, restored, removed);
    }

    /// <summary>
    ///   Finds the preferred TMDB posters of Shoko series that belong to none
    ///   of the entries the series is linked to, with the AniDB poster each
    ///   should have been.
    /// </summary>
    /// <returns>
    ///   Each mixed up preferred poster, with the link of the anime's AniDB
    ///   poster, or <c>null</c> when the anime has none.
    /// </returns>
    internal static IReadOnlyList<(ShokoImage_Entity Xref, ShokoImage_Entity? AnidbPoster)> FindMixedUpPreferredPosters()
    {
        var repairs = new List<(ShokoImage_Entity, ShokoImage_Entity?)>();
        var preferredPosters = RepoFactory.ShokoImage_Entity.GetByEntity(MetadataSource.Shoko, MetadataEntityType.Series)
            .Where(xref => xref.IsPreferred && xref.ImageType is ImageEntityType.Primary && xref.ImageSource == MetadataSource.TMDB)
            .ToList();
        foreach (var xref in preferredPosters)
        {
            if (!int.TryParse(xref.EntityID, out var seriesID) || RepoFactory.AnimeSeries.GetByID(seriesID) is not { } series)
                continue;

            var linkedImages = new HashSet<Guid>();
            foreach (var entityID in GetImageEntitiesOfSeries(series))
            {
                foreach (var other in RepoFactory.ShokoImage_Entity.GetByEntity(entityID))
                {
                    if (other.ID == xref.ID)
                        continue;

                    linkedImages.Add(other.ImageID);
                    linkedImages.Add(other.PrimaryImageID);
                }
            }

            if (linkedImages.Contains(xref.ImageID) || linkedImages.Contains(xref.PrimaryImageID))
                continue;

            var anidbPoster = RepoFactory.ShokoImage_Entity
                .GetByEntityForType(MetadataSource.AniDB, MetadataEntityType.Series, series.AniDB_ID.ToString(), ImageEntityType.Primary)
                .Where(other => other.ImageSource == MetadataSource.AniDB)
                .OrderBy(other => other.Source != MetadataSource.AniDB)
                .ThenBy(other => other.Ordering)
                .FirstOrDefault();
            repairs.Add((xref, anidbPoster));
        }

        return repairs;
    }

    /// <summary>
    ///   Every entry a Shoko series shows the images of: itself, its anime,
    ///   and the series, seasons and movies of any source it is linked to,
    ///   with the seasons of each linked series.
    /// </summary>
    /// <param name="series">The Shoko series.</param>
    /// <returns>The entries.</returns>
    private static HashSet<MetadataGuid> GetImageEntitiesOfSeries(AnimeSeries series)
    {
        var entities = new HashSet<MetadataGuid>
        {
            new(MetadataSource.Shoko, MetadataEntityType.Series, series.AnimeSeriesID.ToString()),
            new(MetadataSource.AniDB, MetadataEntityType.Series, series.AniDB_ID.ToString()),
        };
        foreach (var link in RepoFactory.CrossRef_AniDB_Metadata_Series.GetByAnidbAnimeID(series.AniDB_ID))
        {
            if (link.IsUnlinked)
                continue;

            entities.Add(new(link.Source, link.ProviderType, link.ProviderID));
            if (link.ProviderType == MetadataEntityType.Series)
                foreach (var season in RepoFactory.Metadata_Season.GetBySeriesID(link.Source, link.ProviderID))
                    entities.Add(new(season.Source, MetadataEntityType.Season, season.ProviderID));
        }

        foreach (var link in RepoFactory.CrossRef_AniDB_Metadata_Movie.GetByAnidbAnimeID(series.AniDB_ID))
        {
            if (!link.IsUnlinked)
                entities.Add(new(link.Source, MetadataEntityType.Movie, link.ProviderID));
        }

        return entities;
    }

    #endregion
}
