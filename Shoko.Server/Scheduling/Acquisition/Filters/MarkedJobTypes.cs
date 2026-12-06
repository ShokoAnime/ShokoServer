using System;
using System.Linq;
using Shoko.QueueProcessor;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Utilities;

namespace Shoko.Server.Scheduling.Acquisition.Filters;

/// <summary>
/// Finds the job types an acquisition filter holds back by an attribute.
/// </summary>
public static class MarkedJobTypes
{
    /// <summary>
    /// The concrete job types that carry an attribute, read through
    /// <see cref="JobTypeAttributes"/> so a closed run job whose type argument
    /// carries it counts.
    /// </summary>
    /// <typeparam name="TAttribute">The attribute, whose derived types count too.</typeparam>
    /// <param name="jobTypeRegistry">
    /// The registered job types, which add the closed generic job types no
    /// assembly scan finds; <c>null</c> for the scan alone.
    /// </param>
    /// <returns>The job types.</returns>
    public static Type[] Find<TAttribute>(QueueJobTypeRegistry? jobTypeRegistry) where TAttribute : Attribute
        => ReflectionUtils.ScannableTypes()
            .Concat(jobTypeRegistry?.JobTypes.Where(type => type.IsConstructedGenericType) ?? [])
            .Where(type => typeof(IQueueJob).IsAssignableFrom(type) && type is { IsAbstract: false, ContainsGenericParameters: false } &&
                JobTypeAttributes.IsDefined<TAttribute>(type))
            .Distinct()
            .ToArray();
}
