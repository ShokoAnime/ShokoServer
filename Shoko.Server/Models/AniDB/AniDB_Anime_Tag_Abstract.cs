using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Server.Extensions;
using Shoko.Server.Repositories;

namespace Shoko.Server.Models.AniDB;

public class AniDB_Anime_Tag_Abstract(AniDB_Tag tag, AniDB_Anime_Tag xref) : IAnidbTagForAnime
{
    #region IMetadata Implementation

    MetadataGuid IMetadata.ID => new(MetadataSource.AniDB, MetadataEntityType.Tag, tag.TagID.ToString());

    #endregion

    #region IWithUpdateDate Implementation

    // AniDB gives the day of its last update, not a local time.
    DateTime IWithUpdateDate.LastUpdatedAt => tag.LastUpdated.FromUtcColumn();

    #endregion

    #region ITag Implementation

    string ITag.Name => tag.TagName;

    string ITag.Overview => tag.TagDescription;

    TagKind ITag.Kind => TagKind.Tag;

    // AniDB files its tags in a tree, under parent tags, not named categories.
    string? ITag.Category => null;

    // AniDB marks no tag as adult-only.
    bool ITag.IsRestricted => false;

    int? ITag.Weight => ((IAnidbTagForAnime)this).Weight;

    #endregion

    #region IAnidbTag Implementation

    int IAnidbTag.AnidbID => tag.TagID;

    MetadataGuid? IAnidbTag.ParentTagID => ((IAnidbTag)tag).ParentTagID;

    bool IAnidbTag.IsSpoiler => tag.GlobalSpoiler;

    bool IAnidbTag.IsVerified => tag.Verified;

    IAnidbTag? IAnidbTag.ParentTag => tag.ParentTagID is > 0 ? RepoFactory.AniDB_Tag.GetByTagID(tag.ParentTagID.Value) : null;

    IReadOnlyList<IAnidbTag> IAnidbTag.ChildTags => RepoFactory.AniDB_Tag.GetByParentTagID(tag.TagID);

    IReadOnlyList<IAnidbAnime> IAnidbTag.AllAnidbAnime => RepoFactory.AniDB_Anime_Tag.GetByTagID(tag.TagID)
        .OrderBy(a => a.AnimeID)
        .Select(a => a.Anime)
        .WhereNotNull()
        .ToList();

    #endregion

    #region IAnidbTagForAnime Implementation

    int IAnidbTagForAnime.AnidbAnimeID => xref.AnimeID;

    int IAnidbTagForAnime.Weight => xref.Weight;

    bool IAnidbTagForAnime.IsLocalSpoiler => xref.LocalSpoiler;

    IAnidbAnime IAnidbTagForAnime.AnidbAnime => RepoFactory.AniDB_Anime.GetByAnimeID(xref.AnimeID)
        ?? throw new InvalidOperationException("Unable to find AniDB_Anime with ID " + xref.AnimeID);

    #endregion
}
