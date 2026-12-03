using System;

namespace Shoko.Server.Services.Mylist;

/// <summary>
///   The MyList export of the AniDB HTTP API is suspended after AniDB refused
///   it, until <see cref="ResumesAt"/> or until an admin lifts it. The jobs
///   using the export are held while it is, so one that meets it anyway is
///   discarded rather than retried; the next scheduled sync tries again.
/// </summary>
/// <param name="resumesAt">When the suspension ends, in UTC.</param>
public class MylistSuspendedException(DateTime resumesAt)
    : Exception($"The AniDB MyList export is suspended until {resumesAt:u} after AniDB refused it.")
{
    /// <summary>
    ///   When the suspension ends, in UTC.
    /// </summary>
    public DateTime ResumesAt { get; } = resumesAt;
}
