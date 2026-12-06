using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.QueueProcessor;
using Shoko.Server.Actions;

namespace Shoko.Server.Scheduling.Jobs.Actions;

/// <summary>
///   The job types that run the scheduled actions: one closed
///   <see cref="ScheduledActionJob{TAction}"/> per scheduled action class and
///   per scheduled action provider, since the queue holds back and limits whole
///   job types, and the fallback one for those whose own is too long a name for
///   the queue.
/// </summary>
public static class ScheduledActionJobs
{
    #region Types

    /// <summary>
    ///   The run job of the scheduled actions whose own run job type's name is
    ///   too long for the queue. Always registered.
    /// </summary>
    public static readonly Type FallbackJobType = typeof(ScheduledActionJob<IScheduledAction>);

    /// <summary>
    ///   The job types to register for the scheduled action classes and
    ///   providers among the types found in the plugins and in the core, the
    ///   fallback one included.
    /// </summary>
    /// <remarks>
    ///   A class whose work is one queue job (<see cref="IQueueJobScheduledAction"/>)
    ///   queues that job, so it gets none. A job type whose stored name is too
    ///   long for the queue is left out; see <see cref="GetOverlongJobTypes"/>.
    /// </remarks>
    /// <param name="types">Every type found.</param>
    /// <returns>The closed job types.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="types"/> is <c>null</c>.</exception>
    public static IReadOnlyList<Type> GetJobTypes(IEnumerable<Type> types)
        => [.. GetCandidateJobTypes(types).Where(QueueProcessorExtensions.FitsQueue).Append(FallbackJobType).Distinct()];

    /// <summary>
    ///   The job types the scheduled action classes and providers among the
    ///   types found would get but cannot, because their stored names are
    ///   longer than the queue keeps; their runs use
    ///   <see cref="FallbackJobType"/>.
    /// </summary>
    /// <param name="types">Every type found.</param>
    /// <returns>The closed job types left out, or none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="types"/> is <c>null</c>.</exception>
    public static IReadOnlyList<Type> GetOverlongJobTypes(IEnumerable<Type> types)
        => [.. GetCandidateJobTypes(types).Where(type => !QueueProcessorExtensions.FitsQueue(type))];

    /// <summary>
    ///   The job type that runs a scheduled action of a class or a provider.
    /// </summary>
    /// <param name="type">The scheduled action's class, or its provider's type.</param>
    /// <returns>Its own run job type, or <see cref="FallbackJobType"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <c>null</c>.</exception>
    public static Type GetJobType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return GetCandidateJobType(type) is { } jobType && QueueProcessorExtensions.FitsQueue(jobType) ? jobType : FallbackJobType;
    }

    private static IEnumerable<Type> GetCandidateJobTypes(IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        return types.Select(GetCandidateJobType).OfType<Type>().Distinct();
    }

    private static Type? GetCandidateJobType(Type type)
    {
        if (type is not { IsClass: true, IsAbstract: false, ContainsGenericParameters: false })
            return null;

        var isAction = typeof(IScheduledAction).IsAssignableFrom(type) &&
            !typeof(IExecutableAction).IsAssignableFrom(type) &&
            !typeof(IQueueJobScheduledAction).IsAssignableFrom(type);
        return isAction || typeof(IScheduledActionProvider).IsAssignableFrom(type)
            ? typeof(ScheduledActionJob<>).MakeGenericType(type)
            : null;
    }

    #endregion
}
