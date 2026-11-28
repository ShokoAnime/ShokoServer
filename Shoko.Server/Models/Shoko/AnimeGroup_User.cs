using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Server.Extensions;
using Shoko.Server.Repositories;

namespace Shoko.Server.Models.Shoko;

public class AnimeGroup_User : IGroupUserData
{
    #region DB Columns

    public int AnimeGroup_UserID { get; set; }

    public int UserID { get; set; }

    public int AnimeGroupID { get; set; }

    public int UnwatchedEpisodeCount { get; set; }

    public int WatchedEpisodeCount { get; set; }

    public DateTime? WatchedDate { get; set; }

    public int WatchedCount { get; set; }

    /// <summary>
    ///   The unique tags assigned to the group by the user.
    /// </summary>
    public List<string> UserTags { get; set; } = [];

    /// <summary>
    ///   The last time the group user data was updated.
    /// </summary>
    public DateTime LastUpdated { get; set; }

    #endregion

    /// <summary>
    ///   The Shoko Group, if available.
    /// </summary>
    public AnimeGroup? AnimeGroup => RepoFactory.AnimeGroup.GetByID(AnimeGroupID);

    #region IUserData Implementation

    int IUserData.UserID => UserID;

    DateTime IUserData.LastUpdatedAt => LastUpdated.FromLocalColumn();

    IUser IUserData.User => RepoFactory.ShokoUser.GetByID(UserID) ??
        throw new NullReferenceException($"Unable to find IUser with the given id. (User={UserID})");

    #endregion

    #region IGroupUserData Implementation

    int IGroupUserData.GroupID => AnimeGroupID;

    DateTime? IGroupUserData.LastPlayedAt => WatchedDate.FromLocalColumn();

    int IGroupUserData.PlaybackCount => WatchedCount;

    DateTime? IGroupUserData.LastSeriesUpdatedAt
        => (AnimeGroup?.AllSeries ?? [])
            .Select(ser => RepoFactory.AnimeSeries_User.GetByUserAndSeriesID(UserID, ser.AnimeSeriesID)?.LastUpdated.FromLocalColumn())
            .WhereNotNull()
            .OrderDescending()
            .FirstOrDefault();

    DateTime? IGroupUserData.LastEpisodeUpdatedAt
        => (AnimeGroup?.AllSeries ?? [])
            .Select(ser => RepoFactory.AnimeSeries_User.GetByUserAndSeriesID(UserID, ser.AnimeSeriesID)?.LastEpisodeUpdate.FromLocalColumn())
            .WhereNotNull()
            .OrderDescending()
            .FirstOrDefault();

    DateTime? IGroupUserData.LastVideoUpdatedAt
        => (AnimeGroup?.AllSeries ?? [])
            .Select(ser => RepoFactory.AnimeSeries_User.GetByUserAndSeriesID(UserID, ser.AnimeSeriesID)?.LastVideoUpdate.FromLocalColumn())
            .WhereNotNull()
            .OrderDescending()
            .FirstOrDefault();

    IReadOnlyList<string> IGroupUserData.UserTags => UserTags;

    IShokoGroup? IGroupUserData.Group => AnimeGroup;

    #endregion
}
