using System;

namespace Shoko.Server.Scheduling.Acquisition.Attributes;

/// <summary>
/// Marks a job as downloading the MyList export of the AniDB HTTP API. Besides
/// everything <see cref="AniDBHttpRateLimitedAttribute"/> holds it for, it is
/// held while the export is suspended after AniDB refused it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AniDBMylistExportAttribute : AniDBHttpRateLimitedAttribute;
