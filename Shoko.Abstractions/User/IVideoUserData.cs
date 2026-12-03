using System;
using System.Collections.Generic;
using Shoko.Abstractions.Video;

namespace Shoko.Abstractions.User;

/// <summary>
/// Represents user-specific data associated with a video.
/// </summary>
public interface IVideoUserData : IUserData
{
    /// <summary>
    /// Gets the ID of the video.
    /// </summary>
    int VideoID { get; }

    /// <summary>
    /// Gets the number of times the video has been played.
    /// </summary>
    int PlaybackCount { get; }

    /// <summary>
    /// Gets the position in the video where playback was last tracked, be it
    /// live during playback, when it was last paused, or when it last ended.
    /// </summary>
    TimeSpan ProgressPosition { get; }

    /// <summary>
    /// Gets the runtime of the timeline <see cref="ProgressPosition"/> is on,
    /// when a plugin saved it on a timeline other than the video's own, such
    /// as an ordered edition that repeats or reorders parts of the file; or
    /// <c>null</c> when the position is on the video's own runtime. A position
    /// with a duration can lie past the end of the video.
    /// </summary>
    TimeSpan? ProgressDuration { get; }

    /// <summary>
    /// Gets the date and time when the video was last played.
    /// </summary>
    DateTime? LastPlayedAt { get; }

    /// <summary>
    ///   Indicates that the video has been watched to completion at least once
    ///   by the user locally.
    /// </summary>
    bool IsWatched { get => LastPlayedAt.HasValue || PlaybackCount > 0; }

    /// <summary>
    /// Gets the video associated with this user data, if available.
    /// </summary>
    IVideo? Video { get; }

    /// <summary>
    ///   Gets the last selected video stream index, if known.
    /// </summary>
    int? LastVideoStreamIndex { get; }

    /// <summary>
    ///   Gets the last selected audio stream index, if known.
    /// </summary>
    int? LastAudioStreamIndex { get; }

    /// <summary>
    ///   Gets the last selected subtitle stream index, if known.
    /// </summary>
    int? LastSubtitleStreamIndex { get; }

    /// <summary>
    ///   Gets the unique tags assigned to the video by the user.
    /// </summary>
    IReadOnlyList<string> UserTags { get; }
}
