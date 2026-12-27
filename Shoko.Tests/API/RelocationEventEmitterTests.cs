using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.API.SignalR.Aggregate;
using Shoko.Server.API.SignalR.Models;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Tests.Infrastructure;
using Xunit;
using static Shoko.Tests.Infrastructure.TestViewers;

namespace Shoko.Tests.API;

[Collection(nameof(RepoFactoryCollection))]
public class RelocationEventEmitterTests
{
    private sealed class Harness : IDisposable
    {
        private readonly RepoFactoryScope _scope;

        private readonly Dictionary<int, VideoLocal_Place> _places;

        public ShokoManagedFolder Folder { get; } = new() { ID = 1, Name = "anime", Path = "/media/anime", IsDropSource = true };

        public ConcurrentQueue<(string Method, RelocationPreviewStatusSignalRModel Model)> Sent { get; } = new();

        public RelocationPreviewManager PreviewManager { get; }

        public RelocationEventEmitter Emitter { get; }

        public Harness(Func<int, CancellationToken, RelocationResponse> evaluator, params int[] videoIDs)
        {
            var videos = videoIDs.Select(id => new VideoLocal { VideoLocalID = id, Hash = $"hash-{id}", FileSize = 100 }).ToArray();
            var places = videoIDs.Select(id => new VideoLocal_Place
            {
                ID = id,
                VideoID = id,
                ManagedFolderID = Folder.ID,
                RelativePath = $"Show/ep-{id}.mkv",
            }).ToArray();

            _places = places.ToDictionary(p => p.VideoID);

            _scope = new RepoFactoryScope()
                .With<VideoLocalRepository, int, VideoLocal>(v => v.VideoLocalID, videos)
                .With<ShokoManagedFolderRepository, int, ShokoManagedFolder>(f => f.ID, [Folder])
                .With<VideoLocal_PlaceRepository, int, VideoLocal_Place>(p => p.ID, places);

            var videoService = new Mock<IVideoService>();
            foreach (var video in videos)
                videoService.Setup(s => s.GetVideoByID(video.VideoLocalID)).Returns(video);

            PreviewManager = new RelocationPreviewManager(
                videoService.Object,
                (file, _, _, _, _, ct) => evaluator(file.VideoID, ct),
                NullLogger<RelocationPreviewManager>.Instance,
                video => _places.GetValueOrDefault(video.VideoLocalID)
            );

            var group = new Mock<IClientProxy>();
            group.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback((string method, object?[] args, CancellationToken _) =>
                {
                    if (args.Length > 0 && args[0] is RelocationPreviewStatusSignalRModel model)
                        Sent.Enqueue((method, model));
                })
                .Returns(Task.CompletedTask);
            var single = new Mock<ISingleClientProxy>();
            single.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback((string method, object?[] args, CancellationToken _) =>
                {
                    if (args.Length > 0 && args[0] is RelocationPreviewStatusSignalRModel model)
                        Sent.Enqueue((method, model));
                })
                .Returns(Task.CompletedTask);
            var clients = new Mock<IHubClients>();
            clients.Setup(c => c.Group(It.IsAny<string>())).Returns(group.Object);
            clients.Setup(c => c.Clients(It.IsAny<IReadOnlyList<string>>())).Returns(group.Object);
            clients.Setup(c => c.Client(It.IsAny<string>())).Returns(single.Object);
            var hub = new Mock<IHubContext<AggregateHub>>();
            hub.Setup(h => h.Clients).Returns(clients.Object);
            hub.Setup(h => h.Groups).Returns(Mock.Of<IGroupManager>());

            Emitter = new RelocationEventEmitter(
                hub.Object,
                Mock.Of<IRelocationPresetManager>(),
                PreviewManager,
                NullLogger<RelocationEventEmitter>.Instance
            );
        }

        public void Dispose()
        {
            Emitter.Dispose();
            PreviewManager.Dispose();
            _scope.Dispose();
        }
    }

    private static RelocationPreset Preset() => new(Guid.NewGuid(), null);

    [Fact]
    public async Task ConnectAsync_SendsLatestScanStatus()
    {
        Harness? harness = null;
        harness = new Harness((id, _) =>
            RelocationResponse.FromResult(harness!.Folder, $"Show/Ep-{id}.mkv", renamed: true), 1);

        using (harness)
        {
            var scan = harness.PreviewManager.StartScan([1], Preset(), true, true, true);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (harness.PreviewManager.GetStatus(scan.ScanID)?.State is RelocationPreviewState.Running && DateTime.UtcNow < deadline)
                await Task.Delay(10, TestContext.Current.CancellationToken);

            harness.Sent.Clear();
            Assert.True(await harness.Emitter.ConnectAsync("admin", Restricted(userID: 1, isAdmin: true)));

            var message = Assert.Single(harness.Sent, m => m.Method == "relocation:connected");
            Assert.Equal(scan.ScanID, message.Model.ScanID);
            Assert.Equal(RelocationPreviewState.Completed, message.Model.State);
        }
    }

    [Fact]
    public async Task ConcurrentScans_TerminalStateDoesNotDropOtherScansPendingUpdate()
    {
        var scanAEnteredSecond = new ManualResetEventSlim();
        var releaseScanASecond = new ManualResetEventSlim();
        var scanACount = 0;

        Harness? harness = null;
        harness = new Harness((id, _) =>
        {
            if (id == 1)
                return RelocationResponse.FromResult(harness!.Folder, "Show/Ep-1.mkv", renamed: true);

            if (id == 2 && Interlocked.Increment(ref scanACount) == 1)
            {
                scanAEnteredSecond.Set();
                releaseScanASecond.Wait(TimeSpan.FromSeconds(5));
            }

            return RelocationResponse.FromResult(harness!.Folder, $"Show/Ep-{id}.mkv", renamed: true);
        }, 1, 2, 3);

        using (harness)
        {
            // Scan A completes item 1 quickly (throttled trailing update) then blocks on item 2.
            var scanA = harness.PreviewManager.StartScan([1, 2], Preset(), true, true, true);
            Assert.True(scanAEnteredSecond.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            // Scan B starts and finishes immediately; must not clear Scan A's pending trailing update.
            var scanB = harness.PreviewManager.StartScan([3], Preset(), true, true, true);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (harness.PreviewManager.GetStatus(scanB.ScanID)?.State is RelocationPreviewState.Running && DateTime.UtcNow < deadline)
                await Task.Delay(10, TestContext.Current.CancellationToken);

            // Wait past the 250ms throttle window for Scan A's pending Running (CheckedCount == 1) push.
            deadline = DateTime.UtcNow.AddSeconds(2);
            while (!harness.Sent.Any(m => m.Method == "relocation:preview.changed" && m.Model.ScanID == scanA.ScanID && m.Model.State is RelocationPreviewState.Running && m.Model.CheckedCount == 1) && DateTime.UtcNow < deadline)
                await Task.Delay(15, TestContext.Current.CancellationToken);

            var gotPending = harness.Sent.Any(m =>
                m.Method == "relocation:preview.changed" &&
                m.Model.ScanID == scanA.ScanID &&
                m.Model.State is RelocationPreviewState.Running &&
                m.Model.CheckedCount == 1);

            releaseScanASecond.Set();
            Assert.True(gotPending);
        }
    }
}
