using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.Models.Metadata;

using TitleLanguage = Shoko.Abstractions.Metadata.Enums.TitleLanguage;

namespace Shoko.Server.API.v3.Models.TMDB;

/// <summary>
/// APIv3 The Movie DataBase (TMDB) Season Data Transfer Object (DTO).
/// </summary>
public class TmdbSeason
{
    /// <summary>
    /// TMDB Season ID.
    /// </summary>
    [Required]
    public string ID { get; init; }

    /// <summary>
    /// TMDB Show ID.
    /// </summary>
    [Required]
    public int ShowID { get; init; }

    /// <summary>
    /// The ID of the alternate ordering this season is associated with.
    /// </summary>
    [Required]
    public string AlternateOrderingID { get; init; }

    /// <summary>
    /// Preferred title based upon episode title preference.
    /// </summary>
    [Required]
    public string Title { get; init; }

    /// <summary>
    /// All available titles for the season, if they should be included.
    /// /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public IReadOnlyList<Title>? Titles { get; init; }

    /// <summary>
    /// Preferred overview based upon episode title preference.
    /// </summary>
    [Required]
    public string Overview { get; init; }

    /// <summary>
    /// All available overviews for the season, if they should be included.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public IReadOnlyList<Overview>? Overviews { get; init; }

    /// <summary>
    /// Images associated with the season, if they should be included.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public Images? Images { get; init; }

    /// <summary>
    /// The cast that have worked on this season across all episodes.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public IReadOnlyList<Role>? Cast { get; init; }

    /// <summary>
    /// The crew that have worked on this season across all episodes.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public IReadOnlyList<Role>? Crew { get; init; }

    /// <summary>
    /// The inferred days of the week this season airs on.
    /// </summary>
    /// <value>Each weekday</value>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, ItemConverterType = typeof(StringEnumConverter))]
    public List<DayOfWeek>? DaysOfWeek { get; set; }

    /// <summary>
    /// The yearly seasons this season belongs to.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public List<SeasonWithYear>? YearlySeasons { get; set; }

    /// <summary>
    /// The season number for the main ordering or alternate ordering in use.
    /// </summary>
    [Required]
    public int SeasonNumber { get; init; }

    /// <summary>
    /// Count of episodes associated with the season.
    /// </summary>
    [Required]
    public int EpisodeCount { get; init; }

    /// <summary>
    /// Count of hidden episodes associated with the season.
    /// </summary>
    [Required]
    public int HiddenEpisodeCount { get; init; }

    /// <summary>
    /// When the local metadata was first created.
    /// </summary>
    [Required]
    public DateTime CreatedAt { get; init; }

    /// <summary>
    /// When the local metadata was last updated with new changes from the
    /// remote.
    /// </summary>
    [Required]
    public DateTime LastUpdatedAt { get; init; }

    public TmdbSeason(Metadata_Season season, IncludeDetails? includeDetails = null, IReadOnlySet<TitleLanguage>? language = null)
    {
        var include = includeDetails ?? default;
        var preferredOverview = season.GetPreferredOverview();
        var preferredTitle = season.GetPreferredTitle();

        ID = season.ProviderID;
        ShowID = season.TmdbShowID;
        AlternateOrderingID = season.TmdbShowID.ToString();
        Title = preferredTitle.Value;
        if (include.HasFlag(IncludeDetails.Titles))
            Titles = season.GetAllTitles()
                .ToTitleDto(season.EnglishTitle, preferredTitle, language);
        Overview = preferredOverview.Value;
        if (include.HasFlag(IncludeDetails.Overviews))
            Overviews = season.GetAllOverviews()
                .ToOverviewDto(season.EnglishOverview, preferredOverview, language);
        if (include.HasFlag(IncludeDetails.Images))
            Images = ((IWithImages)season).GetImages()
                .ToDto(language);
        if (include.HasFlag(IncludeDetails.Cast))
            Cast = season.TmdbCast
                .Select(Role.FromTmdb)
                .OfType<Role>()
                .ToList();
        if (include.HasFlag(IncludeDetails.Crew))
            Crew = season.TmdbCrew
                .Select(Role.FromTmdb)
                .OfType<Role>()
                .ToList();
        if (include.HasFlag(IncludeDetails.YearlySeasons))
            YearlySeasons = season.YearlySeasons.ToV3Dto();
        if (include.HasFlag(IncludeDetails.DaysOfWeek))
            DaysOfWeek = season.TmdbEpisodes
                .Select(e => e.AiredAt?.DayOfWeek)
                .WhereNotNull()
                .Distinct()
                .Order()
                .ToList();
        SeasonNumber = season.SeasonNumber;
        EpisodeCount = season.EpisodeCount;
        HiddenEpisodeCount = season.HiddenEpisodeCount;
        CreatedAt = season.CreatedAt.ToUniversalTime();
        LastUpdatedAt = season.LastUpdatedAt.ToUniversalTime();
    }

    public TmdbSeason(TmdbCompatibility.AlternateOrderingSeason season, IncludeDetails? includeDetails = null, IReadOnlySet<TitleLanguage>? language = null)
    {
        var include = includeDetails ?? default;
        var preferredOverview = season.GetPreferredOverview();
        var preferredTitle = season.GetPreferredTitle();

        ID = season.TmdbEpisodeGroupID;
        ShowID = season.TmdbShowID;
        AlternateOrderingID = season.TmdbEpisodeGroupCollectionID;
        Title = preferredTitle.Value;
        if (include.HasFlag(IncludeDetails.Titles))
            Titles = season.GetAllTitles()
                .ToTitleDto(season.EnglishTitle, preferredTitle, language);
        Overview = preferredOverview.Value;
        if (include.HasFlag(IncludeDetails.Overviews))
            Overviews = season.GetAllOverviews()
                .ToOverviewDto(season.EnglishOverview, preferredOverview, language);
        if (include.HasFlag(IncludeDetails.Images))
            Images = ((IWithImages)season.Season).GetImages()
                .ToDto(language);
        if (include.HasFlag(IncludeDetails.Cast))
            Cast = season.Cast
                .Select(Role.FromTmdb)
                .OfType<Role>()
                .ToList();
        if (include.HasFlag(IncludeDetails.Crew))
            Crew = season.Crew
                .Select(Role.FromTmdb)
                .OfType<Role>()
                .ToList();
        if (include.HasFlag(IncludeDetails.YearlySeasons))
            YearlySeasons = season.YearlySeasons.ToV3Dto();
        if (include.HasFlag(IncludeDetails.DaysOfWeek))
            DaysOfWeek = season.ListedEpisodes
                .Select(e => e.AiredAt?.DayOfWeek)
                .WhereNotNull()
                .Distinct()
                .Order()
                .ToList();
        SeasonNumber = season.SeasonNumber;
        EpisodeCount = season.EpisodeCount;
        HiddenEpisodeCount = season.HiddenEpisodeCount;
        CreatedAt = season.CreatedAt;
        LastUpdatedAt = season.LastUpdatedAt;
    }

    [Flags]
    [JsonConverter(typeof(StringEnumConverter))]
    public enum IncludeDetails
    {
        None = 0,
        Titles = 1 << 0,
        Overviews = 1 << 1,
        Images = 1 << 2,
        Cast = 1 << 3,
        Crew = 1 << 4,
        YearlySeasons = 1 << 5,
        DaysOfWeek = 1 << 6,
    }
}
