using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image.CrossReferences;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Server.Extensions;
using Shoko.Server.Repositories;
using Shoko.Server.Services;

using AbstractCreatorType = Shoko.Abstractions.Metadata.Enums.CreatorType;
using CreatorType = Shoko.Server.Providers.AniDB.CreatorType;
using MetadataSource = Shoko.Abstractions.Metadata.MetadataSource;

#pragma warning disable CS0618
namespace Shoko.Server.Models.AniDB;

/// <summary>
///   A creator AniDB keeps: a person or company credited on its anime.
/// </summary>
public class AniDB_Creator : ICreator
{
    #region DB Columns

    /// <summary>
    /// The local ID of the creator.
    /// </summary>
    public int AniDB_CreatorID { get; set; }

    /// <summary>
    /// The global ID of the creator.
    /// </summary>
    public int CreatorID { get; set; }

    /// <summary>
    /// The name of the creator, transcribed to use the latin alphabet.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The original name of the creator.
    /// </summary>
    public string? OriginalName { get; set; }

    /// <summary>
    /// The type of creator.
    /// </summary>
    public CreatorType Type { get; set; }

    /// <summary>
    /// The location of the image associated with the creator.
    /// </summary>
    public string? ImagePath { get; set; }

    /// <summary>
    /// The URL of the creator's English homepage.
    /// </summary>
    public string? EnglishHomepageUrl { get; set; }

    /// <summary>
    /// The URL of the creator's Japanese homepage.
    /// </summary>
    public string? JapaneseHomepageUrl { get; set; }

    /// <summary>
    /// The URL of the creator's English Wikipedia page.
    /// </summary>
    public string? EnglishWikiUrl { get; set; }

    /// <summary>
    /// The URL of the creator's Japanese Wikipedia page.
    /// </summary>
    public string? JapaneseWikiUrl { get; set; }

    /// <summary>
    /// The date that the creator was last updated on AniDB.
    /// </summary>
    public DateTime LastUpdatedAt { get; set; }

    /// <summary>
    ///   When the creator was first stored, in local time. Set once, on the
    ///   first save.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    #endregion

    public AbstractCreatorType AbstractType => Type switch
    {
        CreatorType.Person => AbstractCreatorType.Person,
        CreatorType.Company => AbstractCreatorType.Company,
        CreatorType.Collaboration => AbstractCreatorType.Collaboration,
        CreatorType.Other => AbstractCreatorType.Other,
        _ => AbstractCreatorType.Unknown,
    };

    public IReadOnlyList<AniDB_Anime_Character_Creator> Characters
        => RepoFactory.AniDB_Anime_Character_Creator.GetByCreatorID(CreatorID);

    public IReadOnlyList<AniDB_Anime_Staff> Staff
        => RepoFactory.AniDB_Anime_Staff.GetByCreatorID(CreatorID);

    /// <summary>
    ///   External resources/links associated with the creator.
    /// </summary>
    public IReadOnlyList<Resource> Resources
    {
        get
        {
            var list = new List<Resource>();
            if (!string.IsNullOrEmpty(EnglishHomepageUrl))
                list.Add(new() { Type = ResourceType.Website, Name = "Homepage (EN)", Url = EnglishHomepageUrl, LanguageCode = "en" });
            if (!string.IsNullOrEmpty(JapaneseHomepageUrl))
                list.Add(new() { Type = ResourceType.Website, Name = "Homepage (JP)", Url = JapaneseHomepageUrl, LanguageCode = "ja" });
            if (!string.IsNullOrEmpty(EnglishWikiUrl))
                list.Add(new() { Type = ResourceType.Metadata, Name = "Wikipedia (EN)", Url = EnglishWikiUrl, LanguageCode = "en" });
            if (!string.IsNullOrEmpty(JapaneseWikiUrl))
                list.Add(new() { Type = ResourceType.Metadata, Name = "Wikipedia (JP)", Url = JapaneseWikiUrl, LanguageCode = "ja" });
            list.AddRange(ISystemService.StaticServices.GetRequiredService<IMetadataService>().GatherResourcesForEntity(this));
            return list;
        }
    }

    #region IMetadata Implementation

    MetadataGuid IMetadata.ID => new(MetadataSource.AniDB, MetadataEntityType.Creator, CreatorID.ToString());

    #endregion

    #region IWithTitles Implementation

    string IWithTitles.Title => ((IWithTitles)this).PreferredTitle?.Value ?? ((IWithTitles)this).DefaultTitle.Value;

    ITitle IWithTitles.DefaultTitle => AnidbText.PersonDefaultTitle(((IMetadata)this).ID, ((IWithTitles)this).Titles);

    ITitle? IWithTitles.PreferredTitle
        => TextAccess.Manager.ChooseTitle(((IWithTitles)this).Titles, TextAccess.Manager.GetTitleSelection(MetadataEntityType.Creator, [MetadataSource.AniDB]));

    IReadOnlyList<ITitle> IWithTitles.Titles => AnidbText.PersonTitles(((IMetadata)this).ID, Name, OriginalName);

    // AniDB gives the original name in Japanese, and nothing else.
    string? IWithTitles.OriginalLanguageCode => string.IsNullOrWhiteSpace(OriginalName) ? null : "ja";

    string? IWithTitles.OriginalCountryCode => null;

