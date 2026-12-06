using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Server.Settings;

namespace Shoko.Server.Actions;

/// <summary>
///   Search again for the releases of files with no episode, and queue the anime files need.
/// </summary>
/// <remarks>
///   Only queues the release searches and the anime refreshes, which wait for
///   their providers on their own; the progress covers the queuing.
/// </remarks>
/// <param name="settingsProvider">The settings.</param>
/// <param name="videoReleaseService">Queues the release searches.</param>
/// <param name="videoLocals">The videos.</param>
/// <param name="storedReleaseInfoMatchAttempts">How often each file was searched for.</param>
/// <param name="actionService">Queues the anime the files need.</param>
public sealed class CheckAnidbFileUpdatesAction(
    ISettingsProvider settingsProvider,
    IVideoReleaseService videoReleaseService,
    VideoLocalRepository videoLocals,
    StoredReleaseInfo_MatchAttemptRepository storedReleaseInfoMatchAttempts,
    ActionService actionService
) : IScheduledAction
{
    public string Name => "Check AniDB File Updates";

    public string? Description => "Searches again for the releases of files with no episode, and queues the anime that files are linked to but that are missing.";

    public ActionCategory Category => ActionCategory.AniDB;

    public TimeSpan? MinimumInterval => TimeSpan.FromHours(6);

    public bool ScheduleCountsManualRuns => true;

    public IReadOnlyList<ActionTrigger> DefaultTriggers => [ActionTrigger.Every(TimeSpan.FromHours(24))];

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        var settings = settingsProvider.GetSettings();

        // Queuing the release searches, then fixing the files' anime.
        var stages = new StagedProgress(progress, 1, 1);
        stages.Report(0);
        if (videoReleaseService.AutoMatchEnabled)
        {
            var filesWithoutEpisode = videoLocals.GetVideosWithoutEpisode();
            var items = new ItemProgress(stages, filesWithoutEpisode.Count);
            foreach (var vl in filesWithoutEpisode)
            {
                token.ThrowIfCancellationRequested();
                var maxAttempts = settings.Import.MaxAutoScanAttemptsPerFile;
                if (maxAttempts is 0 || storedReleaseInfoMatchAttempts.GetByEd2kAndFileSize(vl.Hash, vl.FileSize).Count <= maxAttempts)
                    await videoReleaseService.ScheduleFindReleaseForVideo(vl);

                items.Increment();
            }
        }

        stages.NextStage();
        await actionService.ScheduleMissingMetadataForFiles(stages, token);
        stages.Complete();
    }
}
