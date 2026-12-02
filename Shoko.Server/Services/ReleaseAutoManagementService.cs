using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.Release;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.AniDB;
using Shoko.Server.Settings;

namespace Shoko.Server.Services;

/// <summary>
/// Checks whether newly imported videos make any existing release candidate
/// redundant and, when <see cref="ReleaseComparisonPreferences.AllowDeletion"/>
/// is set, removes the redundant files.
/// </summary>
public class ReleaseAutoManagementService(
    ISettingsProvider settingsProvider,
    VideoReleaseGroupingService grouper,
    ReleaseComparisonService comparer,
    VideoLocalRepository videoLocals,
    VideoLocal_PlaceRepository videoLocalPlaces,
    CrossRef_File_EpisodeRepository crossRefs,
    AnimeSeriesRepository animeSeries,
    AniDB_AnimeRepository anidbAnime,
    IVideoService videoService,
    ILogger<ReleaseAutoManagementService> logger)
{
    /// <summary>
    /// Groups all files for each series the video belongs to, ranks the
    /// candidates, and removes redundant files according to configured preferences.
    /// No-ops when <see cref="ReleaseComparisonPreferences.AutoDeleteOnImport"/> is false.
    /// Called by <see cref="VideoReleaseService"/> once a release is saved: from
    /// <c>FireSearchCompleted</c> and <c>FindReleaseForVideo</c> after a successful
    /// search, and from <c>SaveReleaseForVideo</c> for a release saved outside one.
    /// </summary>
    /// <param name="video">The video whose release was just saved.</param>
    /// <returns>
    /// <c>true</c> if the incoming <paramref name="video"/> was itself deleted
    /// (i.e. it was the redundant candidate); <c>false</c> otherwise.
    /// </returns>
    public async Task<bool> CheckAndAutoManage(IVideo video)
    {
        if (!settingsProvider.GetSettings().ReleaseComparisonPreferences.AutoDeleteOnImport)
            return false;

        var animeIDs = crossRefs.GetByEd2k(video.ED2K)
            .Select(x => x.AnimeID)
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        if (animeIDs.Count == 0)
            return false;

        foreach (var animeID in animeIDs)
        {
            var series = animeSeries.GetByAnimeID(animeID);
            if (series is null)
                continue;

            await CheckSeriesAsync(series);
        }

        // If the VideoLocal record is gone, auto-management deleted the incoming file.
        return videoLocals.GetByID(video.LocalID) is null;
    }

    /// <summary>
    /// Computes which file locations would be considered redundant for a series,
    /// given a pre-ranked list of candidates and an optional override for which
    /// candidate is the primary. Does not delete anything.
    /// </summary>
    /// <param name="series">The series to evaluate.</param>
    /// <param name="ranked">Candidates already ranked best-first.</param>
    /// <param name="videoLookup">Map of VideoLocalID to VideoLocal, used for per-file coverage.</param>
    /// <param name="preferPerFile">
    /// When true and the series is airing, per-file redundancy is used instead of
    /// whole-candidate redundancy. Pass null to use the server setting.
    /// </param>
    /// <param name="bypassEligibilityGate">
    /// When true, skip the primary-eligibility check (<see cref="ReleaseComparisonService.GetEligiblePrimaryCoverage"/>)
    /// and trust <c>ranked[0]</c>'s raw episode coverage instead. Intended for callers where
    /// the caller (not this method) already knows the primary was explicitly, deliberately
    /// selected by a user — e.g. a per-series <c>PreferredCandidateKey</c> override — as opposed
    /// to fully-automatic/unattended redundancy checks (on-import auto-delete, or the default
    /// candidate-list badges), which must always use the gate.
    /// </param>
    public IReadOnlyList<VideoLocal_Place> ComputeRedundantPlaces(
        AnimeSeries series,
        IReadOnlyList<VideoReleaseCandidate> ranked,
        Dictionary<int, VideoLocal> videoLookup,
        bool? preferPerFile = null,
        bool bypassEligibilityGate = false)
    {
        if (ranked.Count <= 1)
            return [];

        // Places belonging to the primary must never be deleted, even when the same
        // physical file appears as a filler in a secondary gap-fill candidate.
        var primaryPlaceIds = ranked[0].Places.Select(p => p.ID).ToHashSet();

        var eligibleCoverage = bypassEligibilityGate
            ? ranked[0].EpisodeCoverage
            : comparer.GetEligiblePrimaryCoverage(ranked[0]);
        if (eligibleCoverage.Count == 0)
            return [];

        var prefs = settingsProvider.GetSettings().ReleaseComparisonPreferences;
        var usePerFile = (preferPerFile ?? prefs.PerFileDeletionForAiringSeries) && IsSeriesAiring(series);

        if (usePerFile)
        {
            var seenIds = new HashSet<int>();
            var result = new List<VideoLocal_Place>();
            foreach (var candidate in ranked.Skip(1))
            {
                var redundantPlaces = comparer.GetRedundantPlaces(
                    eligibleCoverage, candidate.Places, p => GetFileEpisodeCoverage(p, videoLookup, series.AniDB_ID));
                foreach (var place in redundantPlaces)
                {
                    if (!primaryPlaceIds.Contains(place.ID) && seenIds.Add(place.ID))
                        result.Add(place);
                }
            }
            return result;
        }
        else
        {
            var redundant = comparer.GetRedundantCandidates(eligibleCoverage, ranked.Skip(1).ToList());
            var seenIds = new HashSet<int>();
            var result = new List<VideoLocal_Place>();
            foreach (var place in redundant.SelectMany(c => c.Places))
            {
                if (!primaryPlaceIds.Contains(place.ID) && seenIds.Add(place.ID))
                    result.Add(place);
            }
            return result;
        }
    }

    private async Task CheckSeriesAsync(AnimeSeries series)
    {
        var videos = videoLocals.GetByAniDBAnimeID(series.AniDB_ID)
            .Where(v => !v.IsVariation)
            .ToList();
        var places = videos.SelectMany(v => videoLocalPlaces.GetByVideoLocal(v.VideoLocalID)).ToList();
        if (places.Count == 0)
            return;

        var candidates = grouper.Group(places, series.AniDB_ID);
        if (candidates.Count <= 1)
            return;

        var ranked = comparer.Rank(candidates);
        var prefs = settingsProvider.GetSettings().ReleaseComparisonPreferences;

        // Places belonging to the primary must never be deleted, even when the same
        // physical file appears as a filler in a secondary gap-fill candidate.
        var primaryPlaceIds = ranked[0].Places.Select(p => p.ID).ToHashSet();

        var eligibleCoverage = comparer.GetEligiblePrimaryCoverage(ranked[0]);
        if (eligibleCoverage.Count == 0)
            return;

        if (prefs.PerFileDeletionForAiringSeries && IsSeriesAiring(series))
        {
            // Per-file redundancy for airing series: delete individual files from secondary
            // candidates when the primary already covers those specific episodes, while
            // keeping files for episodes the primary hasn't reached yet.
            var primary = ranked[0];

            var videoLookup = videos.ToDictionary(v => v.VideoLocalID);
            foreach (var candidate in ranked.Skip(1))
                await ProcessCandidatePerFileAsync(primary, eligibleCoverage, candidate, videoLookup, series, prefs, primaryPlaceIds);
        }
        else
        {
            // Whole-candidate redundancy: only delete when the entire candidate is covered.
            var redundant = comparer.GetRedundantCandidates(eligibleCoverage, ranked.Skip(1).ToList());
            if (redundant.Count == 0)
                return;

            if (!prefs.AllowDeletion)
            {
                LogRedundant(series, ranked[0], redundant);
                return;
            }

            foreach (var candidate in redundant)
                await DeleteCandidateAsync(candidate, primaryPlaceIds);
        }
    }

    private async Task ProcessCandidatePerFileAsync(
        VideoReleaseCandidate primary,
        IReadOnlySet<(EpisodeType, int)> eligibleCoverage,
        VideoReleaseCandidate secondary,
        Dictionary<int, VideoLocal> videoLookup,
        AnimeSeries series,
        ReleaseComparisonPreferences prefs,
        HashSet<int> primaryPlaceIds)
    {
        var redundantPlaces = comparer.GetRedundantPlaces(
            eligibleCoverage, secondary.Places, p => GetFileEpisodeCoverage(p, videoLookup, series.AniDB_ID))
            .Where(p => !primaryPlaceIds.Contains(p.ID))
            .ToList();
        var keptCount = secondary.Places.Count - redundantPlaces.Count;

        if (redundantPlaces.Count == 0)
            return;

        if (!prefs.AllowDeletion)
        {
            logger.LogInformation(
                "Series {SeriesTitle} (AniDB {AnimeID}, airing): {RedundantCount}/{TotalCount} file(s) in candidate " +
                "{Key} are individually redundant against primary {PrimaryKey}. AllowDeletion is false — no files will be removed.",
                series.Title, series.AniDB_ID, redundantPlaces.Count, secondary.Places.Count, secondary.Key, primary.Key);

            if (keptCount > 0)
                logger.LogDebug(
                    "  {KeptCount} file(s) in candidate {Key} cover episodes not yet reached by the primary and will be retained.",
                    keptCount, secondary.Key);
            return;
        }

        logger.LogInformation(
            "Auto-management (airing series): deleting {RedundantCount}/{TotalCount} redundant file(s) from candidate {Key} " +
            "for series {SeriesTitle} (AniDB {AnimeID})",
            redundantPlaces.Count, secondary.Places.Count, secondary.Key, series.Title, series.AniDB_ID);

        if (keptCount > 0)
            logger.LogDebug(
                "  Retaining {KeptCount} file(s) in candidate {Key} covering episodes not yet reached by the primary.",
                keptCount, secondary.Key);

        foreach (var place in redundantPlaces)
            await DeleteRedundantFile(place);
    }

    public bool IsSeriesAiring(AnimeSeries series)
    {
        var anime = anidbAnime.GetByAnimeID(series.AniDB_ID);
        if (anime is null)
            return false;
        // Airing = no end date yet, or end date is in the future.
        return anime.EndDate is null || anime.EndDate > DateTime.Now;
    }

    /// <summary>
    /// <paramref name="animeId"/> scopes episode resolution to this anime — see
    /// <see cref="VideoReleaseGroupingService.GetEpisodeCoverageForAnime(VideoLocal, int)"/>.
    /// Callers always operate on a single series/anime at a time.
    /// </summary>
    public IReadOnlySet<(EpisodeType, int)> GetFileEpisodeCoverage(
        VideoLocal_Place place, Dictionary<int, VideoLocal> videoLookup, int animeId)
        => videoLookup.TryGetValue(place.VideoID, out var video)
            ? grouper.GetEpisodeCoverageForAnime(video, animeId)
            : new HashSet<(EpisodeType, int)>();

    private void LogRedundant(AnimeSeries series, VideoReleaseCandidate primary,
        IReadOnlyList<VideoReleaseCandidate> redundant)
    {
        logger.LogInformation(
            "Series {SeriesTitle} (AniDB {AnimeID}): {RedundantCount} redundant release candidate(s) identified. " +
            "Primary: {PrimaryKey}. AllowDeletion is false — no files will be removed.",
            series.Title, series.AniDB_ID, redundant.Count, primary.Key);

        foreach (var c in redundant)
            logger.LogDebug(
                "  Redundant candidate {Key} covers {EpCount} episode(s): {Episodes}",
                c.Key,
                c.EpisodeCoverage.Count,
                string.Join(", ", c.EpisodeCoverage.Select(e => $"{e.Type}:{e.Number}")));
    }

    private async Task DeleteCandidateAsync(VideoReleaseCandidate candidate, HashSet<int> primaryPlaceIds)
    {
        var placesToDelete = candidate.Places.Where(p => !primaryPlaceIds.Contains(p.ID)).ToList();
        logger.LogInformation(
            "Auto-management: deleting redundant release candidate {Key} ({FileCount} file(s))",
            candidate.Key, placesToDelete.Count);

        foreach (var place in placesToDelete)
            await DeleteRedundantFile(place);
    }

    /// <summary>
    /// Deletes a redundant file from disk, then its record. A file that cannot
    /// be deleted, such as on a read-only file system, keeps its record, so
    /// Shoko never loses track of a file still on disk.
    /// </summary>
    internal async Task DeleteRedundantFile(VideoLocal_Place place)
    {
        try
        {
            await videoService.DeleteVideoFile(place, removeFile: true, removeFolders: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Auto-management: could not delete redundant file {RelativePath}; keeping it and its record. (Location={LocationID})", place.RelativePath, place.ID);
        }
    }
}
