using System;
using System.Linq;
using Shoko.Server.Databases;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached.AniDB;

public class AniDB_CreatorRepository(DatabaseFactory databaseFactory) : BaseCachedRepository<AniDB_Creator, int>(databaseFactory)
{
    private PocoIndex<int, AniDB_Creator, int>? _creatorIDs;

    protected override int SelectKey(AniDB_Creator entity)
        => entity.AniDB_CreatorID;

    protected override void OnBeginSave(AniDB_Creator obj)
    {
        if (obj.AniDB_CreatorID is 0)
            obj.CreatedAt = DateTime.Now;
    }

    public override void PopulateIndexes()
    {
        _creatorIDs = Cache.CreateIndex(a => a.CreatorID);
    }

    public AniDB_Creator? GetByCreatorID(int creatorID)
    {
        return Ready(_creatorIDs).GetOne(creatorID);
    }

    public AniDB_Creator? GetByName(string creatorName)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        var id = session.Query<AniDB_Creator>()
            .Where(a => a.Name == creatorName)
            .Take(1)
            .SingleOrDefault()?.AniDB_CreatorID;
        if (id.HasValue)
            return Cache.Get(id.Value);
        return null;
    }
}
