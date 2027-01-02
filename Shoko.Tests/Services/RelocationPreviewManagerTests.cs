using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Services;

[Collection(nameof(RepoFactoryCollection))]
public class RelocationPreviewManagerTests
{
    private sealed class Harness : IDisposable
    {
        private readonly RepoFactoryScope _scope;

        private readonly Dictionary<int, VideoLocal_Place> _places;

        public ShokoManagedFolder Folder { get; } = new() { ID = 1, Name = "anime", Path = "/media/anime", IsDropSource = true };

        public Mock<IVideoService> VideoService { get; } = new();

        public Harness(params int[] videoIDs)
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

            foreach (var video in videos)
                VideoService.Setup(s => s.GetVideoByID(video.VideoLocalID)).Returns(video);
        }

        public RelocationPreviewManager CreateManager(Func<int, CancellationToken, RelocationResponse> evaluator)
            => new(
                VideoService.Object,
                (file, _, _, _, _, ct) => evaluator(file.VideoID, ct),
                NullLogger<RelocationPreviewManager>.Instance,
                video => _places.GetValueOrDefault(video.VideoLocalID)
            );

        public void Dispose() => _scope.Dispose();
    }

    private static RelocationPreset Preset() => new(Guid.NewGuid(), null);

    private static async Task<RelocationPreviewStatusSnapshot> WaitForCompletion(RelocationPreviewManager manager, Guid scanID)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var status = manager.GetStatus(scanID);
            if (status is not null && status.State is not RelocationPreviewState.Running)
                return status;

            await Task.Delay(10);
        }

        throw new TimeoutException($"Preview scan {scanID} did not finish in time.");
    }

    [Fact]
    public async Task StartScan_ChangesOnlyRecordsOnlyChangedAndFailed()
    {
        using var harness = new Harness(1, 2, 3);
        using var manager = harness.CreateManager((id, _) => id switch
        {
            1 => RelocationResponse.FromResult(harness.Folder, "Show/ep-1.mkv", moved: false, renamed: false),
            2 => RelocationResponse.FromResult(harness.Folder, "Show/Ep-2.mkv", moved: false, renamed: true),
            _ => RelocationResponse.FromError("boom"),
        });

        var initial = manager.StartScan([1, 2, 3], Preset(), true, true, true, changesOnly: true);
        var done = await WaitForCompletion(manager, initial.ScanID);

        Assert.Equal(RelocationPreviewState.Completed, done.State);
        Assert.Equal(3, done.CheckedCount);
        Assert.Equal(3, done.TotalCount);
        Assert.Equal(1, done.ChangedCount);
        Assert.Equal(1, done.ErrorCount);

        var results = manager.GetResults(initial.ScanID, page: 1, pageSize: 10);
        Assert.NotNull(results);
        Assert.Equal(2, results.Value.Total);
        Assert.Equal([2, 3], results.Value.Items.Select(i => i.FileID).ToArray());
    }

    [Fact]
    public async Task StartScan_ChangesOnlyFalseRecordsAllEntries()
    {
        using var harness = new Harness(1, 2);
        using var manager = harness.CreateManager((id, _) =>
            RelocationResponse.FromResult(harness.Folder, $"Show/ep-{id}.mkv", moved: false, renamed: false));

        var initial = manager.StartScan([1, 2], Preset(), true, true, true, changesOnly: false);
        var done = await WaitForCompletion(manager, initial.ScanID);

        Assert.Equal(0, done.ChangedCount);
        Assert.Equal(0, done.ErrorCount);

        var results = manager.GetResults(initial.ScanID, page: 1, pageSize: 0);
        Assert.NotNull(results);
        Assert.Equal(2, results.Value.Total);
        Assert.Equal([1, 2], results.Value.Items.Select(i => i.FileID).ToArray());
    }

    [Fact]
    public async Task StartScan_MissingFileRecordedAsError()
    {
        using var harness = new Harness();
        using var manager = harness.CreateManager((_, _) => throw new InvalidOperationException("should not run"));

        var initial = manager.StartScan([42], Preset(), true, true, true, changesOnly: true);
        var done = await WaitForCompletion(manager, initial.ScanID);

        Assert.Equal(RelocationPreviewState.Completed, done.State);
        Assert.Equal(1, done.ErrorCount);

        var results = manager.GetResults(initial.ScanID);
        Assert.NotNull(results);
        var entry = Assert.Single(results.Value.Items);
        Assert.Equal(42, entry.FileID);
        Assert.False(entry.IsSuccess);
        Assert.Contains("42", entry.ErrorMessage);
    }

    [Fact]
    public async Task StartScan_CopiesInputFileIDs()
    {
        using var harness = new Harness(1, 2);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        using var manager = harness.CreateManager((id, _) =>
        {
            if (id == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            return RelocationResponse.FromResult(harness.Folder, $"Show/Ep-{id}.mkv", renamed: true);
        });

        var ids = new List<int> { 1 };
        var initial = manager.StartScan(ids, Preset(), true, true, true);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        ids.Add(2);
        release.Set();

        var done = await WaitForCompletion(manager, initial.ScanID);
        Assert.Equal(1, done.TotalCount);
        Assert.Equal(1, done.CheckedCount);
    }

    [Fact]
    public async Task GetResults_PageOverflowReturnsEmpty()
    {
        using var harness = new Harness(1, 2);
        using var manager = harness.CreateManager((id, _) =>
            RelocationResponse.FromResult(harness.Folder, $"Show/Ep-{id}.mkv", renamed: true));

        var initial = manager.StartScan([1, 2], Preset(), true, true, true);
        await WaitForCompletion(manager, initial.ScanID);

        var results = manager.GetResults(initial.ScanID, page: int.MaxValue, pageSize: 1000);
        Assert.NotNull(results);
        Assert.Equal(2, results.Value.Total);
        Assert.Empty(results.Value.Items);
    }

    [Fact]
    public async Task CancelScan_ImmediatelyReturnsCancelledWithoutDuplicateEvent()
    {
        using var harness = new Harness(1, 2);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var events = new List<RelocationPreviewStatusSnapshot>();
        using var manager = harness.CreateManager((id, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return RelocationResponse.FromResult(harness.Folder, $"Show/Ep-{id}.mkv", renamed: true);
        });
        manager.StatusChanged += (_, s) =>
        {
            lock (events)
                events.Add(s);
        };

        var initial = manager.StartScan([1, 2], Preset(), true, true, true);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        var cancelled = manager.CancelScan(initial.ScanID);
        Assert.NotNull(cancelled);
        Assert.Equal(RelocationPreviewState.Cancelled, cancelled.State);
        Assert.NotNull(cancelled.EndedAt);

        release.Set();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        lock (events)
            Assert.Single(events, e => e.State is RelocationPreviewState.Cancelled);
    }

    [Fact]
    public async Task RemoveScan_WhileRunningKeepsTokenUsableAndSuppressesEvents()
    {
        using var harness = new Harness(1, 2);
        var entered = new ManualResetEventSlim();
        var observedCancel = new ManualResetEventSlim();
        var events = new List<RelocationPreviewStatusSnapshot>();
        Exception? tokenException = null;
        var loopDone = new ManualResetEventSlim();

        using var manager = harness.CreateManager((_, ct) =>
        {
            try
            {
                entered.Set();
                // WaitHandle throws ObjectDisposedException if the CTS was disposed out from under us.
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                    observedCancel.Set();
            }
            catch (Exception ex)
            {
                tokenException = ex;
            }
            finally
            {
                loopDone.Set();
            }

            return RelocationResponse.FromResult(harness.Folder, "Show/ep-1.mkv");
        });
        manager.StatusChanged += (_, s) =>
        {
            lock (events)
                events.Add(s);
        };

        var initial = manager.StartScan([1, 2], Preset(), true, true, true);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.True(manager.RemoveScan(initial.ScanID));
        Assert.Null(manager.GetStatus(initial.ScanID));
        Assert.True(loopDone.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Null(tokenException);
        Assert.True(observedCancel.IsSet);

        await Task.Delay(50, TestContext.Current.CancellationToken);
        lock (events)
            Assert.DoesNotContain(events, e => e.State is not RelocationPreviewState.Running);
    }
}