    TitleLanguage? IWithTitles.OriginalLanguage => TextChooser.OriginalLanguage(((IWithTitles)this).OriginalLanguageCode, ((IWithTitles)this).OriginalCountryCode);

    ITitle? IWithTitles.OriginalTitle => ((IWithTitles)this).Titles.FirstOrDefault(title => title.LanguageCode is "ja" && title.Type is not TitleType.Sort);

    ITitle IWithTitles.SortTitle => TextAccess.Manager.GetSortTitle(this);

    #endregion

    #region IWithOverviews Implementation

    IText? IWithOverviews.DefaultOverview => null;

    IText? IWithOverviews.PreferredOverview => null;

    IReadOnlyList<IText> IWithOverviews.Overviews => [];

    #endregion

    #region IWithImages Implementation

    public IImageCrossReference? DefaultPrimaryImageCrossReference => !string.IsNullOrEmpty(ImagePath) && IImageManager.GetIDForImageSourceAndResourceID(MetadataSource.AniDB, ImagePath) is { } imageID
        ? ((IWithImages)this).GetImageCrossReferences(new() { ImageSource = MetadataSource.AniDB, ImageType = ImageEntityType.Primary }).FirstOrDefault(xref => xref.ImageID == imageID)
        : null;

    #endregion

    #region IWithCreationDate Implementation

    DateTime IWithCreationDate.CreatedAt => CreatedAt.ToUniversalTime();

    #endregion

    #region IWithUpdateDate Implementation

    DateTime IWithUpdateDate.LastUpdatedAt => LastUpdatedAt.FromLocalColumn();

    #endregion

    #region ICreator Implementation

    // Nothing stores when the creator was last fetched.
    DateTime? ICreator.LastRefreshedAt => null;

    // AniDB's own entries are written whole with their anime.
    bool ICreator.IsStub => false;

    // AniDB gives neither a place of birth nor an adult-only mark.
    string? ICreator.PlaceOfBirth => null;

    bool ICreator.IsRestricted => false;

    AbstractCreatorType ICreator.Type => AbstractType;

    PersonGender ICreator.Gender => PersonGender.Unknown;

    FuzzyDateOnly? ICreator.BirthDay => null;

    FuzzyDateOnly? ICreator.DeathDay => null;

    IEnumerable<ICast<IEpisode>> ICreator.EpisodeCastRoles =>
        RepoFactory.AniDB_Anime_Character_Creator.GetByCreatorID(CreatorID)
        .GroupBy(xref => xref.AnimeID)
        .OrderBy(x => x.Key)
        .SelectMany(GetCastForGrouping);

    IEnumerable<ICast<IEpisode>> GetCastForGrouping(IGrouping<int, AniDB_Anime_Character_Creator> groupBy)
    {
        var xrefs = groupBy
            .GroupBy(xref => xref.CharacterID)
            .DistinctBy(xref => xref.Key)
            .Select(x => x.First().CharacterCrossReference is { } xref && xref.Character is { } character
                ? new { xref, character }
                : null
            )
            .WhereNotNull()
            .OrderBy(obj => obj.xref.Ordering)
            .ToList();
        var episodes = RepoFactory.AniDB_Episode.GetByAnimeID(groupBy.Key);
        foreach (var episode in episodes)
            foreach (var obj in xrefs)
                yield return new AniDB_Cast<IEpisode>(obj.xref, obj.character, CreatorID, () => episode);
    }

    IEnumerable<ICast<IMovie>> ICreator.MovieCastRoles => [];

    IEnumerable<ICast<ISeries>> ICreator.SeriesCastRoles =>
        RepoFactory.AniDB_Anime_Character_Creator.GetByCreatorID(CreatorID)
            .Select(x => x.CharacterCrossReference is { } xref && xref.Character is { } character
                ? new AniDB_Cast<ISeries>(xref, character, CreatorID, () => xref.Anime)
                : null
            )
            .WhereNotNull()
            .OrderBy(x => x.ParentID)
            .ThenBy(x => x.Ordering)
            .ToList();

    IEnumerable<ICrew<IEpisode>> ICreator.EpisodeCrewRoles => RepoFactory.AniDB_Anime_Staff.GetByCreatorID(CreatorID)
        .GroupBy(xref => xref.AnimeID)
        .OrderBy(x => x.Key)
        .SelectMany(GetCrewForGrouping);

    IEnumerable<ICrew<IEpisode>> GetCrewForGrouping(IGrouping<int, AniDB_Anime_Staff> groupBy)
    {
        var episodes = RepoFactory.AniDB_Episode.GetByAnimeID(groupBy.Key);
        foreach (var episode in episodes)
            foreach (var xref in groupBy.OrderBy(x => x.Ordering))
                yield return new AniDB_Crew<IEpisode>(xref, () => episode);
    }

    IEnumerable<ICrew<IMovie>> ICreator.MovieCrewRoles => [];

    IEnumerable<ICrew<ISeries>> ICreator.SeriesCrewRoles => RepoFactory.AniDB_Anime_Staff.GetByCreatorID(CreatorID)
        .Select(xref => new AniDB_Crew<ISeries>(xref, () => xref.Anime))
        .OrderBy(x => x.ParentID)
        .ThenBy(x => x.Ordering)
        .ToList();

    #endregion
}
