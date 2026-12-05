using System;

namespace Shoko.Abstractions.ScheduledActions;

/// <summary>
///   Dispatched when the queue job of a scheduled action's run moves on: it
///   was queued, started, asked to stop or ended, or it left the queue
///   without running, removed, cleared or cancelled.
/// </summary>
public class ScheduledActionStateChangedEventArgs : EventArgs
{
    /// <summary>
    ///   The scheduled action, as it is now, its new state included.
    /// </summary>
    public required ScheduledActionInfo Action { get; init; }

    /// <summary>
    ///   The state the action was last seen in.
    /// </summary>
    public required ScheduledActionState PreviousState { get; init; }
}
