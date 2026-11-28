using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NHibernate;
using NLog;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Server.Databases;
using Shoko.Server.Models;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.NHibernate;
using Shoko.Server.Tasks;
using Shoko.Server.Utilities;

#pragma warning disable CS0618
#pragma warning disable CA1822
namespace Shoko.Server.Repositories.Cached;

public class AnimeSeriesRepository(DatabaseFactory databaseFactory) : BaseCachedRepository<AnimeSeries, int>(databaseFactory)
{
    private static readonly Logger logger = LogManager.GetCurrentClassLogger();

    private PocoIndex<int, AnimeSeries, int>? AniDBIds;
    private PocoIndex<int, AnimeSeries, int>? Groups;

    protected override void OnBeginDelete(AnimeSeries obj)
    {
        RepoFactory.AnimeSeries_User.Delete(RepoFactory.AnimeSeries_User.GetBySeriesID(obj.AnimeSeriesID));
    }

    protected override void OnEndDelete(AnimeSeries obj)
    {
        // The name a user gave the series goes with it.
        TextAccess.Reachable?.RemoveTexts(((IMetadata)obj).ID);
        SeriesSearch.MarkStale(obj.AnimeSeriesID);
        if (obj.AnimeGroupID <= 0)
        {
            return;
        }

        logger.Trace("Updating group stats by group from AnimeSeriesRepository.Delete: {0}",
            obj.AnimeGroupID);
        // A series stored without a group (ID 0) has none to update.
        var oldGroup = obj.AnimeGroupID > 0 ? RepoFactory.AnimeGroup.GetByID(obj.AnimeGroupID) : null;
        if (oldGroup != null)
        {
            RepoFactory.AnimeGroup.Save(oldGroup, true);
        }
    }

    protected override int SelectKey(AnimeSeries entity)
    {
        return entity.AnimeSeriesID;
    }

    protected override void UpdateCacheUnsafe(AnimeSeries cr)
    {
        // The index still holds the group the series was in before this save.
        int[]? before = null;
        var isNew = Groups is null || !Groups.TryGetIndexedKeys(cr.AnimeSeriesID, out before);
        var previousGroupID = before?.FirstOrDefault() ?? 0;
        base.UpdateCacheUnsafe(cr);
        if (!isNew && previousGroupID == cr.AnimeGroupID)
            return;

        // Group names follow their series, filter names follow the series'
        // groups, and a new series is not in the search yet.
        if (previousGroupID > 0)
            TextAccess.Forget(GroupEntry(previousGroupID));
        if (cr.AnimeGroupID > 0 && cr.AnimeGroupID != previousGroupID)
            TextAccess.Forget(GroupEntry(cr.AnimeGroupID));
        TextAccess.ForgetFilters(((IMetadata)cr).ID);
        if (isNew)
            SeriesSearch.MarkStale(cr.AnimeSeriesID);
    }

    /// <inheritdoc />
    /// <remarks>
    ///   A save forgets only the groups the series left and joined, which
    ///   <see cref="UpdateCacheUnsafe"/> sees, as most saves only count and
    ///   the group's name reads the series.
    /// </remarks>
    protected override IEnumerable<MetadataGuid> TextEntriesOf(AnimeSeries entity, bool removed)
        => removed ? base.TextEntriesOf(entity, removed) : [];

    /// <summary>
    ///   The text manager's entry for a Shoko group.
    /// </summary>
    /// <param name="groupID">The Shoko group ID.</param>
    /// <returns>The entry.</returns>
    private static MetadataGuid GroupEntry(int groupID)
        => new(MetadataSource.Shoko, MetadataEntityType.Collection, groupID.ToString());

    public override void PopulateIndexes()
    {
        AniDBIds = Cache.CreateIndex(a => a.AniDB_ID);
        Groups = Cache.CreateIndex(a => a.AnimeGroupID);
    }

