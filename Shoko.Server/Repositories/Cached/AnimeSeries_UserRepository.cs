using System.Collections.Generic;
using Shoko.Server.Databases;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached;

public class AnimeSeries_UserRepository(DatabaseFactory databaseFactory) : BaseCachedRepository<AnimeSeries_User, int>(databaseFactory)
{
    private PocoIndex<int, AnimeSeries_User, int>? _userIDs;

    private PocoIndex<int, AnimeSeries_User, int>? _seriesIDs;

    private PocoIndex<int, AnimeSeries_User, (int UserID, int SeriesID)>? _userSeriesIDs;

    protected override int SelectKey(AnimeSeries_User entity)
        => entity.AnimeSeries_UserID;

    public override void PopulateIndexes()
    {
        _userIDs = Cache.CreateIndex(a => a.UserID);
        _seriesIDs = Cache.CreateIndex(a => a.AnimeSeriesID);
        _userSeriesIDs = Cache.CreateIndex(a => (a.UserID, a.AnimeSeriesID));
    }

    public AnimeSeries_User? GetByUserAndSeriesID(int userID, int seriesID)
        => Ready(_userSeriesIDs).GetOne((userID, seriesID));

    public List<AnimeSeries_User> GetByUserID(int userID)
        => Ready(_userIDs).GetMultiple(userID);

    public List<AnimeSeries_User> GetBySeriesID(int seriesID)
        => Ready(_seriesIDs).GetMultiple(seriesID);
}
