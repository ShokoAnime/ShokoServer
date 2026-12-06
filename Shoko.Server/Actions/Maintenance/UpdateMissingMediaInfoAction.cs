using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Scheduling;
using Shoko.Server.Scheduling.Jobs.Shoko;

namespace Shoko.Server.Actions;

/// <summary>
///   Read the media info of the files without it, or with media info read by an
///   older version than <see cref="VideoLocal.MEDIA_VERSION"/>. Runs at
///   start-up by default.
/// </summary>
/// <remarks>
///   A run queues a media info job per such file; the progress covers the
///   queuing, and the media info jobs run on their own.
/// </remarks>
/// <param name="scheduler">The queue.</param>
/// <param name="videoLocals">The videos.</param>
public sealed class UpdateMissingMediaInfoAction(IQueueScheduler scheduler, VideoLocalRepository videoLocals) : IScheduledAction
{
    public string Name => "Update Missing Media Info";

    public string? Description => "Read the media info of the files without it, or with media info from an older version.";

    public ActionCategory Category => ActionCategory.Maintenance;

    public IReadOnlyList<ActionTrigger> DefaultTriggers => [ActionTrigger.AtStartup];

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        var videos = videoLocals.GetAll().Where(video => video.MediaInfo is null || video.MediaVersion < VideoLocal.MEDIA_VERSION).ToList();
        var scheduled = 0;
        progress.Report(0);
        foreach (var video in videos)
        {
            token.ThrowIfCancellationRequested();
            await scheduler.EnqueueWithPriority<MediaInfoJob>(
                job => job.VideoLocalID = video.VideoLocalID,
                JobPriorities.ForFileSize(video.FileSize, isNew: false, prioritize: false),
                ct: token
            );
            progress.Report(100m * ++scheduled / videos.Count);
        }

        progress.Report(100);
    }
}