    public override void RegenerateDb()
    {
        try
        {
            SystemService.StartupMessage =
                $"Database - Validating - {nameof(AnimeSeries)} Database Regeneration - Caching Titles & Overview...";
            foreach (var series in Cache.GetAll().ToList())
            {
                _ = series.PreferredTitle;
                _ = series.PreferredOverview;
                _ = series.Titles;
            }

            var sers = FindSeriesWithoutGroup(Cache.GetAll(), groupID => RepoFactory.AnimeGroup.GetByID(groupID) is not null);
            var max = sers.Count;
            SystemService.StartupMessage = $"Database - Validating - {nameof(AnimeSeries)} Database Regeneration - Ensuring Groups Exist...";

            var groupCreator = ISystemService.StaticServices.GetRequiredService<AnimeGroupCreator>();
            var failed = 0;
            for (var i = 0; i < max; i++)
            {
                var s = sers[i];
                var missingGroupID = s.AnimeGroupID;
                AnimeGroup? group = null;
                try
                {
                    group = groupCreator.GetOrCreateSingleGroupForSeries(s);
                    s.AnimeGroupID = group.AnimeGroupID;
                    Save(s, false);
                }
                catch (Exception ex)
                {
                    failed++;
                    s.AnimeGroupID = missingGroupID;
                    logger.Warn(ex, "Unable to give series {SeriesID} (AniDB anime {AnimeID}) a group in place of missing group {GroupID}.", s.AnimeSeriesID, s.AniDB_ID,
                        missingGroupID);

                    // A group made for the series and left without it would have no name.
                    if (group is { AnimeGroupID: > 0 } && group.AllSeries.Count == 0)
                        RepoFactory.AnimeGroup.Delete(group);
                }

                if (i % 10 != 0) continue;
                SystemService.StartupMessage =
                    $"Database - Validating - {nameof(AnimeSeries)} DbRegen - Ensuring Groups Exist - {i}/{max}...";
            }

            SystemService.StartupMessage =
                $"Database - Validating - {nameof(AnimeSeries)} DbRegen - Ensuring Groups Exist - {max}/{max}...";
            if (max > 0)
                logger.Info("Gave {Count} series whose group was missing a group; {Failed} could not be given one.", max - failed, failed);
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }

    /// <summary>
    ///   The series without a group: stored without one, or in a group that
    ///   no longer exists.
    /// </summary>
    /// <param name="series">The series to look through.</param>
    /// <param name="groupExists">Tells whether a group ID names a stored group.</param>
    /// <returns>The series without a group.</returns>
    internal static List<AnimeSeries> FindSeriesWithoutGroup(IEnumerable<AnimeSeries> series, Func<int, bool> groupExists)
        => series.Where(s => s.AnimeGroupID is 0 || !groupExists(s.AnimeGroupID)).ToList();

    public override void Save(AnimeSeries obj)
    {
        Save(obj, true);
    }

    public virtual void Save(AnimeSeries obj, bool updateGroups, bool alsoupdateepisodes = false)
    {
        var animeID = obj.AniDB_Anime?.MainTitle ?? obj.AniDB_ID.ToString();
        logger.Trace($"Saving Series {animeID}");
        var totalSw = Stopwatch.StartNew();
        var sw = Stopwatch.StartNew();
        var newSeries = false;
        AnimeGroup? oldGroup = null;
        // Updated Now
        obj.DateTimeUpdated = DateTime.Now;
        var isMigrating = false;
        if (obj.AnimeSeriesID == 0)
        {
            newSeries = true; // a new series
        }
        else
        {
            // get the old version from the DB
            sw.Stop();
            logger.Trace($"Saving Series {animeID} | Got Database Lock in {sw.Elapsed.TotalSeconds:0.00###}s");
            sw.Restart();
            using var session = _databaseFactory.SessionFactory.OpenSession();
            var oldSeries = session.Get<AnimeSeries>(obj.AnimeSeriesID);
            sw.Stop();
            logger.Trace($"Saving Series {animeID} | Got Series from Database in {sw.Elapsed.TotalSeconds:0.00###}s");
            sw.Restart();

            if (oldSeries != null)
            {
                // means we are moving series to a different group
                if (oldSeries.AnimeGroupID != obj.AnimeGroupID)
                {
                    logger.Trace($"Saving Series {animeID} | Group ID is different. Moving to new group");
                    // A row stored without a group (ID 0) has no old group, and saving it
                    // with one is how the start-up check repairs it.
                    oldGroup = oldSeries.AnimeGroupID > 0 ? RepoFactory.AnimeGroup.GetByID(oldSeries.AnimeGroupID) : null;
                    if (obj.AnimeGroupID is not 0 && obj.AnimeGroupID == AnimeGroupCreator.TemporaryGroupID)
                    {
                        isMigrating = true;
                    }

                    newSeries = true;
                }
            }
            else
            {
                // should not happen, but if it does, recover
                newSeries = true;
                logger.Trace(
                    $"Saving Series {animeID} | Unable to get series from database, attempting to make new record");
            }
        }

        if (newSeries && !isMigrating)
        {
            sw.Stop();
            logger.Trace($"Saving Series {animeID} | New Series added. Need to save first to get an ID");
            sw.Restart();
            base.Save(obj);
            sw.Stop();
            logger.Trace($"Saving Series {animeID} | Saved new series in {sw.Elapsed.TotalSeconds:0.00###}s");
            sw.Restart();
        }

        var seasons = obj.AniDB_Anime?.YearlySeasons;
        if (seasons == null || !seasons.Any()) RegenerateSeasons(obj, sw, animeID);

        sw.Stop();
        logger.Trace($"Saving Series {animeID} | Saving Series to Database");
        sw.Restart();
        base.Save(obj);
        sw.Stop();
        logger.Trace($"Saving Series {animeID} | Saved Series to Database in {sw.Elapsed.TotalSeconds:0.00###}s");
        sw.Restart();

        if (updateGroups && !isMigrating) UpdateGroups(obj, animeID, sw, oldGroup!);

        if (alsoupdateepisodes) UpdateEpisodes(obj, sw, animeID);

        sw.Stop();
        totalSw.Stop();
        logger.Trace($"Saving Series {animeID} | Finished Saving in {totalSw.Elapsed.TotalSeconds:0.00###}s");
    }

    private static void RegenerateSeasons(AnimeSeries obj, Stopwatch sw, string animeID)
    {
        sw.Stop();
        logger.Trace(
            $"Saving Series {animeID} | AniDB_Anime Contract is invalid or Seasons not generated. Regenerating");
        sw.Restart();
        var anime = obj.AniDB_Anime;
        if (anime != null)
        {
            RepoFactory.AniDB_Anime.Save(anime);
        }

        sw.Stop();
        logger.Trace($"Saving Series {animeID} | Regenerated AniDB_Anime Contract in {sw.Elapsed.TotalSeconds:0.00###}s");
        sw.Restart();
    }

    private static void UpdateEpisodes(AnimeSeries obj, Stopwatch sw, string animeID)
    {
        sw.Stop();
        logger.Trace($"Saving Series {animeID} | Updating Episodes");
        sw.Restart();
        var eps = RepoFactory.AnimeEpisode.GetBySeriesID(obj.AnimeSeriesID);
        RepoFactory.AnimeEpisode.Save(eps);
        sw.Stop();
        logger.Trace($"Saving Series {animeID} | Updated Episodes in {sw.Elapsed.TotalSeconds:0.00###}s");
        sw.Restart();
    }

    private static void UpdateGroups(AnimeSeries obj, string animeID, Stopwatch sw, AnimeGroup oldGroup)
    {
        logger.Trace($"Saving Series {animeID} | Also Updating Group {obj.AnimeGroupID}");
        var grp = RepoFactory.AnimeGroup.GetByID(obj.AnimeGroupID);
        if (grp != null)
        {
            RepoFactory.AnimeGroup.Save(grp, true);
        }
        else
            logger.Trace($"Saving Series {animeID} | Group {obj.AnimeGroupID} was not found. Not Updating");

        sw.Stop();
        logger.Trace($"Saving Series {animeID} | Updated Group {obj.AnimeGroupID} in {sw.Elapsed.TotalSeconds:0.00###}s");
        sw.Restart();

        // Last ditch to make sure we aren't just updating the same group twice (shouldn't be)
        if (oldGroup != null && grp?.AnimeGroupID != oldGroup.AnimeGroupID)
        {
            logger.Trace($"Saving Series {animeID} | Also Updating previous group {oldGroup.AnimeGroupID}");
            RepoFactory.AnimeGroup.Save(oldGroup, true);
            sw.Stop();
            logger.Trace(
                $"Saving Series {animeID} | Updated old group {oldGroup.AnimeGroupID} in {sw.Elapsed.TotalSeconds:0.00###}s");
            sw.Restart();
        }
    }

    public async Task UpdateBatch(ISessionWrapper session, IReadOnlyCollection<AnimeSeries> seriesBatch)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(seriesBatch);

        if (seriesBatch.Count == 0)
        {
            return;
        }

        foreach (var series in seriesBatch)
        {
            await session.UpdateAsync(series);
            UpdateCache(series);
        }
    }

