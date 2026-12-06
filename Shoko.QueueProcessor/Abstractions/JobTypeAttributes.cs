using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Shoko.QueueProcessor.Abstractions;

/// <summary>
/// Reads the attributes a job type declares, with those of its type argument when its generic
/// definition is marked <see cref="JobAttributesFromTypeArgumentAttribute"/>.
/// </summary>
public static class JobTypeAttributes
{
    /// <summary>
    /// The type whose attributes count as the job type's own too, if any.
    /// </summary>
    /// <param name="jobType">The job type.</param>
    /// <returns>
    /// The single type argument of a closed job type whose generic definition is marked
    /// <see cref="JobAttributesFromTypeArgumentAttribute"/>, or <c>null</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is <c>null</c>.</exception>
    public static Type? GetAttributeSource(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        for (var type = jobType; type is not null; type = type.BaseType)
        {
            if (type is { IsConstructedGenericType: true, GenericTypeArguments: [var argument] } &&
                type.GetGenericTypeDefinition().IsDefined(typeof(JobAttributesFromTypeArgumentAttribute), inherit: true))
                return argument;
        }

        return null;
    }

    /// <summary>
    /// The attribute of a kind a job type declares: its type argument's when it has one,
    /// else the job type's own.
    /// </summary>
    /// <typeparam name="T">The attribute type.</typeparam>
    /// <param name="jobType">The job type.</param>
    /// <returns>The attribute, or <c>null</c> when neither declares one.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is <c>null</c>.</exception>
    public static T? Get<T>(Type jobType) where T : Attribute
        => (GetAttributeSource(jobType) is { } source ? source.GetCustomAttribute<T>(inherit: true) : null)
            ?? jobType.GetCustomAttribute<T>(inherit: true);

    /// <summary>
    /// Every attribute a job type declares, its type argument's included.
    /// </summary>
    /// <param name="jobType">The job type.</param>
    /// <returns>The attributes, the job type's own first.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is <c>null</c>.</exception>
    public static IReadOnlyList<Attribute> GetAll(Type jobType)
    {
        var own = jobType.GetCustomAttributes(inherit: true).OfType<Attribute>();
        return GetAttributeSource(jobType) is { } source
            ? [.. own, .. source.GetCustomAttributes(inherit: true).OfType<Attribute>()]
            : [.. own];
    }

    /// <summary>
    /// The attributes of a kind a job type declares, its type argument's included.
    /// </summary>
    /// <typeparam name="T">The attribute type, whose derived types count too.</typeparam>
    /// <param name="jobType">The job type.</param>
    /// <returns>The attributes, the job type's own first.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is <c>null</c>.</exception>
    public static IReadOnlyList<T> GetAll<T>(Type jobType) where T : Attribute
        => [.. GetAll(jobType).OfType<T>()];

    /// <summary>
    /// Whether a job type declares an attribute of a kind, its type argument included.
    /// </summary>
    /// <typeparam name="T">The attribute type, whose derived types count too.</typeparam>
    /// <param name="jobType">The job type.</param>
    /// <returns><c>true</c> when it does.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is <c>null</c>.</exception>
    public static bool IsDefined<T>(Type jobType) where T : Attribute
        => GetAll(jobType).OfType<T>().Any();
}
