using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;

namespace Shoko.Abstractions.ScheduledActions.Services;

/// <summary>
///   Lists the scheduled actions, sets when they run, and runs or cancels
///   them. Every member is meant for an admin: a scheduled action has no
///   permission of its own.
/// </summary>
/// <remarks>
///   A trigger queues a run through the job queue, never twice. No trigger runs
///   an action sooner than its <see cref="ScheduledActionInfo.MinimumInterval"/>
///   after its last counted run: a firing inside it, start-up and queue-cleared
///   included, is skipped and logged. A run whose job started late delays the next one. A run
///   by hand is never held back. Usable once the server has started.
/// </remarks>
public interface IScheduledActionService
{
    /// <summary>
    ///   Dispatched when the triggers of a scheduled action are set or reset,
    ///   with the action as it was and as it is.
    /// </summary>
    event EventHandler<ScheduledActionTriggersChangedEventArgs>? TriggersChanged;

    /// <summary>
    ///   Dispatched when a run starts the action, after it agreed to run. A
    ///   run the action refuses in the queue raises neither run event.
    /// </summary>
    event EventHandler<ScheduledActionRunStartedEventArgs>? RunStarted;

    /// <summary>
    ///   Dispatched when a started run ends, with what the action threw, if
    ///   anything.
    /// </summary>
    event EventHandler<ScheduledActionRunCompletedEventArgs>? RunCompleted;

    /// <summary>
    ///   Dispatched when scheduled actions came, went or changed while the
    ///   server runs, through an <see cref="IScheduledActionProvider"/>.
    /// </summary>
    event EventHandler<ScheduledActionsChangedEventArgs>? ActionsChanged;

    /// <summary>
    ///   Dispatched when the <see cref="ScheduledActionInfo.State"/> of a
    ///   scheduled action changes, as its run's queue job is queued, starts,
    ///   is asked to stop or ends, or leaves the queue without running, removed,
    ///   cleared or cancelled. Raised in order, off the thread that changed the
    ///   queue.
    /// </summary>
    event EventHandler<ScheduledActionStateChangedEventArgs>? StateChanged;

    /// <summary>
    ///   Gets a read-only list of the scheduled action providers registered
    ///   with the service.
    /// </summary>
    IReadOnlyList<IScheduledActionProvider> Providers { get; }

    /// <summary>
    ///   Lists every scheduled action, by category, category name and name.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>The scheduled actions.</returns>
    IReadOnlyList<ScheduledActionInfo> GetScheduledActions();

    /// <summary>
    ///   Gets one scheduled action by its ID.
    /// </summary>
    /// <param name="actionId">The scheduled action ID.</param>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>
    ///   The scheduled action, or <c>null</c> when none has the ID.
    /// </returns>
    ScheduledActionInfo? GetScheduledAction(Guid actionId);

    /// <summary>
    ///   Gets one scheduled action by its type, so a plugin can find the ID of
    ///   its own without deriving it.
    /// </summary>
    /// <typeparam name="TAction">The scheduled action type.</typeparam>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>
    ///   The scheduled action, or <c>null</c> when the type is not
    ///   a registered one.
    /// </returns>
    ScheduledActionInfo? GetScheduledAction<TAction>() where TAction : class, IScheduledAction;

    /// <summary>
    ///   Sets the triggers of a scheduled action, replacing the ones in
    ///   effect.
    /// </summary>
    /// <param name="actionId">The scheduled action ID.</param>
    /// <param name="triggers">The new triggers, empty for none.</param>
    /// <exception cref="ArgumentNullException">
    ///   <paramref name="triggers"/> is <c>null</c>.
    /// </exception>
    /// <exception cref="KeyNotFoundException">
    ///   No scheduled action has the ID.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///   A trigger is invalid, or its interval is under the scheduled action's
    ///   <see cref="ScheduledActionInfo.MinimumInterval"/>, see
    ///   <see cref="ActionTrigger.GetValidationError(TimeSpan)"/>; or the
    ///   daily, weekly and monthly triggers run closer together than that
    ///   minimum.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>The scheduled action with its new triggers.</returns>
    ScheduledActionInfo SetTriggers(Guid actionId, IReadOnlyList<ActionTrigger> triggers);

    /// <summary>
    ///   Puts the scheduled action's own default triggers back in effect.
    /// </summary>
    /// <param name="actionId">The scheduled action ID.</param>
    /// <exception cref="KeyNotFoundException">
    ///   No scheduled action has the ID.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>The scheduled action with its default triggers.</returns>
    ScheduledActionInfo ResetTriggers(Guid actionId);

    /// <summary>
    ///   Queues a run of a scheduled action now, recorded as its last run by
    ///   hand, which the schedule only counts when it sets
    ///   <see cref="IScheduledAction.ScheduleCountsManualRuns"/>. It is not
    ///   held back by the <see cref="ScheduledActionInfo.MinimumInterval"/>,
    ///   but a run still waiting or running is not queued twice, nor recorded
    ///   again.
    /// </summary>
    /// <param name="actionId">The scheduled action ID.</param>
    /// <param name="token">Cancels the queuing, not the run.</param>
    /// <exception cref="KeyNotFoundException">
    ///   No scheduled action has the ID.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>
    ///   <c>null</c> when the run was queued, or already was, or
    ///   the reason the scheduled action refused to run.
    /// </returns>
    Task<ActionValidationResult?> InvokeAsync(Guid actionId, CancellationToken token = default);

    /// <summary>
    ///   Cancels the current runs of a scheduled action: a waiting one is taken
    ///   out of the queue, and a running one is asked to stop, which cannot be
    ///   undone.
    /// </summary>
    /// <param name="actionId">The scheduled action ID.</param>
    /// <param name="token">Cancels the bookkeeping of a removal, never the run.</param>
    /// <exception cref="KeyNotFoundException">
    ///   No scheduled action has the ID.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///   The server has not started yet.
    /// </exception>
    /// <returns>
    ///   The scheduled action afterwards. Its
    ///   <see cref="ScheduledActionInfo.State"/> is
    ///   <see cref="ScheduledActionState.CancellationRequested"/> until a
    ///   running job stops, and stays <see cref="ScheduledActionState.Running"/>
    ///   when the job does not observe cancellation.
    /// </returns>
    Task<ScheduledActionInfo> Cancel(Guid actionId, CancellationToken token = default);
}
