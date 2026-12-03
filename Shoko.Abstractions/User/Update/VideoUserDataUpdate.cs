using System;
using System.Collections.Generic;
using Shoko.Abstractions.User.Enums;

namespace Shoko.Abstractions.User.Update;

/// <summary>
///   Represents an update to the user-specific data associated with a video.
/// </summary>
public class VideoUserDataUpdate
{
    /// <summary>
    ///   Override or set the number of times the video has been played.
    /// </summary>
    public int? PlaybackCount { get; set; }

    /// <summary>
    ///   Indicates if <see cref="ProgressPosition"/> has been set to a value.
    /// </summary>
    public bool HasProgressPosition { get; private set; }

    private TimeSpan? _progressPosition;

    /// <summary>
    ///   Override or set the position in the video where playback was last
    ///   tracked, be it live during playback, when it was last paused, or when
    ///   it last ended.
    /// </summary>
    public TimeSpan? ProgressPosition
    {
        get => _progressPosition;
        set
        {
            if (value is not null && value < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ProgressPosition), "Progress position cannot be less than zero.");
            HasProgressPosition = true;
            _progressPosition = value;
        }
    }

    private TimeSpan? _progressDuration;

    /// <summary>
    ///   The runtime of the timeline <see cref="ProgressPosition"/> is on,
    ///   when it is not the video's own, such as an ordered edition that
    ///   repeats or reorders parts of the file; or <c>null</c> for the video's
    ///   own runtime. When set, the position is kept within this runtime
    ///   instead of the video's, the completion threshold is measured against
    ///   it, and it is stored with the position. Only read when
    ///   <see cref="ProgressPosition"/> is set; a position saved without it
    ///   clears the stored one.
    /// </summary>
    public TimeSpan? ProgressDuration
    {
        get => _progressDuration;
        set
        {
            if (value is not null && value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ProgressDuration), "Progress duration must be null or greater than zero.");
            _progressDuration = value;
        }
    }

    private DateTime? _lastPlayedAt;

    /// <summary>
    ///   Indicates if <see cref="LastPlayedAt"/> has been set to a value.
    /// </summary>
    public bool HasLastPlayedAt { get; private set; }

    /// <summary>
    ///   Override or set the date and time the video was last played, in UTC.
    ///   A time without a kind is read as UTC.
    /// </summary>
    public DateTime? LastPlayedAt
    {
        get => _lastPlayedAt;
        set
        {
            HasLastPlayedAt = true;
            _lastPlayedAt = value;
        }
    }

    /// <summary>
    ///   Override when the data was last updated, in UTC. A time without a kind
    ///   is read as UTC. If not set, then the current time will be used.
    /// </summary>
    public DateTime? LastUpdatedAt { get; set; }

    /// <summary>
    ///   When set to <c>true</c>, will prevent the watch status from
    ///   propagating to any episodes associated with the video.
    /// </summary>
    public bool NoEpisodePropagation { get; set; }

    /// <summary>
    ///   Forces the completion rule on (<c>true</c>) or off (<c>false</c>)
    ///   for this save, or leaves it to the save reason (<c>null</c>). The
    ///   rule treats a <see cref="ProgressPosition"/> at or past the server's
    ///   completion threshold (95% of the runtime by default) as finished: it
    ///   marks the video watched and clears the position.
    /// </summary>
    /// <remarks>
    ///   By default only <see cref="VideoUserDataSaveReason.PlaybackEnd"/>,
    ///   <see cref="VideoUserDataSaveReason.UserInteraction"/> and
    ///   <see cref="VideoUserDataSaveReason.None"/> apply it. Every other
    ///   reason stores the position as given.
    /// </remarks>
    public bool? ApplyCompletionThreshold { get; set; }

    /// <summary>
    ///   Indicates if <see cref="LastVideoStreamIndex"/> has been set to a
    ///   value.
    /// </summary>
    public bool HasLastVideoStreamIndex { get; private set; }

    private int? _lastVideoStreamIndex;

    /// <summary>
    ///   Override or set the last selected video stream index.
    /// </summary>
    public int? LastVideoStreamIndex
    {
        get => _lastVideoStreamIndex;
        set
        {
            HasLastVideoStreamIndex = true;
            _lastVideoStreamIndex = value;
        }
    }

    /// <summary>
    ///   Indicates if <see cref="LastAudioStreamIndex"/> has been set to a
    ///   value.
    /// </summary>
    public bool HasLastAudioStreamIndex { get; private set; }

    private int? _lastAudioStreamIndex;

    /// <summary>
    ///   Override or set the last selected audio stream index.
    /// </summary>
    public int? LastAudioStreamIndex
    {
        get => _lastAudioStreamIndex;
        set
        {
            HasLastAudioStreamIndex = true;
            _lastAudioStreamIndex = value;
        }
    }

    /// <summary>
    ///   Indicates if <see cref="LastSubtitleStreamIndex"/> has been set to a
    ///   value.
    /// </summary>
    public bool HasLastSubtitleStreamIndex { get; private set; }

    private int? _lastSubtitleStreamIndex;

    /// <summary>
    ///   Override or set the last selected subtitle stream index.
    /// </summary>
    public int? LastSubtitleStreamIndex
    {
        get => _lastSubtitleStreamIndex;
        set
        {
            HasLastSubtitleStreamIndex = true;
            _lastSubtitleStreamIndex = value;
        }
    }

    /// <summary>
    ///   Override the unique tags assigned to the video by the user.
    /// </summary>
    public IEnumerable<string>? UserTags { get; set; }

    /// <summary>
    ///   Initializes a new instance of the <see cref="VideoUserDataUpdate"/> class.
    /// </summary>
    public VideoUserDataUpdate() { }

    /// <summary>
    ///   Initializes a new instance of the <see cref="VideoUserDataUpdate"/> class.
    /// </summary>
    /// <param name="userData">
    ///   An existing <see cref="IVideoUserData"/> to derive data from.
    /// </param>
    public VideoUserDataUpdate(IVideoUserData userData) : this()
    {
        PlaybackCount = userData.PlaybackCount;
        ProgressPosition = userData.ProgressPosition;
        ProgressDuration = userData.ProgressDuration;
        LastPlayedAt = userData.LastPlayedAt;
        LastUpdatedAt = userData.LastUpdatedAt;
        LastVideoStreamIndex = userData.LastVideoStreamIndex;
        LastAudioStreamIndex = userData.LastAudioStreamIndex;
        LastSubtitleStreamIndex = userData.LastSubtitleStreamIndex;
    }
}
