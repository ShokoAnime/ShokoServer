using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.Utilities;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Concurrency;
using Shoko.Server.Providers.AniDB.Interfaces;
using Shoko.Server.Providers.AniDB.UDP.Info;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.AniDB;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Scheduling.Acquisition.Attributes;
using Shoko.Server.Scheduling.Concurrency;
using Shoko.Server.Settings;

namespace Shoko.Server.Actions;

/// <summary>
///   Update the AniDB calendar data for use on the dashboard.
/// </summary>
/// <remarks>
///   Asks over AniDB's UDP API, so its runs wait while the UDP API cannot be
///   used, and runs one at a time with the other AniDB UDP jobs.
/// </remarks>
/// <param name="requestFactory">Makes the UDP request.</param>
/// <param name="anidbService">Queues the refreshes.</param>
/// <param name="settingsProvider">The settings.</param>
/// <param name="anidbAnime">The AniDB anime.</param>
/// <param name="anidbAnimeUpdates">When each AniDB anime was last updated.</param>
/// <param name="animeSeries">The series.</param>
[AniDBUdpRateLimited]
[DisallowConcurrencyGroup(ConcurrencyGroups.AniDB_UDP)]
[JobPriority(Default = 30, Prioritized = 80)]
public sealed class UpdateAnidbCalendarAction(
    IRequestFactory requestFactory,
    IAnidbService anidbService,
    ISettingsProvider settingsProvider,
    AniDB_AnimeRepository anidbAnime,
    AniDB_AnimeUpdateRepository anidbAnimeUpdates,
    AnimeSeriesRepository animeSeries
) : IScheduledAction
{
    public string Name => "Update AniDB Calendar";

    public string? Description => "Update the AniDB calendar data for use on the dashboard.";

    public ActionCategory Category => ActionCategory.AniDB;

    public TimeSpan? MinimumInterval => TimeSpan.FromHours(4);

    public bool ScheduleCountsManualRuns => true;

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        // we will always assume that an anime was downloaded via http first
        var settings = settingsProvider.GetSettings();
        var request = requestFactory.Create<RequestCalendar>();
        var response = await request.SendAsync(token);

        var entries = (response.Response?.Next25Anime ?? [])
            .Concat(response.Response?.Previous25Anime ?? [])
            .Where(cal => cal.AnimeID is not 0)
            .ToList();
        var items = new ItemProgress(progress, entries.Count);
        items.Report(0);
        foreach (var cal in entries)
        {
            token.ThrowIfCancellationRequested();
            await GetAnime(cal, settings);
            items.Increment();
        }
    }

    private async Task GetAnime(ResponseCalendar.CalendarEntry cal, IServerSettings settings)
    {
        var anime = anidbAnime.GetByAnimeID(cal.AnimeID);
        var update = anidbAnimeUpdates.GetByAnimeID(cal.AnimeID);
        var refreshMethod = AnidbRefreshMethod.Remote | AnidbRefreshMethod.DeferToRemoteIfUnsuccessful;
        if (settings.AutoGroupSeries || settings.AniDb.DownloadRelatedAnime)
            refreshMethod |= AnidbRefreshMethod.DownloadRelations;
        if (settings.AniDb.AutomaticallyImportSeries)
            refreshMethod |= AnidbRefreshMethod.CreateShokoSeries;
        if (anime is not null && update is not null)
        {
            // don't update if the local data is less 2 days old
            var ts = DateTime.Now - update.UpdatedAt;
            if (ts.TotalDays >= 2)
            {
                await anidbService.ScheduleRefreshOfAnimeByID(cal.AnimeID, refreshMethod).ConfigureAwait(false);
            }
            else
            {
                // update the release date even if we don't update the anime record
                var releaseDate = PartialDateOnly.FromDateTime(cal.ReleaseDate);
                if (anime.AirDate == releaseDate) return;

                anime.AirDate = releaseDate;
                anime.ResetReleaseStatus();
                anime.ResetRegularAirDates();
                anime.ResetYearlySeasons();
                anidbAnime.Save(anime);
                var ser = animeSeries.GetByAnimeID(anime.AnimeID);
                if (ser is not null) animeSeries.Save(ser, true);
            }
        }
        else
        {
            await anidbService.ScheduleRefreshOfAnimeByID(cal.AnimeID, refreshMethod).ConfigureAwait(false);
        }
    }
}
