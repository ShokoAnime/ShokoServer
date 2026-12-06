using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.ScheduledActions;

namespace Shoko.Server.Actions;

/// <summary>
///   Sync the AniDB MyList with the local collection, as the MyList settings say.
///   <see cref="SyncAnidbMylistAction"/> is the form a person runs by hand.
/// </summary>
/// <remarks>
///   Queues the sync through <see cref="IMylistService.ScheduleSync(MylistSyncOptions, bool)"/>,
///   which resolves the sync options against the settings up front.
/// </remarks>
/// <param name="mylistService">Queues the sync.</param>
public sealed class SyncAnidbMylistOnScheduleAction(IMylistService mylistService) : IScheduledAction
{
    public string Name => "Sync AniDB MyList";

    public string? Description => "Syncs the AniDB MyList with the local collection as the MyList settings say, reusing a MyList downloaded in the last few hours.";

    public ActionCategory Category => ActionCategory.Sync;

    public TimeSpan? MinimumInterval => TimeSpan.FromHours(6);

    public bool ScheduleCountsManualRuns => true;

    public Task Execute(IProgress<decimal> progress, CancellationToken token)
        => mylistService.ScheduleSync();
}
