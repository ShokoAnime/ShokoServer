using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.ScheduledActions;
using Shoko.QueueProcessor.Acquisition.Attributes;
using Shoko.Server.Services;

namespace Shoko.Server.Actions;

/// <summary>
///   Queue a chunk of the airing schedule sweep of every provider that is due one.
/// </summary>
/// <remarks>
///   It never sweeps anything itself, so a slow provider can't hold up the run
///   or another provider's turn. It runs far more often than any provider's own
///   interval, because a sweep in progress is picked up on whichever run comes
///   next; the chunks it queues are keyed per provider, so a run landing on a
///   provider that is still working is a no-op for that one.
/// </remarks>
/// <param name="airingScheduleService">Works out and queues the chunks.</param>
[NetworkRequired]
public sealed class SweepAiringSchedulesAction(IAiringScheduleService airingScheduleService) : IScheduledAction
{
    public string Name => "Sweep Airing Schedules";

    public string? Description => "Queues the next chunk of the airing schedule sweep of every airing schedule provider that is due one.";

    public ActionCategory Category => ActionCategory.Miscellaneous;

    public IReadOnlyList<ActionTrigger> DefaultTriggers => [ActionTrigger.Every(TimeSpan.FromMinutes(15))];

    public Task Execute(IProgress<decimal> progress, CancellationToken token)
        => ((AiringScheduleService)airingScheduleService).ScheduleSweeps(progress, token);
}
