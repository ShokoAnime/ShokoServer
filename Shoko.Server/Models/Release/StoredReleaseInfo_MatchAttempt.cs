using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Video.Release;
using Shoko.Server.Extensions;
using Shoko.Server.Utilities;

namespace Shoko.Server.Models.Release;

/// <summary>
/// Information about an attempt to match a video to a release.
/// </summary>
public class StoredReleaseInfo_MatchAttempt : IReleaseMatchAttempt
{
    #region Database Columns

    /// <summary>
    /// Local database ID.
    /// </summary>
    public int StoredReleaseInfo_MatchAttemptID { get; set; }

    /// <summary>
    /// A comma separated list of provider names that were attempted to match the
    /// video.
    /// </summary>
    public string EmbeddedAttemptProviderNames { get; set; } = string.Empty;

    /// <summary>
    /// If the attempt was successful, then this will be the name of the release
    /// provider that matched the video to a release.
    /// </summary>
    public string? ProviderName { get; set; }

    /// <summary>
    /// If the attempt was successful and ran through the auto-matching, then
    /// this will be the ID of the release provider that matched the video to a
    /// release. It may be  <c>null</c> and still successfully matched if it
    /// was matched by other means.
    /// </summary>
    public Guid? ProviderID { get; set; }

    /// <summary>
    /// Used to identify the video that was attempted to be matched, together
    /// with the <seealso cref="FileSize"/>.
    /// </summary>
    public string ED2K { get; set; } = string.Empty;

    /// <summary>
    /// The size of the video that was attempted to be matched, together with the
    /// <seealso cref="ED2K"/>.
    /// </summary>
    public long FileSize { get; set; }

    /// <summary>
    /// The time that the attempt was started.
    /// </summary>
    public DateTime AttemptStartedAt { get; set; }

    /// <summary>
    /// The time that the attempt was complete.
    /// </summary>
    public DateTime AttemptEndedAt { get; set; }

    /// <summary>
    /// Total number of times this file has been processed (original attempt
    /// plus any subsequent rescans). Incremented by the missing-info scanner
    /// before each rescan is queued.
    /// </summary>
    public int AttemptCount { get; set; } = 1;

    /// <summary>
    /// <c>true</c> once the provider chain has run to completion for this
    /// file — set by a non-deferred save or by <c>FinalizeReleaseSearchJob</c>.
    /// </summary>
    public bool IsCompleted { get; set; }

    #endregion

    /// <summary>
    /// Indicates that the attempt was successful, and a match was found.
    /// </summary>
    [MemberNotNullWhen(true, nameof(ProviderName))]
    public bool IsSuccessful => !string.IsNullOrEmpty(ProviderName);

    /// <summary>
    /// A list of provider names that were attempted to match the video.
    /// </summary>
    public IReadOnlyList<string> AttemptedProviderNames
    {
        get
        {
            // The cache's index keeps the names of every attempt, so pool them.
            var names = EmbeddedAttemptProviderNames.Split(',');
            for (var index = 0; index < names.Length; index++)
                names[index] = StringPool.Get(names[index]);
            return names;
        }
        set => EmbeddedAttemptProviderNames = value.Join(',');
    }

    #region IReleaseMatchAttempt Implementation

    DateTime IReleaseMatchAttempt.AttemptStartedAt => AttemptStartedAt.FromLocalColumn();

    DateTime IReleaseMatchAttempt.AttemptEndedAt => AttemptEndedAt.FromLocalColumn();

    #endregion
}
