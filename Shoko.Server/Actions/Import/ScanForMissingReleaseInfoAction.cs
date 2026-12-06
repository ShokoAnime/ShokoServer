using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.Release;
using Shoko.Server.Repositories.Cached;

namespace Shoko.Server.Actions;

/// <summary>
///   Search again for the releases whose source or languages are unknown: finds
///   the <see cref="StoredReleaseInfo"/> records missing key fields (unknown
///   source, missing audio or subtitle languages) and queues the provider's job
///   for each file again, on the backoff schedule of each provider's
///   <c>GetRescanDelay</c>.
/// </summary>
/// <param name="videoReleaseService">Queues the rescans.</param>
/// <param name="releaseInfoRepository">The stored releases.</param>
/// <param name="videoLocals">The videos.</param>
/// <param name="logger">Logs what was found and queued.</param>
public sealed class ScanForMissingReleaseInfoAction(
    IVideoReleaseService videoReleaseService,
    StoredReleaseInfoRepository releaseInfoRepository,
    VideoLocalRepository videoLocals,
    ILogger<ScanForMissingReleaseInfoAction> logger
) : IScheduledAction
{
    public string Name => "Scan For Missing Release Info";

    public string? Description => "Searches again for the releases of files whose source is unknown or whose audio or subtitle languages are missing, as often as each release provider allows.";

    public ActionCategory Category => ActionCategory.Import;

    public IReadOnlyList<ActionTrigger> DefaultTriggers => [ActionTrigger.Every(TimeSpan.FromHours(24))];

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        // A release without a hash or a file size names no file to rescan.
        var allReleases = releaseInfoRepository.GetAll()
            .Where(r => !r.PreventRescan && r.FileSize > 0 && !string.IsNullOrEmpty(r.ED2K))
            .ToList();

        logger.LogInformation("Evaluating {Count} releases for possible rescan.", allReleases.Count);

        var incompleteReleases = new List<StoredReleaseInfo>();

        // Evaluating the releases is the first half of the progress, queueing the rescans the second.
        progress.Report(0);
        var evaluated = 0;
        foreach (var release in allReleases)
        {
            token.ThrowIfCancellationRequested();
            progress.Report(50m * evaluated++ / allReleases.Count);
            var audioLangs = release.AudioLanguages;
            var subLangs = release.SubtitleLanguages;

            if (release.Source == ReleaseSource.Unknown || audioLangs is null || subLangs is null)
            {
                incompleteReleases.Add(release);
                continue;
            }

            if (audioLangs.Contains(TitleLanguage.Unknown) || subLangs.Contains(TitleLanguage.Unknown))
            {
                incompleteReleases.Add(release);
                continue;
            }

            // Flag for rescan if the file has more than 10 embedded streams of a type
            // but SRI recorded fewer than 10 languages for it — indicates truncated/stale data.
            if (audioLangs.Count >= 10 && subLangs.Count >= 10) continue;

            var video = videoLocals.GetByEd2kAndSize(release.ED2K, release.FileSize);
            var media = video?.MediaInfo;
            if (media is null) continue;

            if ((audioLangs.Count < 10 && media.AudioStreams.Count > 10) ||
                (subLangs.Count < 10 && media.TextStreams.Count(t => !t.External) > 10))
            {
                incompleteReleases.Add(release);
            }
        }

        logger.LogInformation("Found {Count} releases with missing info to evaluate for rescan.", incompleteReleases.Count);

        var queued = 0;
        var considered = 0;
        foreach (var release in incompleteReleases)
        {
            token.ThrowIfCancellationRequested();
            progress.Report(50m + 50m * considered++ / incompleteReleases.Count);
            if (videoLocals.GetByEd2kAndSize(release.ED2K, release.FileSize) is not { } video)
                continue;

            if (await videoReleaseService.TryScheduleRescanForVideo(video, release))
                queued++;
        }

        progress.Report(100);
        logger.LogInformation("Queued {Queued} provider rescan jobs for files with missing release info.", queued);
    }
}
