using System;
using System.Collections.Generic;
using Shoko.Abstractions.User;
using Shoko.Abstractions.Video;
using Shoko.Server.Extensions;
using Shoko.Server.Repositories;

namespace Shoko.Server.Models.Shoko;

public class VideoLocal_User : IVideoUserData
{
    public int VideoLocal_UserID { get; set; }

    public int UserID { get; set; }

    public int VideoLocalID { get; set; }

    public DateTime? WatchedDate { get; set; }

    public long ResumePosition { get; set; }

    /// <summary>
    /// The runtime, in milliseconds, of the timeline <see cref="ResumePosition"/>
    /// is on when it is not the video's own, or <c>null</c>.
    /// </summary>
    public long? ResumeDuration { get; set; }

    public DateTime LastUpdated { get; set; }

    public int WatchedCount { get; set; }

    public int? LastVideoStreamIndex { get; set; }

    public int? LastAudioStreamIndex { get; set; }

    public int? LastSubtitleStreamIndex { get; set; }

    /// <summary>
    ///   The unique tags assigned to the video by the user.
    /// </summary>
    public List<string> UserTags { get; set; } = [];

    /// <summary>
    /// Where to resume the playback of the <see cref="Shoko.VideoLocal"/>
    ///  as a <see cref="TimeSpan"/>.
    /// </summary>
    public TimeSpan? ProgressPosition
    {
        get => ResumePosition > 0 ? TimeSpan.FromMilliseconds(ResumePosition) : null;
        set => ResumePosition = value.HasValue ? (long)Math.Round(value.Value.TotalMilliseconds) : 0;
    }

    /// <summary>
    /// The runtime of the timeline <see cref="ProgressPosition"/> is on when it
    /// is not the video's own, as a <see cref="TimeSpan"/>.
    /// </summary>
    public TimeSpan? ProgressDuration
    {
        get => ResumeDuration is > 0 ? TimeSpan.FromMilliseconds(ResumeDuration.Value) : null;
        set => ResumeDuration = value is { } duration && duration > TimeSpan.Zero ? (long)Math.Round(duration.TotalMilliseconds) : null;
    }

    public ShokoUser User
        => RepoFactory.ShokoUser.GetByID(UserID)!;

    /// <summary>
    /// Get the related <see cref="Shoko.VideoLocal"/>.
    /// </summary>
    public VideoLocal? VideoLocal
        => RepoFactory.VideoLocal.GetByID(VideoLocalID);

    public override string ToString()
    {
        var video = VideoLocal;
        if (video == null)
            return $"{VideoLocalID} -- User {UserID}";

#pragma warning disable CS0618
        return $"{video.FileName} --- {video.Hash} --- User {UserID}";
#pragma warning restore CS0618
    }

    #region IUserData Implementation

    int IUserData.UserID => UserID;

    DateTime IUserData.LastUpdatedAt => LastUpdated.FromLocalColumn();

    IUser IUserData.User => User ??
        throw new NullReferenceException($"Unable to find IUser with the given id. (User={UserID})");

    #endregion

    #region IVideoUserData Implementation

    int IVideoUserData.VideoID => VideoLocalID;

    int IVideoUserData.PlaybackCount => WatchedCount;

    TimeSpan IVideoUserData.ProgressPosition => ProgressPosition ?? TimeSpan.Zero;

    TimeSpan? IVideoUserData.ProgressDuration => ProgressDuration;

    DateTime? IVideoUserData.LastPlayedAt => WatchedDate.FromLocalColumn();

    IVideo? IVideoUserData.Video => VideoLocal;

    int? IVideoUserData.LastVideoStreamIndex => LastVideoStreamIndex;

    int? IVideoUserData.LastAudioStreamIndex => LastAudioStreamIndex;

    int? IVideoUserData.LastSubtitleStreamIndex => LastSubtitleStreamIndex;

    IReadOnlyList<string> IVideoUserData.UserTags => UserTags;

    #endregion
}