    public AnimeSeries? GetByAnimeID(int id)
    {
        if (id <= 0)
            return null;
        return AniDBIds!.GetOne(id);
    }

    public List<AnimeSeries> GetByGroupID(int groupID)
    {
        if (groupID <= 0)
            return [];

        return Groups!.GetMultiple(groupID);
    }

    public List<AnimeSeries> GetMostRecentlyAdded(int maxResults, int userID)
    {
        var user = RepoFactory.ShokoUser.GetByID(userID);
        return user == null
            ? Cache.GetAll().OrderByDescending(a => a.DateTimeCreated).Take(maxResults).ToList()
            : Cache.GetAll().Where(user.AllowedSeries).OrderByDescending(a => a.DateTimeCreated).Take(maxResults)
                .ToList();
    }

    private const string DuplicateFilesQuery = @"
SELECT DISTINCT
    ani.AnimeID
FROM
    (
        SELECT
            vl.FileSize,
            vl.Hash
        FROM
            VideoLocal AS vl
        WHERE
            VideoLocalID IN (
                SELECT
                    VideoID
                FROM
                    VideoLocal_Place
                GROUP BY
                    VideoID
                HAVING
                    COUNT(DISTINCT CASE WHEN :joinLinks = 1 THEN PrimaryLocationID ELSE ID END) > 1
            )
        AND
            vl.Hash != ''
    ) AS vlp_selected
INNER JOIN
    CrossRef_File_Episode ani
    ON vlp_selected.Hash = ani.Hash
       AND vlp_selected.FileSize = ani.FileSize
GROUP BY
    ani.AnimeID
";

