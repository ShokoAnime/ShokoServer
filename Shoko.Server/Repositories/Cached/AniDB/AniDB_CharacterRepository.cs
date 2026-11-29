using System;
using System.Linq;
using Shoko.Server.Databases;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached.AniDB;

public class AniDB_CharacterRepository(DatabaseFactory databaseFactory) : BaseCachedRepository<AniDB_Character, int>(databaseFactory)
{
    private PocoIndex<int, AniDB_Character, int>? _characterIDs;

    protected override int SelectKey(AniDB_Character entity)
        => entity.AniDB_CharacterID;

    protected override void OnBeginSave(AniDB_Character obj)
    {
        if (obj.AniDB_CharacterID is 0)
            obj.CreatedAt = DateTime.Now;
    }

    public override void PopulateIndexes()
    {
        _characterIDs = Cache.CreateIndex(a => a.CharacterID);
    }

    public AniDB_Character? GetByCharacterID(int characterID)
        => Ready(_characterIDs).GetOne(characterID);

    public AniDB_Character? GetByName(string creatorName)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        var id = session.Query<AniDB_Character>()
            .Where(a => a.Name == creatorName)
            .Take(1)
            .SingleOrDefault()?.AniDB_CharacterID;
        if (id.HasValue)
            return Cache.Get(id.Value);
        return null;
    }
}
