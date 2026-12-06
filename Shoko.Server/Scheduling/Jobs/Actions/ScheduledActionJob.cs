using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Connectivity.Suspensions.Attributes;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Acquisition.Attributes;
using Shoko.QueueProcessor.Builder;
using Shoko.QueueProcessor.Concurrency;
using Shoko.QueueProcessor.Workers;
using Shoko.Server.Services;

namespace Shoko.Server.Scheduling.Jobs.Actions;

/// <summary>
/// Runs one scheduled action, with the job's progress and cancellation, and
/// reports 100 once the action returns. Its key is the scheduled action's ID
/// alone, so a run is never queued twice. It is long running, so the watchdog
/// leaves every scheduled action alone. Queued as the closed
/// <see cref="ScheduledActionJob{TAction}"/> of the action's class or provider.
/// </summary>
/// <param name="services">The job's own container, which the action is resolved from.</param>
/// <param name="registry">The scheduled actions.</param>
/// <param name="runs">Told when the action starts and ends, for the run events.</param>
/// <param name="cancellation">The job's cancellation, which also makes it cancellable.</param>
/// <param name="progress">The job's progress.</param>
[LongRunning]
[DatabaseRequired]
[JobKeyMember("ScheduledAction")]
[JobKeyGroup(JobKeyGroup.Actions)]
[JobPriority(Default = 100, Prioritized = 150)]
public abstract class ScheduledActionJob(
    IServiceProvider services,
    ScheduledActionRegistry registry,
    IScheduledActionRunReporter runs,
    IJobCancellationAccessor cancellation,
    IJobProgressAccessor progress
) : BaseJob
{
    #region Properties

    /// <summary>
    /// The ID of the scheduled action to run.
    /// </summary>
    [JobKeyMember(index: 0)]
    public Guid ActionId { get; set; }

    /// <inheritdoc/>
    public override string TypeName => "Scheduled Action";

    /// <inheritdoc/>
    public override string Title => registry.GetAction(ActionId)?.Name ?? ActionId.ToString();

    /// <inheritdoc/>
    public override Dictionary<string, object> Details => new()
    {
        { "Action", Title },
    };

    #endregion

    #region Execute

    /// <inheritdoc/>
    public override async Task Execute()
    {
        if (registry.GetAction(ActionId) is not { } definition)
        {
            _logger.LogWarning("Skipping scheduled action {ActionId}: no scheduled action has the ID", ActionId);
            return;
        }

        // From the job's own container, so the action's scoped dependencies
        // are this run's and not shared by every run.
        var action = registry.CreateInstance(ActionId, services);

        // Asked again here, as the answer given before queuing can be hours old.
        if (await action.Validate(cancellation.Token) is { } refusal)
        {
            _logger.LogWarning("Skipping scheduled action \"{ActionName}\" ({ActionId}): {Reason}", definition.Name, ActionId, refusal.Reason);
            return;
        }

        _logger.LogInformation("Running scheduled action \"{ActionName}\" ({ActionId})", definition.Name, ActionId);
        var startedAt = runs.ReportRunStarted(ActionId);
        try
        {
            await action.Execute(progress.Progress, cancellation.Token);
        }
        catch (Exception ex)
        {
            runs.ReportRunCompleted(ActionId, startedAt, ex);
            throw;
        }

        // A run that ended well is done, whether the action reported it or not.
        progress.Progress.Report(100);
        runs.ReportRunCompleted(ActionId, startedAt, null);
        _logger.LogInformation("Finished scheduled action \"{ActionName}\" ({ActionId})", definition.Name, ActionId);
    }

    #endregion
}

/// <summary>
/// Runs a scheduled action of one class, or one of the actions a provider
/// hands out, as a job type of its own: the attributes of
/// <typeparamref name="TAction"/> count as the job type's, so the action
/// declares what holds its runs back (the network, AniDB, a concurrency
/// group) and may declare another priority, and a suspension holding
/// <typeparamref name="TAction"/> holds its runs.
/// </summary>
/// <typeparam name="TAction">
/// The scheduled action's class, or the provider of a provided one;
/// <see cref="Abstractions.ScheduledActions.IScheduledAction"/> itself
/// for one whose own job type's name is too long for the queue.
/// </typeparam>
/// <param name="services">The job's own container, which the action is resolved from.</param>
/// <param name="registry">The scheduled actions.</param>
/// <param name="runs">Told when the action starts and ends, for the run events.</param>
/// <param name="cancellation">The job's cancellation, which also makes it cancellable.</param>
/// <param name="progress">The job's progress.</param>
[ProviderJob]
[JobAttributesFromTypeArgument]
public sealed class ScheduledActionJob<TAction>(
    IServiceProvider services,
    ScheduledActionRegistry registry,
    IScheduledActionRunReporter runs,
    IJobCancellationAccessor cancellation,
    IJobProgressAccessor progress
) : ScheduledActionJob(services, registry, runs, cancellation, progress) where TAction : class;
