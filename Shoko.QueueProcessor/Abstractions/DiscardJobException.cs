using System;

namespace Shoko.QueueProcessor.Abstractions;

/// <summary>
/// Thrown by a job to signal that it failed in a way another attempt would repeat, such as a
/// request the remote side refused as invalid or not allowed. The job is discarded at once, as
/// it would be after its last retry, and its chain ends with its
/// <see cref="Chain.ChainFinallyAttribute"/> jobs still to run.
/// <para>
/// Wrap the original exception, as a job translating its errors does:
/// </para>
/// <example>
/// <code>
/// // In BaseJob:
/// catch (AnidbHttpRefusedException ex) { throw new DiscardJobException(ex); }
/// </code>
/// </example>
/// </summary>
/// <param name="innerException">Why the job failed.</param>
public sealed class DiscardJobException(Exception innerException)
    : Exception($"Job failed and is not retried: {innerException.Message}", innerException);
