using Shoko.Abstractions.ScheduledActions;
using Shoko.Server.API.v3.Models.Action;

namespace Shoko.Server.API.SignalR.Models;

/// <summary>
/// Dispatched when a scheduled action's state changes, as its run's queue job
/// is queued, starts, is asked to stop or ends, or leaves the queue without
/// running.
/// </summary>
/// <param name="args">The event arguments.</param>
public class ScheduledActionStateChangedSignalRModel(ScheduledActionStateChangedEventArgs args)
{
    /// <summary>
    /// The scheduled action, as it is now, its new state included.
    /// </summary>
    public ScheduledAction Action { get; } = ScheduledAction.FromScheduledActionInfo(args.Action);

    /// <summary>
    /// The state the action was last seen in.
    /// </summary>
    public ScheduledActionState PreviousState { get; } = args.PreviousState;
}
