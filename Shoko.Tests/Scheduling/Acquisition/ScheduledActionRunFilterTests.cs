using Moq;
using Shoko.Abstractions.Core.Services;
using Shoko.QueueProcessor;
using Shoko.Server.Actions;
using Shoko.Server.Providers.AniDB.Interfaces;
using Shoko.Server.Scheduling.Acquisition.Filters;
using Shoko.Server.Scheduling.Jobs.Actions;
using Xunit;

namespace Shoko.Tests.Scheduling.Acquisition;

/// <summary>
/// Covers a filter holding back the runs of the scheduled actions marked for
/// it, by the action class each closed run job is for.
/// </summary>
public class ScheduledActionRunFilterTests
{
    [Fact]
    public void ABannedUdpApi_HoldsTheRunsOfTheActionsMarkedForIt_AndNoOthers()
    {
        var registry = new QueueJobTypeRegistry();
        registry.Add([typeof(ScheduledActionJob<GetUpdatedAnidbAnimeAction>), typeof(ScheduledActionJob<UpdateAllMediaInfoAction>)]);
        var udp = new Mock<IUDPConnectionHandler>();
        udp.SetupGet(handler => handler.IsAlive).Returns(true);
        udp.SetupGet(handler => handler.IsBanned).Returns(true);

        var filter = new AniDBUdpRateLimitedAcquisitionFilter(udp.Object, Mock.Of<ISystemService>(), registry);

        var excluded = filter.GetTypesToExclude();
        Assert.Contains(typeof(ScheduledActionJob<GetUpdatedAnidbAnimeAction>), excluded);
        Assert.DoesNotContain(typeof(ScheduledActionJob<UpdateAllMediaInfoAction>), excluded);
    }
}
