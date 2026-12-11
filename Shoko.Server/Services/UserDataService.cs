using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Models;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Scheduling;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Providers.AniDB;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Scheduling.Jobs.AniDB;
using Shoko.Server.Settings;
using Shoko.Server.Utilities;

using EpisodeType = Shoko.Abstractions.Metadata.Enums.EpisodeType;

namespace Shoko.Server.Services;

public class UserDataService(
    ILogger<UserDataService> logger,
    ISettingsProvider settingsProvider,
    IQueueScheduler schedulerFactory,
    IServiceProvider serviceProvider,
    VideoLocal_UserRepository videoUserDataRepository,
    AnimeEpisode_UserRepository episodeUserDataRepository,
    AnimeSeries_UserRepository seriesUserDataRepository,
    AnimeGroup_UserRepository groupUserDataRepository,
    ShokoUserRepository userRepository,
    Lazy<AnimeSeriesService> seriesService
) : IUserDataService
{
    // Lazy init. to prevent a circular dependency between this service, the
    // MyList service, and the services those depend on in turn.
    private IMylistService? _mylistService;

    #region Video User Data

    // One save of a user's data for a video at a time, so two saves of a new
    // video's data, such as two scrobbles sent at once, never both insert it.
    private readonly AsyncKeyedLocker<(int UserID, int VideoID)> _videoUserDataLocks = new();

    public event EventHandler<VideoUserDataSavedEventArgs>? VideoUserDataSaved;

    public IVideoUserData? GetVideoUserData(IVideo video, IUser user)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (video.LocalID is <= 0)
            throw new ArgumentException("video.LocalID must be greater than 0.", nameof(video));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        return videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, video.LocalID);
    }

    public IEnumerable<IVideoUserData> GetVideoUserDataForUser(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        return videoUserDataRepository.GetByUserID(user.LocalID);
    }

    public IReadOnlyList<IVideoUserData> GetVideoUserDataForVideo(IVideo video)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (video.LocalID is <= 0)
            throw new ArgumentException("video.LocalID must be greater than 0.", nameof(video));
        return videoUserDataRepository.GetByVideoLocalID(video.LocalID);
    }

    public async Task<IVideoUserData> SetVideoWatchedStatus(IVideo video, IUser user, bool watched = true, DateTime? watchedAt = null, VideoUserDataSaveReason reason = VideoUserDataSaveReason.None, bool noEpisodePropagation = false, bool updateStatsNow = true)
        => (await SaveVideoUserDataInternal(
            video,
            user,
            new()
            {
                ProgressPosition = TimeSpan.Zero,
                LastPlayedAt = watched ? watchedAt ?? DateTime.Now : null,
                LastUpdatedAt = DateTime.Now,
                NoEpisodePropagation = noEpisodePropagation,
            },
            reason: reason,
            updateStatsNow: updateStatsNow
        )).UserData;

    public async Task<IVideoUserData> SaveVideoUserData(IVideo video, IUser user, VideoUserDataUpdate userDataUpdate, VideoUserDataSaveReason reason = VideoUserDataSaveReason.None, bool updateStatsNow = true)
        => (await SaveVideoUserDataInternal(video, user, userDataUpdate, reason, null, updateStatsNow)).UserData;

    /// <summary>
    ///   Saves the user data like <see cref="SaveVideoUserData"/>, and also
    ///   reports whether the completion rule treated the position as finished.
    /// </summary>
    /// <param name="video">The video to save user data for.</param>
    /// <param name="user">The user to save user data for.</param>
    /// <param name="userDataUpdate">The update to save.</param>
    /// <param name="reason">The reason for the save.</param>
    /// <exception cref="ArgumentNullException">
    ///   Thrown when <paramref name="video"/>, <paramref name="user"/> or
    ///   <paramref name="userDataUpdate"/> is <c>null</c>.
    /// </exception>
    /// <returns>The saved user data and whether the rule applied.</returns>
    internal Task<VideoUserDataSaveResult> SaveVideoUserDataWithResult(IVideo video, IUser user, VideoUserDataUpdate userDataUpdate, VideoUserDataSaveReason reason)
        => SaveVideoUserDataInternal(video, user, userDataUpdate, reason);

    public async Task<IVideoUserData> ImportVideoUserData(IVideo video, IUser user, VideoUserDataUpdate userDataUpdate, string importSource, bool updateStatsNow = true)
        => (await SaveVideoUserDataInternal(video, user, userDataUpdate, VideoUserDataSaveReason.Import, importSource, updateStatsNow)).UserData;

    private async Task<VideoUserDataSaveResult> SaveVideoUserDataInternal(IVideo video, IUser user, VideoUserDataUpdate userDataUpdate, VideoUserDataSaveReason reason = VideoUserDataSaveReason.None, string? importSource = null, bool updateStatsNow = true)
    {
        ArgumentNullException.ThrowIfNull(user, nameof(user));
        ArgumentNullException.ThrowIfNull(video, nameof(video));
        ArgumentNullException.ThrowIfNull(userDataUpdate, nameof(userDataUpdate));
        if (reason is VideoUserDataSaveReason.Import && string.IsNullOrWhiteSpace(importSource))
            reason = VideoUserDataSaveReason.None;
        else if (reason is not VideoUserDataSaveReason.Import)
            importSource = null;
        if (reason is not (
            VideoUserDataSaveReason.None or
            VideoUserDataSaveReason.UserInteraction or
            VideoUserDataSaveReason.PlaybackStart or
            VideoUserDataSaveReason.PlaybackEnd or
            VideoUserDataSaveReason.PlaybackPause or
            VideoUserDataSaveReason.PlaybackResume or
            VideoUserDataSaveReason.PlaybackProgress or
            VideoUserDataSaveReason.Import
        ))
            reason = VideoUserDataSaveReason.None;

        // A position on a timeline other than the video's own is kept within,
        // and measured against, the runtime the caller declared for it.
        var duration = userDataUpdate is { HasProgressPosition: true, ProgressPosition: not null, ProgressDuration: { } declared }
            ? declared
            : video.MediaInfo is { } mediaInfo
                ? mediaInfo.Duration
                : (TimeSpan?)null;
        using var videoUserDataLock = await _videoUserDataLocks.LockAsync((user.LocalID, video.LocalID)).ConfigureAwait(false);
        var userData = videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, video.LocalID)
            ?? new() { UserID = user.LocalID, VideoLocalID = video.LocalID };
        var completionApplied = ApplyCompletionRule(userData, userDataUpdate, duration, reason, settingsProvider.GetSettings().CompletionThresholdPercent);
        // WatchedDate stores local time, but a caller can hand us UTC — the MyList
        // sync reads AniDB, which is UTC throughout. Read as local for both the
        // compare and the store, or an equal date in the other kind reads as a
        // change every time. Kept local to the method; the caller's update is
        // theirs, and assigning back would also flip HasLastPlayedAt. The same
        // goes for LastUpdated.
        var lastPlayedAt = userDataUpdate.LastPlayedAt.ToLocalColumn();
        var lastUpdatedAt = userDataUpdate.LastUpdatedAt.ToLocalColumn();

        var watchedStatusChanged = userDataUpdate.HasLastPlayedAt && (
            lastPlayedAt.HasValue
                ? !userData.WatchedDate.HasValue || !userData.WatchedDate.Value.Equals(lastPlayedAt.Value)
                : userData.WatchedDate.HasValue
        );
        var shouldSave = userData.VideoLocal_UserID is 0 ||
            watchedStatusChanged ||
            (lastUpdatedAt.HasValue && lastUpdatedAt.Value != userData.LastUpdated);
        if (watchedStatusChanged)
            userData.WatchedDate = lastPlayedAt;

        // Set the playback count if the update has it.
        if (userDataUpdate.PlaybackCount.HasValue)
        {
            // If set to a negative number, infer count from the last played date.
            if (userDataUpdate.PlaybackCount.Value < 0)
                userDataUpdate.PlaybackCount = userData.WatchedDate.HasValue ? 1 : 0;
            if (userDataUpdate.PlaybackCount.Value != userData.WatchedCount)
            {
                userData.WatchedCount = userDataUpdate.PlaybackCount.Value;
                shouldSave = true;
            }
        }
        // Increment the playback count if the video was watched
        else if (watchedStatusChanged && userDataUpdate.LastPlayedAt.HasValue)
        {
            userData.WatchedCount++;
        }

        // Set the progress if the update has it.
        if (userDataUpdate.HasProgressPosition)
        {
            if (userDataUpdate.ProgressPosition.HasValue)
            {
                // Ensure the progress is within a valid range for the video.
                if (userDataUpdate.ProgressPosition.Value < TimeSpan.Zero)
                    userDataUpdate.ProgressPosition = TimeSpan.Zero;
                else if (duration.HasValue && userDataUpdate.ProgressPosition.Value > duration.Value)
                    userDataUpdate.ProgressPosition = duration.Value;
            }

            if (userDataUpdate.ProgressPosition != userData.ProgressPosition)
            {
                userData.ProgressPosition = userDataUpdate.ProgressPosition;
                shouldSave = true;
            }

            // The declared runtime goes with the position, and only with it.
            var progressDuration = userDataUpdate.ProgressPosition.HasValue ? userDataUpdate.ProgressDuration : null;
            if (progressDuration != userData.ProgressDuration)
            {
                userData.ProgressDuration = progressDuration;
                shouldSave = true;
            }
        }
        // Reset the progress if the video was watched
        else if (watchedStatusChanged && userDataUpdate.LastPlayedAt.HasValue)
        {
            userData.ProgressPosition = null;
            userData.ProgressDuration = null;
        }

        // Set the last video stream index if the update has it.
        if (userDataUpdate.HasLastVideoStreamIndex)
        {
            if (userDataUpdate.LastVideoStreamIndex != userData.LastVideoStreamIndex)
            {
                userData.LastVideoStreamIndex = userDataUpdate.LastVideoStreamIndex;
                shouldSave = true;
            }
        }

        // Set the last audio stream index if the update has it.
        if (userDataUpdate.HasLastAudioStreamIndex)
        {
            if (userDataUpdate.LastAudioStreamIndex != userData.LastAudioStreamIndex)
            {
                userData.LastAudioStreamIndex = userDataUpdate.LastAudioStreamIndex;
                shouldSave = true;
            }
        }

        // Set the last subtitle stream index if the update has it.
        if (userDataUpdate.HasLastSubtitleStreamIndex)
        {
            if (userDataUpdate.LastSubtitleStreamIndex != userData.LastSubtitleStreamIndex)
            {
                userData.LastSubtitleStreamIndex = userDataUpdate.LastSubtitleStreamIndex;
                shouldSave = true;
            }
        }

        // Set the user tags if the update has them.
        if (userDataUpdate.UserTags is not null)
        {
            var list = userDataUpdate.UserTags.Distinct().Order().ToList();
            if (!list.SequenceEqual(userData.UserTags))
            {
                userData.UserTags = list;
                shouldSave = true;
            }
        }

        if (shouldSave)
        {
            userData.LastUpdated = lastUpdatedAt ?? DateTime.Now;
            videoUserDataRepository.Save(userData);

            logger.LogDebug("Got update for {VideoID} with reason {Reason}. (WatchedStatusChanged={WatchedStatusChanged}, User={User})", video.LocalID, reason, watchedStatusChanged, user.LocalID);

            try
            {
                VideoUserDataSaved?.Invoke(this, new(reason, user, video, userData, importSource));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An error occurred while trying to send the VideoUserDataSaved event; {Message}", ex.Message);
            }
        }

        var toUpdateSeries = new Dictionary<int, AnimeSeries>();
        var videoReason = reason is VideoUserDataSaveReason.Import ? VideoUserDataSaveReason.None : reason;
        if (watchedStatusChanged)
        {
            if (!userDataUpdate.NoEpisodePropagation)
            {
                // now find all the episode records associated with this video file,
                // but we also need to check if there are any other files attached to this episode with a watched status
                var xrefs = video.CrossReferences;
                var episodeLastUpdated = DateTime.Now;
                if (userDataUpdate.LastPlayedAt.HasValue)
                {
                    foreach (var episodeXref in xrefs)
                    {
                        // get the episodes for this file, may be more than one (One Piece x Toriko)
                        if (episodeXref.ShokoEpisode is not { } episode)
                            continue;

                        // find the total watched percentage
                        // e.g. one file can have a % = 100
                        // or if 2 files make up one episode they will each have a % = 50
                        var epPercentWatched = 0;
                        foreach (var videoXref in episode.VideoCrossReferences)
                        {
                            if (videoXref.Video is not { } otherVideo)
                                continue;

                            var videoUser = videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, otherVideo.LocalID);
                            if (videoUser?.WatchedDate != null)
                                epPercentWatched += videoXref.Percentage <= 0 ? 100 : videoXref.Percentage;

                            if (epPercentWatched > 95)
                                break;
                        }

                        if (epPercentWatched <= 95)
                            continue;

                        if (updateStatsNow && episode.Series is AnimeSeries series)
                            toUpdateSeries.TryAdd(series.AnimeSeriesID, series);

                        await SaveEpisodeUserDataInternal(episode, user, new() { LastPlayedAt = userDataUpdate.LastPlayedAt, LastUpdatedAt = episodeLastUpdated, NoVideoPropagation = true }, importSource, videoReason, updateStatsNow: false);
                    }
                }
                else
                {
                    // if setting a file to unwatched only set the episode unwatched, if ALL the files are unwatched
                    foreach (var episodeXref in xrefs)
                    {
                        if (episodeXref.ShokoEpisode is not { } episode)
                            continue;

                        var epPercentWatched = 0;
                        foreach (var videoXref in episode.VideoCrossReferences)
                        {
                            if (videoXref.Video is not { } otherVideo)
                                continue;

                            var videoUser = videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, otherVideo.LocalID);
                            if (videoUser?.WatchedDate != null)
                                epPercentWatched += videoXref.Percentage <= 0 ? 100 : videoXref.Percentage;

                            if (epPercentWatched > 95)
                                break;
                        }

                        if (epPercentWatched > 95)
                            continue;

                        if (updateStatsNow && episode.Series is AnimeSeries series)
                            toUpdateSeries.TryAdd(series.AnimeSeriesID, series);

                        await SaveEpisodeUserDataInternal(episode, user, new() { LastPlayedAt = null, LastUpdatedAt = episodeLastUpdated, NoVideoPropagation = true }, importSource, videoReason, updateStatsNow: false);
                    }
                }
            }

            var settings = settingsProvider.GetSettings();
            var syncAnidb = user.IsAnidbUser &&
                !(reason is VideoUserDataSaveReason.Import && importSource is "AniDB") &&
                ((userDataUpdate.LastPlayedAt.HasValue && settings.AniDb.MyList.SetWatched) || (!userDataUpdate.LastPlayedAt.HasValue && settings.AniDb.MyList.SetUnwatched));
            if (syncAnidb)
            {
                _mylistService ??= serviceProvider.GetRequiredService<IMylistService>();
                await _mylistService.ScheduleUpdateVideo(video, new()
                {
                    IsViewed = userDataUpdate.LastPlayedAt.HasValue,
                    ViewedAt = userDataUpdate.LastPlayedAt?.ToUniversalTime(),
                }, updateSeriesStats: false);
            }
        }

        // A save without a watched change (progress, stream picks) never recomputes
        // the series stats, so bump the series' last video update by hand, or the
        // dashboard never lists the series until something is marked watched.
        if (shouldSave && updateStatsNow && !watchedStatusChanged)
        {
            var touchedSeries = video.CrossReferences
                .Select(xref => xref.ShokoEpisode?.Series as AnimeSeries)
                .WhereNotNull()
                .DistinctBy(series => series.AnimeSeriesID);
            foreach (var series in touchedSeries)
                TouchLastVideoUpdate(series, user, userData.LastUpdated, videoReason);
        }

        // We run these events _after_ invoking the above event(s) so the series event(s) are fired after the episode and video event(s).
        if (updateStatsNow && toUpdateSeries.Count > 0)
        {
            foreach (var series in toUpdateSeries.Values)
                UpdateSeriesWatchedStats(series, user, videoReason);
            var groups = toUpdateSeries.Values
                .SelectMany(a => a.AllGroupsAbove)
                .WhereNotNull()
                .DistinctBy(a => a.AnimeGroupID);
            foreach (var group in groups)
                UpdateGroupWatchedStats(group, user);
        }

        return new(userData, completionApplied);
    }

    /// <summary>
    ///   Treats a position at or past the completion threshold of the
    ///   runtime as finished, when the update or the reason asks for it: the
    ///   position is cleared and, unless nothing played since the video was
    ///   last finished, the video is marked watched.
    /// </summary>
    /// <param name="userData">The stored user data.</param>
    /// <param name="userDataUpdate">The update, rewritten in place.</param>
    /// <param name="duration">The video's runtime, if known.</param>
    /// <param name="reason">The reason for the save.</param>
    /// <param name="thresholdPercent">The share of the runtime, in percent, from which a position counts as finished.</param>
    /// <returns><c>true</c> if the position was treated as finished.</returns>
    private static bool ApplyCompletionRule(
        VideoLocal_User userData,
        VideoUserDataUpdate userDataUpdate,
        TimeSpan? duration,
        VideoUserDataSaveReason reason,
        int thresholdPercent
    )
    {
        var apply = userDataUpdate.ApplyCompletionThreshold ?? reason is
            VideoUserDataSaveReason.None or
            VideoUserDataSaveReason.UserInteraction or
            VideoUserDataSaveReason.PlaybackEnd;
        if (!apply || userDataUpdate.ProgressPosition is not { } position || duration is not { } runtime || runtime <= TimeSpan.Zero)
            return false;
        if (position.TotalMilliseconds * 100 < runtime.TotalMilliseconds * thresholdPercent)
            return false;

        // A playthrough finishes once. Saving past the threshold again with no
        // progress stored since must not count, sync or raise a new watch.
        if (!userData.WatchedDate.HasValue || userData.ProgressPosition.HasValue)
            userDataUpdate.LastPlayedAt ??= DateTime.Now;
        userDataUpdate.ProgressPosition = null;
        return true;
    }

    /// <summary>
    ///   The outcome of a video user data save.
    /// </summary>
    /// <param name="UserData">The saved user data.</param>
    /// <param name="CompletionApplied">
    ///   Whether the completion rule treated the position as finished.
    /// </param>
    internal sealed record VideoUserDataSaveResult(IVideoUserData UserData, bool CompletionApplied);

    #endregion

    #region Episode User Data

    private readonly Lock _episodeUserDataLock = new();

    public event EventHandler<EpisodeUserDataSavedEventArgs>? EpisodeUserDataSaved;

    public IEpisodeUserData GetEpisodeUserData(IShokoEpisode episode, IUser user)
    {
        ArgumentNullException.ThrowIfNull(episode);
        if (episode.LocalID is <= 0)
            throw new ArgumentException("episode.LocalID must be greater than 0.", nameof(episode));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));

        if (episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID) is { } userData)
            return userData;

        // Only allow creating one user data at a time through the service method.
        lock (_episodeUserDataLock)
        {
            userData = episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID);
            if (userData is not null)
                return userData;

            userData = new() { UserID = user.LocalID, AnimeEpisodeID = episode.LocalID, AnimeSeriesID = episode.ShokoSeriesID };
            episodeUserDataRepository.Save(userData);
        }

        return userData;
    }

    public IEnumerable<IEpisodeUserData> GetEpisodeUserDataForUser(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        return episodeUserDataRepository.GetByUserID(user.LocalID);
    }

    public IReadOnlyList<IEpisodeUserData> GetEpisodeUserDataForEpisode(IShokoEpisode episode)
    {
        ArgumentNullException.ThrowIfNull(episode);
        if (episode.LocalID is <= 0)
            throw new ArgumentException("episode.LocalID must be greater than 0.", nameof(episode));
        return episodeUserDataRepository.GetByEpisodeID(episode.LocalID);
    }

    public Task<IEpisodeUserData> RateEpisode(IShokoEpisode episode, IUser user, double? userRating)
    {
        ArgumentNullException.ThrowIfNull(episode);
        if (episode.LocalID is <= 0)
            throw new ArgumentException("episode.LocalID must be greater than 0.", nameof(episode));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        if (userRating is -1)
            userRating = null;
        if (userRating.HasValue)
        {
            userRating = Math.Round(userRating.Value, 1, MidpointRounding.AwayFromZero);
            if (userRating < 1 || userRating > 10)
                throw new ArgumentOutOfRangeException(nameof(userRating), "User rating must be between 1 and 10, or -1 or null for no rating.");
        }
        return SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserRating = userRating });
    }

    public Task<IEpisodeUserData> UnrateEpisode(IShokoEpisode episode, IUser user)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserRating = null });

    public Task<IEpisodeUserData> ToggleEpisodeAsFavorite(IShokoEpisode episode, IUser user)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { IsFavorite = !(episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID)?.IsFavorite ?? false) });

    public Task<IEpisodeUserData> SetEpisodeAsFavorite(IShokoEpisode episode, IUser user, bool value)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { IsFavorite = value });

    public Task<IVideoUserData> AddUserTagsForVideo(IVideo video, IUser user, params string[] tags)
        => SaveVideoUserData(video, user, new VideoUserDataUpdate { UserTags = (videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, video.LocalID)?.UserTags ?? []).Union(tags) });

    public Task<IVideoUserData> AddUserTagsForVideo(IVideo video, IUser user, IEnumerable<string>? tags)
        => SaveVideoUserData(video, user, new VideoUserDataUpdate { UserTags = (videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, video.LocalID)?.UserTags ?? []).Union(tags ?? []) });

    public Task<IVideoUserData> RemoveUserTagsForVideo(IVideo video, IUser user, params string[] tags)
        => SaveVideoUserData(video, user, new VideoUserDataUpdate { UserTags = (videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, video.LocalID)?.UserTags ?? []).Except(tags) });

    public Task<IVideoUserData> RemoveUserTagsForVideo(IVideo video, IUser user, IEnumerable<string>? tags)
        => SaveVideoUserData(video, user, new VideoUserDataUpdate { UserTags = (videoUserDataRepository.GetByUserAndVideoLocalID(user.LocalID, video.LocalID)?.UserTags ?? []).Except(tags ?? []) });

    public Task<IVideoUserData> SetUserTagsForVideo(IVideo video, IUser user, IEnumerable<string>? tags)
        => SaveVideoUserData(video, user, new VideoUserDataUpdate { UserTags = tags });

    public Task<IEpisodeUserData> AddUserTagsForEpisode(IShokoEpisode episode, IUser user, params string[] tags)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserTags = (episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID)?.UserTags ?? []).Union(tags) });

    public Task<IEpisodeUserData> AddUserTagsForEpisode(IShokoEpisode episode, IUser user, IEnumerable<string>? tags)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserTags = (episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID)?.UserTags ?? []).Union(tags ?? []) });

    public Task<IEpisodeUserData> RemoveUserTagsForEpisode(IShokoEpisode episode, IUser user, params string[] tags)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserTags = (episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID)?.UserTags ?? []).Except(tags) });

    public Task<IEpisodeUserData> RemoveUserTagsForEpisode(IShokoEpisode episode, IUser user, IEnumerable<string>? tags)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserTags = (episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID)?.UserTags ?? []).Except(tags ?? []) });

    public Task<IEpisodeUserData> SetUserTagsForEpisode(IShokoEpisode episode, IUser user, IEnumerable<string>? tags)
        => SaveEpisodeUserDataInternal(episode, user, new EpisodeUserDataUpdate { UserTags = tags });

    public Task<IEpisodeUserData> SetEpisodeWatchedStatus(IShokoEpisode episode, IUser user, bool watched = true, DateTime? watchedAt = null, VideoUserDataSaveReason reason = VideoUserDataSaveReason.None, bool noVideoPropagation = false, bool updateStatsNow = true)
        => SaveEpisodeUserDataInternal(episode, user, new() { LastPlayedAt = watched ? watchedAt ?? DateTime.Now : null, NoVideoPropagation = noVideoPropagation }, updateStatsNow: updateStatsNow);

    public Task<IEpisodeUserData> SaveEpisodeUserData(IShokoEpisode episode, IUser user, EpisodeUserDataUpdate userDataUpdate, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None, bool updateStatsNow = true)
        => SaveEpisodeUserDataInternal(episode, user, userDataUpdate, null, videoReason, updateStatsNow);

    public Task<IEpisodeUserData> ImportEpisodeUserData(IShokoEpisode episode, IUser user, EpisodeUserDataUpdate userDataUpdate, string importSource, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None, bool updateStatsNow = true)
        => SaveEpisodeUserDataInternal(episode, user, userDataUpdate, importSource, videoReason, updateStatsNow);

    private async Task<IEpisodeUserData> SaveEpisodeUserDataInternal(IShokoEpisode episode, IUser user, EpisodeUserDataUpdate userDataUpdate, string? importSource = null, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None, bool updateStatsNow = true)
    {
        ArgumentNullException.ThrowIfNull(episode);
        ArgumentNullException.ThrowIfNull(user);

        var reason = string.IsNullOrEmpty(importSource)
            ? EpisodeUserDataSaveReason.None
            : EpisodeUserDataSaveReason.Import;
        var userData = episodeUserDataRepository.GetByUserAndEpisodeID(user.LocalID, episode.LocalID)
            ?? new() { UserID = user.LocalID, AnimeEpisodeID = episode.LocalID, AnimeSeriesID = episode.ShokoSeriesID };
        // WatchedDate stores local time, but a caller can hand us UTC — the MyList
        // sync reads AniDB, which is UTC throughout. Read as local for both the
        // compare and the store, or an equal date in the other kind reads as a
        // change every time. Kept local to the method; the caller's update is
        // theirs, and assigning back would also flip HasLastPlayedAt. The same
        // goes for LastUpdated.
        var lastPlayedAt = userDataUpdate.LastPlayedAt.ToLocalColumn();
        var lastUpdatedAt = userDataUpdate.LastUpdatedAt.ToLocalColumn();

        var watchedStatusChanged = userDataUpdate.HasLastPlayedAt && (
            lastPlayedAt.HasValue
                ? !userData.WatchedDate.HasValue || !userData.WatchedDate.Value.Equals(lastPlayedAt.Value)
                : userData.WatchedDate.HasValue
        );
        var shouldSave = userData.AnimeEpisode_UserID is 0 ||
            watchedStatusChanged ||
            (lastUpdatedAt.HasValue && !userData.LastUpdated.Equals(lastUpdatedAt.Value));
        if (watchedStatusChanged)
        {
            reason |= EpisodeUserDataSaveReason.LastPlayedAt;
            userData.WatchedDate = lastPlayedAt;
        }

        // Set the playback count if the update has it.
        if (userDataUpdate.PlaybackCount.HasValue)
        {
            // If set to a negative number, infer count from the last played date.
            if (userDataUpdate.PlaybackCount.Value < 0)
                userDataUpdate.PlaybackCount = userData.WatchedDate.HasValue ? 1 : 0;
            if (userDataUpdate.PlaybackCount.Value != userData.WatchedCount)
            {
                reason |= EpisodeUserDataSaveReason.PlaybackCount;
                userData.WatchedCount = userDataUpdate.PlaybackCount.Value;
                shouldSave = true;
            }
        }
        // Increment the playback count if the video was watched
        else if (watchedStatusChanged && userDataUpdate.LastPlayedAt.HasValue)
        {
            reason |= EpisodeUserDataSaveReason.PlaybackCount;
            userData.WatchedCount++;
        }

        if (userDataUpdate.IsFavorite.HasValue && userData.IsFavorite != userDataUpdate.IsFavorite)
        {
            userData.IsFavorite = userDataUpdate.IsFavorite.Value;
            reason |= EpisodeUserDataSaveReason.IsFavorite;
            shouldSave = true;
        }

        if (userDataUpdate.UserTags is not null)
        {
            var list = userDataUpdate.UserTags.Distinct().Order().ToList();
            if (!list.SequenceEqual(userData.UserTags))
            {
                userData.UserTags = list;
                reason |= EpisodeUserDataSaveReason.UserTags;
            }
        }

        if (userDataUpdate.HasSetUserRating)
        {
            if (!userDataUpdate.HasUserRating)
            {
                if (userData.HasUserRating)
                {
                    userData.UserRating = null;
                    shouldSave = true;
                    reason |= EpisodeUserDataSaveReason.UserRating;
                }
            }
            else if (!FloatingPoint.AreEqual(userData.UserRating, userDataUpdate.UserRating))
            {
                userData.UserRating = userDataUpdate.UserRating;
                shouldSave = true;
                reason |= EpisodeUserDataSaveReason.UserRating;
            }
        }

        if (shouldSave)
        {
            userData.LastUpdated = lastUpdatedAt ?? DateTime.Now;
            episodeUserDataRepository.Save(userData);

            if (user.IsAnidbUser && reason.HasFlag(EpisodeUserDataSaveReason.UserRating))
            {
                // Schedule the AniDB vote job
                await schedulerFactory.StartJob<VoteAniDBEpisodeJob>(c =>
                {
                    c.EpisodeID = episode.AnidbEpisodeID;
                    c.VoteValue = userData.UserRating ?? -1;
                });
            }

            SendEvent(episode, user, userData, reason, importSource, videoReason);
        }

        if (watchedStatusChanged)
        {
            // Propagate watch status to videos.
            if (!userDataUpdate.NoVideoPropagation)
            {
                foreach (var video in episode.Videos)
                {
                    await SetVideoWatchedStatus(
                        video,
                        user,
                        watched: userDataUpdate.LastPlayedAt.HasValue,
                        watchedAt: userDataUpdate.LastPlayedAt,
                        reason: videoReason,
                        noEpisodePropagation: true,
                        updateStatsNow: false
                    );
                }
            }
        }

        if (updateStatsNow && shouldSave)
        {
            var series = (AnimeSeries)episode.Series!;
            UpdateSeriesWatchedStats(series, user);
            var groups = series.AllGroupsAbove
                .WhereNotNull()
                .DistinctBy(a => a.AnimeGroupID);
            foreach (var group in groups)
                UpdateGroupWatchedStats(group, user);
        }

        return userData;
    }

    private void SendEvent(IShokoEpisode episode, IUser user, IEpisodeUserData userData, EpisodeUserDataSaveReason reason, string? importSource, VideoUserDataSaveReason videoReason)
    {
        Task.Run(() =>
        {
            var eventArgs = new EpisodeUserDataSavedEventArgs()
            {
                VideoReason = videoReason,
                Reason = reason,
                Episode = episode,
                User = user,
                UserData = userData,
                ImportSource = importSource,
            };
            try
            {
                EpisodeUserDataSaved?.Invoke(this, eventArgs);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An error occurred while trying to send the EpisodeUserDataSaved event; {Message}", ex.Message);
            }
        });
    }

    internal void CreateUserRecordsForNewEpisode(IShokoEpisode episode)
    {
        var videoUserDataList = episode
            .Videos
            .SelectMany(a => videoUserDataRepository.GetByVideoLocalID(a.LocalID))
            .ToList();
        if (videoUserDataList.Count <= 0)
            return;
        foreach (var groupBy in videoUserDataList.GroupBy(a => a.UserID))
        {
            var episodeUserData = episodeUserDataRepository.GetByUserAndEpisodeID(groupBy.Key, episode.LocalID);
            if (episodeUserData is not null)
                continue;

            // get the last watched file
            var userDataList = groupBy.ToList();
            var watchedAt = userDataList
                .Select(userData => userData.WatchedDate)
                .Where(a => a is not null)
                .OrderDescending()
                .FirstOrDefault();
            var watchedCount = userDataList.Count(userData => userData.WatchedCount > 0);
            // if we will create an empty record, don't
            if (watchedAt is null && watchedCount is 0)
                continue;

            episodeUserData = new()
            {
                UserID = groupBy.Key,
                AnimeEpisodeID = episode.LocalID,
                AnimeSeriesID = episode.ShokoSeriesID,
                WatchedDate = watchedAt,
                WatchedCount = watchedCount,
                LastUpdated = DateTime.Now,
            };
            episodeUserDataRepository.Save(episodeUserData);
        }
    }

    #endregion

    #region Series User Data

    private readonly Lock _seriesUserDataLock = new();

    public event EventHandler<SeriesUserDataSavedEventArgs>? SeriesUserDataSaved;

    public ISeriesUserData GetSeriesUserData(IShokoSeries series, IUser user)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.LocalID is <= 0)
            throw new ArgumentException("series.LocalID must be greater than 0.", nameof(series));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));

        if (seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID) is { } userData)
            return userData;

        // Only allow creating one user data at a time through the service method.
        lock (_seriesUserDataLock)
        {
            userData = seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID);
            if (userData is not null)
                return userData;

            userData = new() { UserID = user.LocalID, AnimeSeriesID = series.LocalID };
            seriesUserDataRepository.Save(userData);
        }

        return userData;
    }

    public IEnumerable<ISeriesUserData> GetSeriesUserDataForUser(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        return seriesUserDataRepository.GetByUserID(user.LocalID);
    }

    public IReadOnlyList<ISeriesUserData> GetSeriesUserDataForSeries(IShokoSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.LocalID is <= 0)
            throw new ArgumentException("series.LocalID must be greater than 0.", nameof(series));
        return seriesUserDataRepository.GetBySeriesID(series.LocalID);
    }

    public Task<ISeriesUserData> RateSeries(IShokoSeries series, IUser user, double? userRating, SeriesVoteType? voteType = null)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.LocalID is <= 0)
            throw new ArgumentException("series.LocalID must be greater than 0.", nameof(series));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        if (userRating is -1)
            userRating = null;
        if (userRating.HasValue)
        {
            userRating = Math.Round(userRating.Value, 1, MidpointRounding.AwayFromZero);
            if (userRating < 1 || userRating > 10)
                throw new ArgumentOutOfRangeException(nameof(userRating), "User rating must be between 1 and 10, or -1 or null for no rating.");
            voteType ??= series.AnidbAnime.EndDate is { } endDate && endDate < DateTime.Now
                ? SeriesVoteType.Permanent
                : SeriesVoteType.Temporary;
        }
        else if (voteType.HasValue)
        {
            voteType = null;
        }
        return SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserRating = userRating, UserRatingVoteType = voteType });
    }

    public Task<ISeriesUserData> UnrateSeries(IShokoSeries series, IUser user)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserRating = null });

    public Task<ISeriesUserData> ToggleSeriesAsFavorite(IShokoSeries series, IUser user)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { IsFavorite = !(seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)?.IsFavorite ?? false) });

    public Task<ISeriesUserData> SetSeriesAsFavorite(IShokoSeries series, IUser user, bool value)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { IsFavorite = value });

    public Task<ISeriesUserData> AddUserTagsForSeries(IShokoSeries series, IUser user, params string[] tags)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserTags = (seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)?.UserTags ?? []).Union(tags) });

    public Task<ISeriesUserData> AddUserTagsForSeries(IShokoSeries series, IUser user, IEnumerable<string>? tags)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserTags = (seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)?.UserTags ?? []).Union(tags ?? []) });

    public Task<ISeriesUserData> RemoveUserTagsForSeries(IShokoSeries series, IUser user, params string[] tags)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserTags = (seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)?.UserTags ?? []).Except(tags) });

    public Task<ISeriesUserData> RemoveUserTagsForSeries(IShokoSeries series, IUser user, IEnumerable<string>? tags)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserTags = (seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)?.UserTags ?? []).Except(tags ?? []) });

    public Task<ISeriesUserData> SetUserTagsForSeries(IShokoSeries series, IUser user, IEnumerable<string>? tags)
        => SaveSeriesUserDataInternal(series, user, new SeriesUserDataUpdate { UserTags = tags });

    public Task<ISeriesUserData> SaveSeriesUserData(IShokoSeries series, IUser user, SeriesUserDataUpdate userDataUpdate, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None)
        => SaveSeriesUserDataInternal(series, user, userDataUpdate);

    public Task<ISeriesUserData> ImportSeriesUserData(IShokoSeries series, IUser user, SeriesUserDataUpdate userDataUpdate, string importSource, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None)
        => SaveSeriesUserDataInternal(series, user, userDataUpdate, importSource);

    private async Task<ISeriesUserData> SaveSeriesUserDataInternal(IShokoSeries series, IUser user, SeriesUserDataUpdate userDataUpdate, string? importSource = null, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None)
    {
        var reason = string.IsNullOrEmpty(importSource)
            ? SeriesUserDataSaveReason.None
            : SeriesUserDataSaveReason.Import;
        ArgumentNullException.ThrowIfNull(series);
        if (series.LocalID is <= 0)
            throw new ArgumentException("series.LocalID must be greater than 0.", nameof(series));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));

        var userData = seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)
            ?? new() { AnimeSeriesID = series.LocalID, UserID = user.LocalID };
        var shouldSave = userData.AnimeSeries_UserID is 0;

        if (userDataUpdate.IsFavorite.HasValue && userData.IsFavorite != userDataUpdate.IsFavorite)
        {
            userData.IsFavorite = userDataUpdate.IsFavorite.Value;
            reason |= SeriesUserDataSaveReason.IsFavorite;
            shouldSave = true;
        }

        if (userDataUpdate.UserTags is not null)
        {
            var list = userDataUpdate.UserTags.Distinct().Order().ToList();
            if (!list.SequenceEqual(userData.UserTags))
            {
                userData.UserTags = list;
                reason |= SeriesUserDataSaveReason.UserTags;
            }
        }

        var providerVoteType = VoteType.AnimeTemporary;
        if (userDataUpdate.HasSetUserRating)
        {
            if (!userDataUpdate.HasUserRating)
            {
                if (userData.HasUserRating)
                {
                    providerVoteType = userData.UserRatingVoteType is SeriesVoteType.Permanent
                        ? VoteType.AnimePermanent
                        : VoteType.AnimeTemporary;
                    userData.UserRating = null;
                    userData.UserRatingVoteType = null;
                    shouldSave = true;
                    reason |= SeriesUserDataSaveReason.UserRating;
                }
            }
            else
            {
                providerVoteType = userDataUpdate.UserRatingVoteType is SeriesVoteType.Permanent
                    ? VoteType.AnimePermanent
                    : VoteType.AnimeTemporary;
                if (!FloatingPoint.AreEqual(userData.UserRating, userDataUpdate.UserRating) || userData.UserRatingVoteType != userDataUpdate.UserRatingVoteType)
                {
                    userData.UserRating = userDataUpdate.UserRating;
                    userData.UserRatingVoteType = userDataUpdate.UserRatingVoteType;
                    shouldSave = true;
                    reason |= SeriesUserDataSaveReason.UserRating;
                }
            }
        }

        if (shouldSave)
        {
            userData.LastUpdated = DateTime.Now;
            seriesUserDataRepository.Save(userData);

            if (user.IsAnidbUser && reason.HasFlag(SeriesUserDataSaveReason.UserRating))
            {
                // Schedule the AniDB vote job
                await schedulerFactory.StartJob<VoteAniDBAnimeJob>(c =>
                {
                    c.AnimeID = series.AnidbAnimeID;
                    c.VoteType = providerVoteType;
                    c.VoteValue = userData.UserRating ?? -1;
                });
            }

            SendEvent(series, user, userData, reason, importSource, videoReason);
        }

        return userData;
    }

    public void UpdateWatchedStats(IShokoSeries series, IUser? user = null)
    {
        ArgumentNullException.ThrowIfNull(series);

        if (user is null)
            UpdateSeriesWatchedStats(series, series.Episodes);
        else
            UpdateSeriesWatchedStats(series, user);

        IReadOnlyList<IUser> users = user is null ? userRepository.GetAll() : [user];
        foreach (var group in series.AllParentGroups)
        {
            foreach (var groupUser in users)
                UpdateGroupWatchedStats(group, groupUser);
        }
    }

    internal void UpdateSeriesWatchedStats(IShokoSeries series, IReadOnlyList<IShokoEpisode> episodes)
    {
        var videoLookup = series.VideoCrossReferences
            .Where(a => !string.IsNullOrEmpty(a?.ED2K)).Select(xref =>
                (xref.AnidbEpisodeID, VideoLocal: xref.Video!))
            .Where(a => a.VideoLocal is not null)
            .ToLookup(a => a.AnidbEpisodeID, b => b.VideoLocal);
        var videoUserDataLookup = videoLookup
            .SelectMany(xref => xref.SelectMany(a => videoUserDataRepository.GetByVideoLocalID(a.LocalID)).Select(a => (EpisodeID: xref.Key, VideoLocalUser: a)))
            .Where(a => a.VideoLocalUser is not null)
            .ToLookup(a => (a.EpisodeID, UserID: a.VideoLocalUser.UserID), b => b.VideoLocalUser);
        var episodeUserDataLookup = episodes.SelectMany(
                ep =>
                {
                    var users = episodeUserDataRepository.GetByEpisodeID(ep.LocalID);
                    return users.Select(a => (EpisodeID: ep.AnidbEpisodeID, AnimeEpisode_User: a));
                }
            )
            .Where(a => a.AnimeEpisode_User is not null)
            .ToLookup(a => (a.EpisodeID, UserID: a.AnimeEpisode_User.UserID), b => b.AnimeEpisode_User);
        var lockObj = new object();
        foreach (var user in userRepository.GetAll())
            UpdateWatchedStatsInternal(series, episodes, user, VideoUserDataSaveReason.None, videoLookup, videoUserDataLookup, episodeUserDataLookup, lockObj);
    }

    internal void UpdateSeriesWatchedStats(IShokoSeries series, IUser user, VideoUserDataSaveReason reason = VideoUserDataSaveReason.None)
    {
        var episodes = series.Episodes;
        var videoLookup = series.VideoCrossReferences
            .Where(a => !string.IsNullOrEmpty(a?.ED2K)).Select(xref =>
                (xref.AnidbEpisodeID, VideoLocal: xref.Video!))
            .Where(a => a.VideoLocal is not null)
            .ToLookup(a => a.AnidbEpisodeID, b => b.VideoLocal);
        var videoUserDataLookup = videoLookup
            .SelectMany(xref => xref.SelectMany(a => videoUserDataRepository.GetByVideoLocalID(a.LocalID)).Select(a => (EpisodeID: xref.Key, VideoLocalUser: a)))
            .Where(a => a.VideoLocalUser is not null)
            .ToLookup(a => (a.EpisodeID, UserID: a.VideoLocalUser.UserID), b => b.VideoLocalUser);
        var episodeUserDataLookup = episodes.SelectMany(
                ep =>
                {
                    var users = episodeUserDataRepository.GetByEpisodeID(ep.LocalID);
                    return users.Select(a => (EpisodeID: ep.AnidbEpisodeID, AnimeEpisode_User: a));
                }
            )
            .Where(a => a.AnimeEpisode_User is not null)
            .ToLookup(a => (a.EpisodeID, UserID: a.AnimeEpisode_User.UserID), b => b.AnimeEpisode_User);
        var lockObj = new object();
        UpdateWatchedStatsInternal(series, episodes, user, reason, videoLookup, videoUserDataLookup, episodeUserDataLookup, lockObj);
    }

    /// <summary>
    ///   Moves the series' last video update forward to
    ///   <paramref name="lastUpdated"/> without recomputing the watched stats,
    ///   creating the user data if the user never touched the series before.
    /// </summary>
    /// <param name="series">The series the video belongs to.</param>
    /// <param name="user">The user the video was saved for.</param>
    /// <param name="lastUpdated">When the video user data was saved.</param>
    /// <param name="videoReason">The reason the video user data was saved.</param>
    private void TouchLastVideoUpdate(AnimeSeries series, IUser user, DateTime lastUpdated, VideoUserDataSaveReason videoReason)
    {
        var userData = seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.AnimeSeriesID)
            ?? new() { UserID = user.LocalID, AnimeSeriesID = series.AnimeSeriesID, LastUpdated = DateTime.Now };
        if (userData.AnimeSeries_UserID is not 0 && userData.LastVideoUpdate is { } current && current >= lastUpdated)
            return;

        userData.LastVideoUpdate = lastUpdated;
        seriesUserDataRepository.Save(userData);

        SendEvent(series, user, userData, SeriesUserDataSaveReason.SeriesStats, videoReason: videoReason);
    }

    private void UpdateWatchedStatsInternal(
        IShokoSeries series,
        IReadOnlyList<IShokoEpisode> episodes,
        IUser user,
        VideoUserDataSaveReason videoReason,
        ILookup<int, IVideo> videoLookup,
        ILookup<(int EpisodeID, int UserID), VideoLocal_User> videoUserDataLookup,
        ILookup<(int EpisodeID, int UserID), AnimeEpisode_User> episodeUserDataLookup,
        object lockObj
    )
    {
        var unwatchedCount = 0;
        var hiddenUnwatchedCount = 0;
        var watchedCount = 0;
        var watchedEpisodeCount = 0;
        DateTime? lastVideoUpdate = null;
        DateTime? lastEpisodeUpdate = null;
        DateTime? watchedDate = null;
        var userData = seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, series.LocalID)
            ?? new() { UserID = user.LocalID, AnimeSeriesID = series.LocalID, LastUpdated = DateTime.Now };
        Parallel.ForEach(episodes, new() { MaxDegreeOfParallelism = 4 }, ep =>
            {
                if (ep.Type is not (EpisodeType.Episode or EpisodeType.Special))
                    return;
                VideoLocal_User? videoUserData = null;
                DateTime? videoUpdated = null;
                if (videoLookup.Contains(ep.AnidbEpisodeID) && videoUserDataLookup.Contains((ep.AnidbEpisodeID, user.LocalID)))
                {
                    videoUserData = videoUserDataLookup[(ep.AnidbEpisodeID, user.LocalID)]
                        .OrderByDescending(a => a.WatchedDate.HasValue)
                        .ThenByDescending(a => a.LastUpdated)
                        .FirstOrDefault();
                    videoUpdated = videoUserDataLookup[(ep.AnidbEpisodeID, user.LocalID)]
                        .OrderByDescending(a => a.LastUpdated)
                        .FirstOrDefault()?.LastUpdated;
                }
                var episodeUserData = episodeUserDataLookup.Contains((ep.AnidbEpisodeID, user.LocalID))
                    ? episodeUserDataLookup[(ep.AnidbEpisodeID, user.LocalID)].First()
                    : null;
                lock (lockObj)
                {
                    if (videoUpdated.HasValue && (lastVideoUpdate is null || videoUpdated.Value > lastVideoUpdate.Value))
                        lastVideoUpdate = videoUpdated;
                    if (episodeUserData is not null && (!lastEpisodeUpdate.HasValue || episodeUserData.LastUpdated > lastEpisodeUpdate))
                        lastEpisodeUpdate = episodeUserData.LastUpdated;
                    if (videoUserData?.WatchedDate is null && episodeUserData?.WatchedDate is null)
                    {
                        if (!videoLookup.Contains(ep.AnidbEpisodeID))
                            return;
                        if (ep.IsHidden)
                            Interlocked.Increment(ref hiddenUnwatchedCount);
                        else
                            Interlocked.Increment(ref unwatchedCount);
                        return;
                    }
                    if (videoUserData is not null && (watchedDate is null || (videoUserData.WatchedDate is not null && videoUserData.WatchedDate.Value > watchedDate.Value)))
                        watchedDate = videoUserData.WatchedDate;
                    if (episodeUserData is not null && (watchedDate is null || (episodeUserData.WatchedDate is not null && episodeUserData.WatchedDate.Value > watchedDate.Value)))
                        watchedDate = episodeUserData.WatchedDate;
                }

                Interlocked.Increment(ref watchedEpisodeCount);
                Interlocked.Add(ref watchedCount, episodeUserData?.WatchedCount ?? videoUserData?.WatchedCount ?? 0);
            });

        if (
            userData.AnimeSeries_UserID is 0 ||
            userData.UnwatchedEpisodeCount != unwatchedCount ||
            userData.HiddenUnwatchedEpisodeCount != hiddenUnwatchedCount ||
            userData.WatchedEpisodeCount != watchedEpisodeCount ||
            userData.WatchedCount != watchedCount ||
            userData.WatchedDate != watchedDate ||
            userData.LastEpisodeUpdate != lastEpisodeUpdate ||
            userData.LastVideoUpdate != lastVideoUpdate
        )
        {
            userData.UnwatchedEpisodeCount = unwatchedCount;
            userData.HiddenUnwatchedEpisodeCount = hiddenUnwatchedCount;
            userData.WatchedEpisodeCount = watchedEpisodeCount;
            userData.WatchedCount = watchedCount;
            userData.WatchedDate = watchedDate;
            userData.LastEpisodeUpdate = lastEpisodeUpdate;
            userData.LastVideoUpdate = lastVideoUpdate;
            seriesUserDataRepository.Save(userData);

            SendEvent(series, user, userData, SeriesUserDataSaveReason.SeriesStats, videoReason: videoReason);
        }
    }

    private void SendEvent(IShokoSeries series, IUser user, ISeriesUserData userData, SeriesUserDataSaveReason reason, string? importSource = null, VideoUserDataSaveReason videoReason = VideoUserDataSaveReason.None)
    {
        Task.Run(() =>
        {
            var eventArgs = new SeriesUserDataSavedEventArgs()
            {
                VideoReason = videoReason,
                Reason = reason,
                Series = series,
                User = user,
                UserData = userData,
                ImportSource = importSource,
            };
            try
            {
                SeriesUserDataSaved?.Invoke(this, eventArgs);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An error occurred while trying to send the SeriesUserDataSaved event; {Message}", ex.Message);
            }
        });
    }

    #endregion

    #region Next-up

    public ActiveEpisode? GetActiveEpisode(IShokoSeries series, IUser user, bool includeSpecials = true, bool includeOthers = false)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(user);

        var (episode, video, videoUserData) = seriesService.Value.GetActiveEpisode((AnimeSeries)series, user.LocalID, includeSpecials, includeOthers);
        return episode is not null && video is not null && videoUserData is not null
            ? new() { Episode = episode, Video = video, VideoUserData = videoUserData }
            : null;
    }

    public NextUpEpisode? GetNextUpEpisode(IShokoSeries series, IUser user, NextUpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(user);

        var (episode, video) = seriesService.Value.GetNextUpEpisode((AnimeSeries)series, user.LocalID, ToQueryOptions(options));
        return episode is not null ? new() { Episode = episode, Video = video } : null;
    }

    public IReadOnlyList<IShokoEpisode> GetNextUpEpisodes(IShokoSeries series, IUser user, NextUpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(user);

        return seriesService.Value.GetNextUpEpisodes((AnimeSeries)series, user.LocalID, ToQueryOptions(options));
    }

    private static AnimeSeriesService.NextUpQuerySingleOptions ToQueryOptions(NextUpOptions? options)
    {
        options ??= new();
        return new()
        {
            IncludeCurrentlyWatching = options.IncludeCurrentlyWatching,
            IncludeMissing = options.IncludeMissing,
            IncludeUnaired = options.IncludeUnaired,
            IncludeRewatching = options.IncludeRewatching,
            IncludeSpecials = options.IncludeSpecials,
            IncludeOthers = options.IncludeOthers,
            DisableFirstEpisode = options.ExcludeFirstEpisode,
        };
    }

    #endregion

    #region Group User Data

    private readonly Lock _groupUserDataLock = new();

    public event EventHandler<GroupUserDataSavedEventArgs>? GroupUserDataSaved;

    public IGroupUserData GetGroupUserData(IShokoGroup group, IUser user)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.LocalID is <= 0)
            throw new ArgumentException("group.LocalID must be greater than 0.", nameof(group));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));

        if (groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID) is { } userData)
            return userData;

        // Only allow creating one user data at a time through the service method.
        lock (_groupUserDataLock)
        {
            userData = groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID);
            if (userData is not null)
                return userData;

            userData = new() { UserID = user.LocalID, AnimeGroupID = group.LocalID };
            groupUserDataRepository.Save(userData);
        }

        return userData;
    }

    public IEnumerable<IGroupUserData> GetGroupUserDataForUser(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));
        return groupUserDataRepository.GetByUserID(user.LocalID);
    }

    public IReadOnlyList<IGroupUserData> GetGroupUserDataForGroup(IShokoGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.LocalID is <= 0)
            throw new ArgumentException("group.LocalID must be greater than 0.", nameof(group));
        return groupUserDataRepository.GetByGroupID(group.LocalID);
    }

    public Task<IGroupUserData> AddUserTagsForGroup(IShokoGroup group, IUser user, params string[] tags)
        => SaveGroupUserDataInternal(group, user, new GroupUserDataUpdate { UserTags = (groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID)?.UserTags ?? []).Union(tags) });

    public Task<IGroupUserData> AddUserTagsForGroup(IShokoGroup group, IUser user, IEnumerable<string>? tags)
        => SaveGroupUserDataInternal(group, user, new GroupUserDataUpdate { UserTags = (groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID)?.UserTags ?? []).Union(tags ?? []) });

    public Task<IGroupUserData> RemoveUserTagsForGroup(IShokoGroup group, IUser user, params string[] tags)
        => SaveGroupUserDataInternal(group, user, new GroupUserDataUpdate { UserTags = (groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID)?.UserTags ?? []).Except(tags) });

    public Task<IGroupUserData> RemoveUserTagsForGroup(IShokoGroup group, IUser user, IEnumerable<string>? tags)
        => SaveGroupUserDataInternal(group, user, new GroupUserDataUpdate { UserTags = (groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID)?.UserTags ?? []).Except(tags ?? []) });

    public Task<IGroupUserData> SetUserTagsForGroup(IShokoGroup group, IUser user, IEnumerable<string>? tags)
        => SaveGroupUserDataInternal(group, user, new GroupUserDataUpdate { UserTags = tags });

    public Task<IGroupUserData> SaveGroupUserData(IShokoGroup group, IUser user, GroupUserDataUpdate userDataUpdate)
        => SaveGroupUserDataInternal(group, user, userDataUpdate);

    public Task<IGroupUserData> ImportGroupUserData(IShokoGroup group, IUser user, GroupUserDataUpdate userDataUpdate, string importSource)
        => SaveGroupUserDataInternal(group, user, userDataUpdate, importSource);

    private async Task<IGroupUserData> SaveGroupUserDataInternal(IShokoGroup group, IUser user, GroupUserDataUpdate userDataUpdate, string? importSource = null)
    {
        var reason = string.IsNullOrEmpty(importSource)
            ? GroupUserDataSaveReason.None
            : GroupUserDataSaveReason.Import;
        ArgumentNullException.ThrowIfNull(group);
        if (group.LocalID is <= 0)
            throw new ArgumentException("group.LocalID must be greater than 0.", nameof(group));
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0)
            throw new ArgumentException("user.LocalID must be greater than 0.", nameof(user));

        AnimeGroup_User userData;
        bool shouldSave;
        lock (groupUserDataRepository.GetWriteLock(user.LocalID, group.LocalID))
        {
            userData = groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID)
                ?? new() { AnimeGroupID = group.LocalID, UserID = user.LocalID };
            shouldSave = userData.AnimeGroup_UserID is 0;

            if (userDataUpdate.UserTags is not null)
            {
                var list = userDataUpdate.UserTags.Distinct().Order().ToList();
                if (!list.SequenceEqual(userData.UserTags))
                {
                    userData.UserTags = list;
                    reason |= GroupUserDataSaveReason.UserTags;
                    shouldSave = true;
                }
            }

            if (shouldSave)
            {
                userData.LastUpdated = DateTime.Now;
                groupUserDataRepository.Save(userData);
            }
        }

        if (shouldSave)
            SendEvent(group, user, userData, reason, importSource);

        return userData;
    }

    public void UpdateWatchedStats(IShokoGroup group, IUser? user = null)
    {
        ArgumentNullException.ThrowIfNull(group);

        foreach (var series in group.AllSeries)
        {
            if (user is null)
                UpdateSeriesWatchedStats(series, series.Episodes);
            else
                UpdateSeriesWatchedStats(series, user);
        }

        IReadOnlyList<IUser> users = user is null ? userRepository.GetAll() : [user];
        foreach (var subGroup in group.AllGroups.Append(group).Concat(group.AllParentGroups).DistinctBy(g => g.LocalID))
        {
            foreach (var groupUser in users)
                UpdateGroupWatchedStats(subGroup, groupUser);
        }
    }

    internal void UpdateGroupWatchedStats(
        IShokoGroup group,
        IUser user,
        IReadOnlyList<IShokoSeries>? allSeries = null,
        Action<AnimeGroup_User, bool, bool>? newAnimeGroupUsers = null
    )
    {
        // Held until the row is saved, so two stats updates of one group that
        // both find no row never both add one.
        lock (groupUserDataRepository.GetWriteLock(user.LocalID, group.LocalID))
        {
            var userData = groupUserDataRepository.GetByUserAndGroupID(user.LocalID, group.LocalID)
                ?? new() { UserID = user.LocalID, AnimeGroupID = group.LocalID };
            var isNew = userData.AnimeGroup_UserID is 0;

            // Reset stats
            var watchedCount = 0;
            var unwatchedEpisodeCount = 0;
            var watchedEpisodeCount = 0;
            var watchedDate = (DateTime?)null;

            foreach (var serUserRecord in (allSeries ?? group.AllSeries).Select(ser => seriesUserDataRepository.GetByUserAndSeriesID(user.LocalID, ser.LocalID)).WhereNotNull())
            {
                watchedCount += serUserRecord.WatchedCount;
                unwatchedEpisodeCount += serUserRecord.UnwatchedEpisodeCount;
                watchedEpisodeCount += serUserRecord.WatchedEpisodeCount;
                if (serUserRecord.WatchedDate != null
                    && (watchedDate is null || serUserRecord.WatchedDate > watchedDate))
                {
                    watchedDate = serUserRecord.WatchedDate;
                }
            }

            var isUpdated = (
                isNew ||
                userData.WatchedCount != watchedCount ||
                userData.UnwatchedEpisodeCount != unwatchedEpisodeCount ||
                userData.WatchedEpisodeCount != watchedEpisodeCount ||
                userData.WatchedDate != watchedDate
            );

            if (isUpdated)
            {
                userData.WatchedCount = watchedCount;
                userData.UnwatchedEpisodeCount = unwatchedEpisodeCount;
                userData.WatchedEpisodeCount = watchedEpisodeCount;
                userData.WatchedDate = watchedDate;
            }

            if (newAnimeGroupUsers is null)
            {
                if (isUpdated)
                {
                    userData.LastUpdated = DateTime.Now;
                    groupUserDataRepository.Save(userData);
                    SendEvent(group, user, userData, GroupUserDataSaveReason.GroupStats);
                }
            }
            else
            {
                newAnimeGroupUsers(userData, isNew, isUpdated);
            }
        }
    }

    private void SendEvent(IShokoGroup group, IUser user, IGroupUserData userData, GroupUserDataSaveReason reason, string? importSource = null)
    {
        Task.Run(() =>
        {
            var eventArgs = new GroupUserDataSavedEventArgs()
            {
                Reason = reason,
                Group = group,
                User = user,
                UserData = userData,
                ImportSource = importSource,
            };
            try
            {
                GroupUserDataSaved?.Invoke(this, eventArgs);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An error occurred while trying to send the GroupUserDataSaved event; {Message}", ex.Message);
            }
        });
    }

    #endregion
}
