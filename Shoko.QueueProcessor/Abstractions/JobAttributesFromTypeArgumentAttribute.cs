using System;

namespace Shoko.QueueProcessor.Abstractions;

/// <summary>
/// Marks a generic job type whose closed types also carry the attributes of their single type
/// argument, so the work a closed type runs declares the job's concurrency, acquisition needs,
/// priority and retry policy, as if they were on the closed job type itself.
/// </summary>
/// <remarks>
/// Read through <see cref="JobTypeAttributes"/>. An attribute that a type carries once, such as
/// <see cref="JobPriorityAttribute"/> or <see cref="Concurrency.DisallowConcurrencyGroupAttribute"/>,
/// is taken from the type argument when it has one, else from the job type. The job key
/// attributes are never taken from the type argument.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class JobAttributesFromTypeArgumentAttribute : Attribute;
