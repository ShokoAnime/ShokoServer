using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;

namespace Shoko.Server.API.SignalR.Models;

public class VideoUserDataSavedSignalRModel(VideoUserDataSavedEventArgs args)
{
    /// <summary>
    /// The ID of the user which had their data updated.
    /// </summary>
    public int UserID { get; } = args.UserData.UserID;

    /// <summary>
    /// The ID of the video which had its user data updated.
    /// </summary>
    public int VideoID { get; } = args.UserData.VideoID;

    /// <summary>
    /// The reason why the user data was updated.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public VideoUserDataSaveReason Reason { get; } = args.Reason;

    /// <summary>
    /// Indicates that the user data was imported from another source.
    /// </summary>
    public bool IsImport { get; } = args.IsImport;

    /// <summary>
    /// The source if the <see cref="Reason"/> is
    /// <see cref="VideoUserDataSaveReason.Import"/>.
    /// </summary>
    public string? ImportSource { get; } = args.ImportSource;

    /// <summary>
    /// Gets the number of times the video has been played.
    /// </summary>
    public int PlaybackCount { get; } = args.UserData.PlaybackCount;

    /// <summary>
    /// Gets the position in the video where playback was last resumed.
    /// </summary>
    public TimeSpan ProgressPosition { get; } = args.UserData.ProgressPosition;

    /// <summary>
    /// Gets the runtime of the timeline <see cref="ProgressPosition"/> is on,
    /// when it is not the video's own, or <c>null</c>.
    /// </summary>
    public TimeSpan? ProgressDuration { get; } = args.UserData.ProgressDuration;

    /// <summary>
    /// Gets the date and time when the video was last played.
    /// </summary>
    public DateTime? LastPlayedAt { get; } = args.UserData.LastPlayedAt?.ToUniversalTime();

    /// <summary>
    /// Gets the date and time when the user data was last updated.
    /// </summary>
    public DateTime LastUpdatedAt { get; } = args.UserData.LastUpdatedAt.ToUniversalTime();

    /// <summary>
    /// The unique tags assigned to the video by the user.
    /// </summary>
    public IReadOnlyList<string> UserTags { get; } = args.UserData.UserTags;
}
