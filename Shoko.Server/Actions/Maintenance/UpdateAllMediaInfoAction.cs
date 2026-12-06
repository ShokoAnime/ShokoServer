using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Scheduling;
using Shoko.Server.Scheduling.Jobs.Shoko;

namespace Shoko.Server.Actions;

/// <summary>
///   Update media info for all files in the collection.
/// </summary>
/// <remarks>
///   A run queues a media info job per file; the progress covers the queuing,
///   and the media info jobs run on their own.
/// </remarks>
/// <param name="scheduler">The queue.</param>
/// <param name="videoLocals">The videos.</param>
public sealed class UpdateAllMediaInfoAction(IQueueScheduler scheduler, VideoLocalRepository videoLocals) : IScheduledAction
{
    public string Name => "Update All Media Info";

    public string? Description => "Re-read and update media info for all files in the collection.";

    public ActionCategory Category => ActionCategory.Maintenance;

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        var videos = videoLocals.GetAll();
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
