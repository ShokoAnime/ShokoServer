using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Actions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Actions;

/// <summary>
/// Covers the media info update of every file, which queues each file's job
/// itself, ranked by its size.
/// </summary>
public class UpdateAllMediaInfoActionTests
{
    #region Ranking

    [Fact]
    public async Task ARun_QueuesASmallFileAheadOfALargeOne()
    {
        var videos = CachedRepo.Build<VideoLocalRepository, int, VideoLocal>(
            video => video.VideoLocalID,
            new VideoLocal { VideoLocalID = 1, FileSize = 8L * 1024 * 1024 * 1024 },
            new VideoLocal { VideoLocalID = 2, FileSize = 100L * 1024 * 1024 }
        );
        var priorities = new Dictionary<int, int>();
        var scheduler = new Mock<IQueueScheduler>();
        scheduler
            .Setup(queue => queue.EnqueueWithPriority(
                It.IsAny<Action<MediaInfoJob>?>(),
                It.IsAny<int>(),
                It.IsAny<DateTimeOffset?>(),
                It.IsAny<CancellationToken>()
            ))
            .Callback<Action<MediaInfoJob>?, int, DateTimeOffset?, CancellationToken>((configure, priority, _, _) =>
            {
                var job = (MediaInfoJob)RuntimeHelpers.GetUninitializedObject(typeof(MediaInfoJob));
                configure?.Invoke(job);
                priorities[job.VideoLocalID] = priority;
            })
            .Returns(Task.CompletedTask);

        await new UpdateAllMediaInfoAction(scheduler.Object, videos).Execute(Mock.Of<IProgress<decimal>>(), CancellationToken.None);

        Assert.Equal(2, priorities.Count);
        Assert.True(priorities[2] > priorities[1]);
    }

    #endregion
}
