using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Databases;
using Shoko.Server.Models.CrossReference;
using Shoko.Server.Scheduling.Jobs.Actions;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached;

public class CrossRef_File_EpisodeRepository(
    ILogger<CrossRef_File_EpisodeRepository> logger,
    IServiceProvider serviceProvider,
    DatabaseFactory databaseFactory
) : BaseCachedRepository<CrossRef_File_Episode, int>(databaseFactory)
{
    private IQueueScheduler? _scheduler;

    private PocoIndex<int, CrossRef_File_Episode, string>? _ed2k;

    private PocoIndex<int, CrossRef_File_Episode, int>? _anidbAnimeIDs;

    private PocoIndex<int, CrossRef_File_Episode, int>? _anidbEpisodeIDs;

    protected override void OnEndSave(CrossRef_File_Episode obj)
    {
        ForgetPercentageRangesOfEpisode(obj.EpisodeID);
        _scheduler ??= serviceProvider.GetRequiredService<IQueueScheduler>();
        _scheduler.RunAfterCurrent<RefreshAnimeStatsJob>(j => j.AnimeID = obj.AnimeID).GetAwaiter().GetResult();
    }

    protected override void OnEndDelete(CrossRef_File_Episode obj)
    {
        ForgetPercentageRangesOfEpisode(obj.EpisodeID);
        if (obj is not { AnimeID: > 0 }) return;

        logger.LogTrace("Updating group stats by anime from CrossRef_File_EpisodeRepository.Delete: {AnimeID}", obj.AnimeID);
        _scheduler ??= serviceProvider.GetRequiredService<IQueueScheduler>();
        _scheduler.RunAfterCurrent<RefreshAnimeStatsJob>(j => j.AnimeID = obj.AnimeID).GetAwaiter().GetResult();
    }

    /// <summary>
    ///   A row's range depends on the other rows of its episode, so a change
    ///   to any of them makes every row of the episode work its range out again.
    /// </summary>
    /// <param name="episodeID">The AniDB episode ID.</param>
    private void ForgetPercentageRangesOfEpisode(int episodeID)
    {
        foreach (var xref in GetByEpisodeID(episodeID))
            xref.ForgetPercentageRange();
    }

    protected override int SelectKey(CrossRef_File_Episode entity)
        => entity.CrossRef_File_EpisodeID;

    public override void PopulateIndexes()
    {
        _ed2k = Cache.CreateIndex(a => a.Hash);
        _anidbAnimeIDs = Cache.CreateIndex(a => a.AnimeID);
        _anidbEpisodeIDs = Cache.CreateIndex(a => a.EpisodeID);
    }

    public virtual IReadOnlyList<CrossRef_File_Episode> GetByEd2k(string ed2k)
        => Ready(_ed2k).GetMultiple(ed2k).OrderBy(a => a.EpisodeOrder).ToList();

    public IReadOnlyList<CrossRef_File_Episode> GetByAnimeID(int animeID)
        => Ready(_anidbAnimeIDs).GetMultiple(animeID);

    public IReadOnlyList<CrossRef_File_Episode> GetByEpisodeID(int episodeID)
        => Ready(_anidbEpisodeIDs).GetMultiple(episodeID);
}
