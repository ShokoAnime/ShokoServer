using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Analytics;
using Shoko.Server.Databases.Health;
using Shoko.Server.Databases.Recovery;
using Xunit;

namespace Shoko.Tests.Databases.Health;

public sealed class DatabaseHealthMonitorTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "shoko-health-monitor-" + Guid.NewGuid().ToString("N"));

    public DatabaseHealthMonitorTests()
        => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task ReleasesThePoolsWhenTheRepairFinishesBeforeTheyAreHeld()
    {
        var health = new DatabaseHealth();
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gate = new object();
        var scheduler = new Mock<IQueueScheduler>();
        scheduler.Setup(queue => queue.GetState(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // The queue answers slower than the repair runs.
                await Task.Delay(200, TestContext.Current.CancellationToken);
                return new QueueState { PoolStatus = new[] { "A", "B", "C" }.ToDictionary(name => name, name => new PoolStatus { Name = name }) };
            });
        scheduler.Setup(queue => queue.HeldPools).Returns(() =>
        {
            lock (gate)
                return new HashSet<string>(held, StringComparer.OrdinalIgnoreCase);
        });
        scheduler.Setup(queue => queue.SetPoolHeld(It.IsAny<string>(), It.IsAny<bool>())).Returns((string pool, bool hold) =>
        {
            lock (gate)
                return hold ? held.Add(pool) : held.Remove(pool);
        });

        var monitor = new DatabaseHealthMonitor(
            NullLogger<DatabaseHealthMonitor>.Instance,
            scheduler.Object,
            Mock.Of<IServiceProvider>(),
            health,
            (_, _, _) => new SqliteIndexRepairResult(true, ["IX_Test"], null)
        );
        monitor.SetDatabase(Path.Combine(_folder, "test.db3"), null);
        await monitor.StartAsync(CancellationToken.None);

        health.Enter(11, "a test");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && (health.IsReadOnly || monitor.HeldPools.Count > 0 || scheduler.Invocations.Count(call => call.Method.Name == nameof(IQueueScheduler.SetPoolHeld)) < 6))
            await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.False(health.IsReadOnly);
        Assert.Empty(monitor.HeldPools);
        lock (gate)
            Assert.Empty(held);
        scheduler.Verify(queue => queue.SetPoolHeld(It.IsAny<string>(), true), Times.Exactly(3));
        scheduler.Verify(queue => queue.SetPoolHeld(It.IsAny<string>(), false), Times.Exactly(3));

        await monitor.StopAsync(CancellationToken.None);
    }
}