    #region Missing Links

    // The veto column is a JSON array of source values; older rows hold the old
    // names, which only differ in case.
    private const string MissingLinksWhere = @"
FROM
    AnimeSeries s
INNER JOIN
    AniDB_Anime a
    ON a.AnimeID = s.AniDB_ID
WHERE
    a.AnimeType NOT IN (:neverLinked)
    AND (s.DisabledAutoMatchSources IS NULL OR LOWER(s.DisabledAutoMatchSources) NOT LIKE :veto)
    AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_Metadata_Series x WHERE x.AnidbAnimeID = s.AniDB_ID AND x.Source = :source)
    AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_Metadata_Movie m WHERE m.AnidbAnimeID = s.AniDB_ID AND m.Source = :source)
";

    /// <summary>
    ///   Counts, in the database, the series missing a link on a source.
    /// </summary>
    /// <remarks>
    ///   Follows <c>MissingSourceLinkExpression</c>: the anime is of a type the
    ///   source links, the series has not vetoed the source, and there is no
    ///   series or movie-level row for it, not even an empty link. A series
    ///   without its AniDB anime is not counted.
    /// </remarks>
    /// <param name="source">The source.</param>
    /// <param name="neverLinked">The anime types the source is never linked for.</param>
    /// <returns>The number of series.</returns>
    public int CountMissingLinks(MetadataSource source, IReadOnlyCollection<AnimeType> neverLinked)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        return Convert.ToInt32(MissingLinksQuery(session, "SELECT COUNT(*) " + MissingLinksWhere, source, neverLinked).UniqueResult());
    }

    /// <summary>
    ///   Gets, from the database, the AniDB anime IDs of the series missing a
    ///   link on a source, by the rules <see cref="CountMissingLinks"/>
    ///   follows, for a caller that still has to leave some of them out.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="neverLinked">The anime types the source is never linked for.</param>
    /// <returns>The AniDB anime IDs.</returns>
    public IReadOnlyList<int> GetAnimeIDsMissingLinks(MetadataSource source, IReadOnlyCollection<AnimeType> neverLinked)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        return [.. MissingLinksQuery(session, "SELECT s.AniDB_ID AS AnimeID " + MissingLinksWhere, source, neverLinked)
            .AddScalar("AnimeID", NHibernateUtil.Int32)
            .List<int>()];
    }

    private static ISQLQuery MissingLinksQuery(ISession session, string sql, MetadataSource source, IReadOnlyCollection<AnimeType> neverLinked)
        => (ISQLQuery)session.CreateSQLQuery(sql)
            // An empty list is no valid SQL, and no type is (int)AnimeType.Unknown - 1.
            .SetParameterList("neverLinked", neverLinked.Count is 0 ? [(int)AnimeType.Unknown - 1] : neverLinked.Select(type => (int)type).ToArray())
            .SetParameter("veto", $"%\"{source.Value}\"%")
            // A source without a number has no rows, and no row holds -1, so both NOT EXISTS hold.
            .SetParameter("source", MetadataNumberRegistry.TryGetNumber(source, out var number) ? number : -1);

    #endregion

    /// <summary>
    ///   Gets the series with a file in more than one file group, as
    ///   stored: more than one location, or more than one primary location
    ///   when <paramref name="joinLinks"/> is on.
    /// </summary>
    public IEnumerable<AnimeSeries> GetWithDuplicateFiles(bool joinLinks = false)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        var ids = session.CreateSQLQuery(DuplicateFilesQuery)
            .AddScalar("AnimeID", NHibernateUtil.Int32)
            .SetParameter("joinLinks", joinLinks ? 1 : 0)
            .List<int>();

        return ids
            .Distinct()
            .Select(GetByAnimeID)
            .WhereNotNull();
    }

    public ImageEntityType[] GetAllImageTypes()
        => [ImageEntityType.Backdrop, ImageEntityType.Banner, ImageEntityType.Logo, ImageEntityType.Primary];

    public IEnumerable<int> GetAllYears()
    {
        var anime = RepoFactory.AnimeSeries.GetAll().Select(a => RepoFactory.AniDB_Anime.GetByAnimeID(a.AniDB_ID)).Where(a => a?.AirDate is not null).ToList();
        if (anime.Count == 0) yield break;
        var minDate = anime.Min(a => a!.AirDate!.Value);
        var maxDate = anime.Max(o => o!.EndDate ?? PartialDateOnly.Today);

        for (var year = minDate.Year; year <= maxDate.Year; year++)
        {
            var yearStart = new PartialDateOnly(year, 1, 1);
            var yearEnd = new PartialDateOnly(year, 12, 31);

            if (anime.Any(o => o!.AirDate <= yearEnd && (o.EndDate >= yearStart || o.EndDate is null)))
            {
                yield return year;
            }
        }
    }

    public SortedSet<(int Year, YearlySeason Season)> GetAllSeasons()
    {
        var anime = GetAll()
            .Select(a => RepoFactory.AniDB_Anime.GetByAnimeID(a.AniDB_ID))
            .Where(a => a is not null && (a.AirDate is not null || a.StartSeasonOverride is not null))
            .ToList();
        return GetAllSeasons(anime!);
    }

    public static SortedSet<(int Year, YearlySeason Season)> GetAllSeasons(IEnumerable<AniDB_Anime> anime)
    {
        var seasons = new SortedSet<(int Year, YearlySeason Season)>();
        foreach (var current in anime)
            foreach (var tuple in current.YearlySeasons)
                seasons.Add(tuple);

        return seasons;
    }
}
