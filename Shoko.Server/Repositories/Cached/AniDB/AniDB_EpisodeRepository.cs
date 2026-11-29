using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Server.Databases;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Services;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached.AniDB;

public class AniDB_EpisodeRepository(DatabaseFactory databaseFactory) : BaseCachedRepository<AniDB_Episode, int>(databaseFactory)
{
    /// <inheritdoc />
    /// <remarks>
    ///   The episode's texts read its row, and its anime's read its episodes.
    /// </remarks>
    protected override IEnumerable<MetadataGuid> TextEntriesOf(AniDB_Episode entity, bool removed)
        => [((IMetadata)entity).ID, MetadataTextManager.AnidbAnimeID(entity.AnimeID)];

    private PocoIndex<int, AniDB_Episode, int>? _episodesIDs;

    private PocoIndex<int, AniDB_Episode, int>? _animeIDs;

    protected override int SelectKey(AniDB_Episode entity)
        => entity.AniDB_EpisodeID;

    public override void PopulateIndexes()
    {
        _episodesIDs = Cache.CreateIndex(a => a.EpisodeID);
        _animeIDs = Cache.CreateIndex(a => a.AnimeID);
    }

    public virtual AniDB_Episode? GetByEpisodeID(int episodeID)
        => episodeID is not > 0 ? null : Ready(_episodesIDs).GetOne(episodeID);

    public IReadOnlyList<AniDB_Episode> GetByAnimeID(int animeID)
        => animeID is not > 0 ? [] : Ready(_animeIDs).GetMultiple(animeID);

    public IReadOnlyList<AniDB_Episode> GetForDate(DateTime startDate, DateTime endDate)
        => Cache.GetAll().Where(a => a.GetAirDateAsDate() is { } date && date >= startDate && date <= endDate).ToList();

    public IReadOnlyList<AniDB_Episode> GetByAnimeIDAndEpisodeNumber(int animeID, int episodeNumber)
        => GetByAnimeID(animeID)
            .Where(a => a.EpisodeNumber == episodeNumber && a.EpisodeType is EpisodeType.Episode)
            .ToList();

    public IReadOnlyList<AniDB_Episode> GetByAnimeIDAndEpisodeTypeNumber(int animeID, EpisodeType episodeType, int episodeNumber)
        => GetByAnimeID(animeID)
            .Where(a => a.EpisodeNumber == episodeNumber && a.EpisodeType == episodeType)
            .ToList();
}
