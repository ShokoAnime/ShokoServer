using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.API.v3.Models.AniDB;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.API.v3.Models.TMDB;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;
using Shoko.Server.Server;
using Shoko.Server.Utilities;

using MetadataSource = Shoko.Abstractions.Metadata.MetadataSource;

#pragma warning disable CS0618
namespace Shoko.Server.API.v3.Models.Shoko;

/// <summary>
/// Series object, stores all of the series info
/// </summary>
public class Series : BaseModel
{

    /// <summary>
    /// The relevant IDs for the series, Shoko Internal, AniDB, etc
    /// </summary>
    [Required]
    public SeriesIDs IDs { get; set; }

    /// <summary>
    /// The sort name for the series.
    /// </summary>
    [Required]
    public string SortName { get; set; }

    /// <summary>
    /// Indicates that the series have a custom name set.
    /// </summary>
    [Required]
    public bool HasCustomName { get; set; }

    /// <summary>
    /// Preferred description for series.
    /// </summary>
    [Required]
    public string Description { get; set; }

    /// <summary>
    /// Indicates that the episode is marked as favorite by the user.
    /// </summary>
    [Required]
    public bool IsFavorite { get; set; }

    /// <summary>
    /// The default or random pictures for a series. This allows the client to not need to get all images and pick one.
    /// There should always be a poster, but no promises on the rest.
    /// </summary>
    [Required]
    public Images Images { get; set; }

    /// <summary>
    /// the user's rating
    /// </summary>
    public Rating? UserRating { get; set; }

    /// <summary>
    /// The inferred days of the week this series airs on.
    /// </summary>
    /// <remarks>
    /// Will only be set for series of type <see cref="AnimeType.TV"/> and
    /// <see cref="AnimeType.Web"/>.
    /// </remarks>
    /// <value>Each weekday</value>
    [Required, JsonProperty(ItemConverterType = typeof(StringEnumConverter))]
    public List<DayOfWeek> AirsOn { get; set; }

    /// <summary>
    /// The yearly seasons this series belongs to: the season it starts in,
    /// then every calendar quarter holding one of its dated regular
    /// episodes, up to the fourth from the end once it has an end date.
    /// Without dated episodes, it is in its start season alone.
    /// </summary>
    [Required]
    public List<SeasonWithYear> YearlySeasons { get; set; }

    /// <summary>
    /// links to series pages on various sites
    /// </summary>
    [Required]
    public List<Resource> Links { get; set; }

    /// <summary>
    /// Sizes object, has totals
    /// </summary>
    [Required]
    public SeriesSizes Sizes { get; set; }

    /// <summary>
    /// The time when the series was created, during the process of the first file being added
    /// </summary>
    [Required, JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime Created { get; set; }

    /// <summary>
    /// The time when the series was last updated
    /// </summary>
    [Required, JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime Updated { get; set; }

    /// <summary>
    /// The <see cref="Series.AniDB"/>, if AniDB is included in the data to
    /// add.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public AnidbAnime? AniDB { get; set; }

    /// <summary>
    /// The <see cref="TmdbData"/> entries, if TMDB is included in the data to
    /// add.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public TmdbData? TMDB { get; set; }

    /// <summary>
    /// The series and movies the series is linked to on each plugin source
    /// asked for in <c>includeDataFrom</c>, keyed by the source, if any were.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<MetadataSource, LinkedSeriesMetadata>? Sources { get; set; }

    public Series(AnimeSeries ser, int userId = 0, bool randomizeImages = false, IReadOnlySet<MetadataSource>? includeDataFrom = null)
    {
        var anime = ser.AniDB_Anime ??
            throw new NullReferenceException($"Unable to get AniDB Anime {ser.AniDB_ID} for AnimeSeries {ser.AnimeSeriesID}");
        var animeType = anime.AnimeType;
        var allEpisodes = ser.AllAnimeEpisodes;
        var userData = RepoFactory.AnimeSeries_User.GetByUserAndSeriesID(userId, ser.AnimeSeriesID);
        var tmdbMovieXRefs = ser.TmdbMovieCrossReferences;
        var tmdbShowXRefs = ser.TmdbShowCrossReferences;
        var groupStatusesByAnime = new Dictionary<int, List<AniDB_GroupStatus>> { [ser.AniDB_ID] = RepoFactory.AniDB_GroupStatus.GetByAnimeID(ser.AniDB_ID) };
        var sizes = ModelHelper.GenerateSeriesSizes(allEpisodes, userId, groupStatusesByAnime);
        IDs = new()
        {
            ID = ser.AnimeSeriesID,
            ParentGroup = ser.AnimeGroupID,
            TopLevelGroup = ser.TopLevelAnimeGroup?.AnimeGroupID ?? 0,
            AniDB = ser.AniDB_ID,
            TvDB = tmdbShowXRefs.Select(xref => xref.TmdbShow?.TvdbShowID).WhereNotNull().Distinct().ToList(),
            IMDB = tmdbMovieXRefs
                .Select(xref => xref.TmdbMovie?.ImdbMovieID)
                .WhereNotNull()
                .Distinct()
                .ToList(),
            TMDB = new()
            {
                Movie = tmdbMovieXRefs.Select(a => a.TmdbMovieID).Distinct().ToList(),
                Show = tmdbShowXRefs.Select(a => a.TmdbShowID).Distinct().ToList(),
            },
            MAL = ser.MalCrossReferences.Select(a => a.MALID).Distinct().ToList(),
            Linked = LinkedIDs([.. ((IShokoSeries)ser).MetadataSeriesCrossReferences, .. ((IShokoSeries)ser).MetadataMovieCrossReferences]),
        };
        Links = anime.Resources
            .Select(resource => new Resource(resource))
            .ToList();
        Name = ser.Title;
        SortName = ser.SortTitle.Value ?? string.Empty;
        HasCustomName = ser.CustomTitle is not null;
        Description = ser.PreferredOverview?.Value ?? string.Empty;
        IsFavorite = userData?.IsFavorite ?? false;
        Images = ((IWithImages)ser).GetBestImages().ToDto(preferredImages: true, randomizeImages: randomizeImages);
        AirsOn = animeType is AnimeType.TV or AnimeType.Web ? GetAirsOnDaysOfWeek(allEpisodes) : [];
        YearlySeasons = anime.YearlySeasons
            .Select(x => new SeasonWithYear(x.Year, x.Season))
            .ToList();
        Sizes = sizes;
        Created = ser.DateTimeCreated.ToUniversalTime();
        Updated = ser.DateTimeUpdated.ToUniversalTime();
        Size = sizes.Local.Credits + sizes.Local.Episodes + sizes.Local.Others + sizes.Local.Parodies + sizes.Local.Specials + sizes.Local.Trailers;
        if (userData is { HasUserRating: true })
            UserRating = new()
            {
                Value = userData.UserRating.Value,
                MaxValue = 10,
                Type = userData.UserRatingVoteType.Value.ToString(),
                Source = "User",
            };
        if (includeDataFrom?.Contains(MetadataSource.AniDB) ?? false)
            AniDB = new(anime, ser);
        if (LinkedMetadataHelper.GenericSources(includeDataFrom) is { Count: > 0 } sources)
            Sources = LinkedMetadataHelper.ForSeries(ISystemService.StaticServices.GetRequiredService<IMetadataService>(), ser.AniDB_ID, sources);
        if (includeDataFrom?.Contains(MetadataSource.TMDB) ?? false)
        {
            var refreshService = ISystemService.StaticServices.GetRequiredService<IMetadataRefreshService>();
            TMDB = new()
            {
                Movies = tmdbMovieXRefs
                    .Select(tmdbEpisodeXref =>
                    {
                        var movie = tmdbEpisodeXref.TmdbMovie;
                        if (movie is not null && refreshService.WaitForRefresh(movie.ID).GetAwaiter().GetResult())
                            movie = TmdbCompatibility.GetMovie(movie.TmdbMovieID);
                        return movie;
                    })
                    .WhereNotNull()
                    .Select(tmdbMovie => new TmdbMovie(tmdbMovie))
                    .ToList(),
                Shows = tmdbShowXRefs
                    .Select(tmdbEpisodeXref =>
                    {
                        var show = tmdbEpisodeXref.TmdbShow;
                        if (show is not null && refreshService.WaitForRefresh(show.ID).GetAwaiter().GetResult())
                            show = TmdbCompatibility.GetShow(show.TmdbShowID);
                        return show;
                    })
                    .WhereNotNull()
                    .Select(show => new TmdbShow(show, show.PreferredAlternateOrdering))
                    .ToList(),
            };
        }
    }

    /// <summary>
    /// The provider IDs a set of links points at, by source, leaving out the
    /// links that say an entry is on no such source.
    /// </summary>
    /// <param name="links">The links.</param>
    /// <returns>The IDs, by source.</returns>
    internal static Dictionary<MetadataSource, List<string>> LinkedIDs(IEnumerable<IMetadataCrossReference> links)
        => links
            .Where(link => link.ProviderID is not null)
            .GroupBy(link => link.Source)
            .ToDictionary(group => group.Key, group => group.Select(link => link.ProviderID!.ID).Distinct().ToList());

    /// <summary>
    /// Get the most recent days in the week the show airs on.
    /// </summary>
    /// <param name="animeEpisodes">Optionally pass in the episodes so we don't have to fetch them.</param>
    /// <param name="includeThreshold">Threshold of episodes to include in the calculation.</param>
    /// <returns></returns>
    private static List<DayOfWeek> GetAirsOnDaysOfWeek(IEnumerable<AnimeEpisode> animeEpisodes, int includeThreshold = 24)
    {
        var now = DateTime.Now;
        var filteredEpisodes = animeEpisodes
            .Select(episode =>
            {
                var aniDB = episode.AniDB_Episode;
                var airDate = aniDB?.GetRegularAirDateAsDate();
                return (episode, aniDB, airDate);
            })
            .Where(tuple =>
            {
                // Shouldn't happen, but the compiler want us to check so we check.
                if (tuple.aniDB is null)
                    return false;

                // We ignore all other types except the "normal" type.
                if (tuple.aniDB.EpisodeType != EpisodeType.Episode)
                    return false;

                // We ignore any unknown air dates and dates in the future.
                if (!tuple.airDate.HasValue || tuple.airDate.Value > now)
                    return false;

                return true;
            })
            .ToList();

        // Threshold used to filter out outliers, e.g. a weekday that only happens
        // once or twice for whatever reason, or when a show gets an early preview,
        // an episode moving, etc...
        var outlierThreshold = Math.Min((int)Math.Ceiling(filteredEpisodes.Count / 12D), 4);
        return filteredEpisodes
            .OrderByDescending(tuple => tuple.aniDB!.EpisodeNumber)
        //   We check up to the `x` last aired episodes to get a grasp on which days
        //   it airs on. This helps reduce variance in days for long-running
        //   shows, such as One Piece, etc...
            .Take(includeThreshold)
            .Select(tuple => tuple.airDate!.Value.DayOfWeek)
            .GroupBy(weekday => weekday)
            .Where(list => list.Count() > outlierThreshold)
            .Select(list => list.Key)
            .OrderBy(weekday => weekday)
            .ToList();
    }

    /// <summary>
    /// Cast is aggregated, and therefore not in each provider
    /// </summary>
    /// <param name="animeID"></param>
    /// <param name="roleTypes"></param>
    /// <returns></returns>
    public static List<Role> GetCast(int animeID, HashSet<CreatorRoleType>? roleTypes = null)
    {
        var roles = new List<Role>();
        if (roleTypes == null || roleTypes.Contains(CreatorRoleType.Actor))
        {
            var characterXrefs = RepoFactory.AniDB_Anime_Character.GetByAnimeID(animeID);
            foreach (var xref in characterXrefs.OrderBy(x => x.Ordering))
            {
                if (xref.Character is not { } character)
                    continue;

                if (xref.Creators is { Count: > 0 } creators)
                    foreach (var creator in creators)
                        roles.Add(new(xref, character, creator));
                else
                    roles.Add(new(xref, character));
            }
        }

        var staff = RepoFactory.AniDB_Anime_Staff.GetByAnimeID(animeID);
        foreach (var xref in staff.OrderBy(x => x.Ordering))
        {
            // Filter out any roles that are not of the desired type.
            if (roleTypes != null && !roleTypes.Contains(xref.RoleType))
                continue;

            if (xref.Creator is not { } creator)
                continue;

            roles.Add(new(xref, creator));
        }

        return roles;
    }

    public static List<Tag> GetTags(
        AniDB_Anime anime,
        TagFilter.Filter filter,
        bool excludeDescriptions = false,
        bool orderByName = false,
        bool onlyVerified = true,
        bool includeCount = false)
    {
        // Only get the user tags if we don't exclude it (false == false), or if we invert the logic and want to include it (true == true).
        IEnumerable<Tag> userTags = new List<Tag>();
        if (filter.HasFlag(TagFilter.Filter.User) == filter.HasFlag(TagFilter.Filter.Invert))
        {
            userTags = RepoFactory.CustomTag.GetByAnimeID(anime.AnimeID)
                .Select(tag => new Tag(tag, excludeDescriptions, includeCount ? RepoFactory.CrossRef_CustomTag.GetByCustomTagID(tag.CustomTagID).Count : null));
        }

        var selectedTags = anime.GetAniDBTags(onlyVerified)
            .DistinctBy(a => a.TagName)
            .ToList();
        var tagFilter = new TagFilter<AniDB_Tag>(name => RepoFactory.AniDB_Tag.GetByName(name).FirstOrDefault(), tag => tag.TagName,
            name => new AniDB_Tag { TagNameSource = name });
        var anidbTags = tagFilter
            .ProcessTags(filter, selectedTags)
            .Select(tag =>
            {
                var xref = RepoFactory.AniDB_Anime_Tag.GetByAnimeIDAndTagID(anime.AnimeID, tag.TagID);
                int? count = includeCount ? RepoFactory.AniDB_Anime_Tag.GetByTagID(tag.TagID).Count : null;
                return new Tag(tag, excludeDescriptions, count) { Weight = xref?.Weight ?? 0, IsLocalSpoiler = xref?.LocalSpoiler };
            });

        if (orderByName)
            return userTags.Concat(anidbTags)
                .OrderByDescending(tag => tag.Source)
                .ThenBy(tag => tag.Name)
                .ToList();

        return userTags.Concat(anidbTags)
            .OrderByDescending(tag => tag.Source)
            .ThenByDescending(tag => tag.Weight)
            .ThenBy(tag => tag.Name)
            .ToList();
    }

    /// <summary>
    /// Auto-matching settings for the series.
    /// </summary>
    public class AutoMatchSettings
    {
        /// <summary>
        ///   The sources that may match this series on their own, every source
        ///   worth asking about rather than the handful somebody remembered to
        ///   add.
        /// </summary>
        /// <remarks>
        ///   Leaving one out on a write is the same as leaving it alone.
        /// </remarks>
        [Required]
        public Dictionary<MetadataSource, bool> Sources { get; set; } = [];

        /// <summary>
        ///   The sources a series could be matched against, the ones that
        ///   describe where data came from rather than where it can come from
        ///   being left out.
        /// </summary>
        private static IEnumerable<MetadataSource> MatchableSources
            => MetadataSource.All.Where(source => source.IsRemote && source != MetadataSource.AniDB);

        public AutoMatchSettings() { }

        public AutoMatchSettings(AnimeSeries series, IMetadataLinkingService linkingService)
        {
            Sources = MatchableSources.ToDictionary(source => source, source => !linkingService.IsAutoLinkingDisabled(series, source));
        }

        public AutoMatchSettings MergeWithExisting(AnimeSeries series, IMetadataLinkingService linkingService)
        {
            foreach (var (source, allowed) in Sources)
                if (MatchableSources.Contains(source))
                    linkingService.SetAutoLinkingDisabled(series, source, !allowed);

            return new AutoMatchSettings(series, linkingService);
        }
    }

    public class SeriesIDs : IDs
    {
        #region Groups

        /// <summary>
        /// The ID of the direct parent group, if it has one.
        /// </summary>
        [Required]
        public int ParentGroup { get; set; }

        /// <summary>
        /// The ID of the top-level (ancestor) group this series belongs to.
        /// </summary>
        [Required]
        public int TopLevelGroup { get; set; }

        #endregion

        #region XRefs

        // These are useful for many things, but for clients, it is mostly auxiliary

        /// <summary>
        /// The AniDB ID
        /// </summary>
        [Required]
        public int AniDB { get; set; }

        /// <summary>
        /// The TvDB IDs
        /// </summary>
        [Required]
        public List<int> TvDB { get; set; } = [];

        /// <summary>
        /// The IMDB Movie IDs.
        /// </summary>
        [Required]
        public List<string> IMDB { get; set; } = [];

        /// <summary>
        /// The Movie Database (TMDB) IDs.
        /// </summary>
        [Required]
        public TmdbSeriesIDs TMDB { get; set; } = new();

        /// <summary>
        /// The MyAnimeList IDs
        /// </summary>
        [Required]
        public List<int> MAL { get; set; } = [];

        /// <summary>
        /// The IDs of what the series is linked to on every source, by source.
        /// </summary>
        [Required]
        public Dictionary<MetadataSource, List<string>> Linked { get; set; } = [];

        #endregion

        public class TmdbSeriesIDs
        {
            [Required]
            public List<int> Movie { get; init; } = [];

            [Required]
            public List<int> Show { get; init; } = [];
        }
    }

    public class TmdbData
    {
        [Required]
        public IEnumerable<TmdbMovie> Movies { get; init; } = [];

        [Required]
        public IEnumerable<TmdbShow> Shows { get; init; } = [];
    }

    #region User Data

    /// <summary>
    ///   The user data for the series.
    /// </summary>
    public class SeriesUserData
    {
        /// <summary>
        ///   Indicates that the user has marked the series as favorite.
        /// </summary>
        [Required]
        public bool IsFavorite { get; set; }

        /// <summary>
        ///   The unique tags assigned to the series by the user. Left out or
        ///   <c>null</c>, it is empty.
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
        public IReadOnlyList<string> UserTags { get; set; } = [];

        // The two rating members set each other, so they opt out of DefaultValueHandling.Populate,
        // or an omitted one would clear the one sent.
        private double? _userRating;

        /// <summary>
        ///   The user rating, on a scale of 1-10 with a maximum of 1 decimal
        ///   places, or <c>null</c> if unrated.
        /// </summary>
        [Range(1, 10)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
        public double? UserRating
        {
            get => _userRating;
            set
            {
                if (value is -1)
                    value = null;
                if (value.HasValue)
                    value = Math.Round(value.Value, 1, MidpointRounding.AwayFromZero);
                if (value is not null && (value < 1 || value > 10))
                    throw new ArgumentOutOfRangeException(nameof(UserRating), "User rating must be set between 1 and 10, or set to -1 or null to unset the rating.");

                _userRating = value;
                if (!_userRating.HasValue)
                    _userRatingVoteType = null;
                else if (!_userRatingVoteType.HasValue)
                    _userRatingVoteType = SeriesVoteType.Temporary;
            }
        }

        private SeriesVoteType? _userRatingVoteType;

        /// <summary>
        ///   Override the user rating vote type.
        /// </summary>
        [JsonConverter(typeof(StringEnumConverter))]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
        public SeriesVoteType? UserRatingVoteType
        {
            get => _userRatingVoteType;
            set
            {
                _userRatingVoteType = value;
                if (!_userRatingVoteType.HasValue)
                    _userRating = null;
                else if (!UserRating.HasValue)
                    _userRating = 1;
            }
        }

        /// <summary>
        ///   When a file linked to the series was last watched by the user, or
        ///   <c>null</c> if none of them is marked as watched. Read-only.
        /// </summary>
        [JsonConverter(typeof(IsoDateTimeConverter))]
        public DateTime? LastVideoPlayedAt { get; }

        public SeriesUserData()
        {
            IsFavorite = false;
            UserTags = [];
            _userRating = null;
            _userRatingVoteType = null;
        }

        public SeriesUserData(ISeriesUserData userData)
        {
            IsFavorite = userData.IsFavorite;
            UserTags = userData.UserTags;
            _userRating = userData.UserRating;
            _userRatingVoteType = userData.UserRatingVoteType;
            LastVideoPlayedAt = userData.LastVideoPlayedAt?.ToUniversalTime();
        }

        public SeriesUserData MergeWithExisting(ShokoUser user, AnimeSeries series)
        {
            var userDataService = ISystemService.StaticServices.GetRequiredService<IUserDataService>();
            var userData = userDataService.SaveSeriesUserData(series, user, new()
            {
                IsFavorite = IsFavorite,
                UserTags = UserTags ?? [],
                UserRating = UserRating,
                UserRatingVoteType = UserRatingVoteType,
            }).GetAwaiter().GetResult();
            return new(userData);
        }
    }

    #endregion

    #region Inputs

    public static class Input
    {
        public class LinkCommonBody
        {
            /// <summary>
            /// Provider ID to add.
            /// </summary>
            [Required, Range(1, int.MaxValue)]
            public int ID { get; set; }

            /// <summary>
            /// Replace all existing links.
            /// </summary>
            public bool Replace { get; set; } = false;

            /// <summary>
            /// Forcefully refresh metadata even if we recently did a refresh.
            /// </summary>
            public bool Refresh { get; set; } = false;
        }

        public class LinkShowBody : LinkCommonBody
        {
        }

        public class LinkMovieBody : LinkCommonBody
        {
            /// <summary>
            /// Also link to the given AniDB episode by ID.
            /// </summary>
            [Required, Range(1, int.MaxValue)]
            public int EpisodeID { get; set; }
        }

        public class UnlinkCommonBody
        {
            /// <summary>
            /// Provider ID to remove.
            /// </summary>
            [DefaultValue(0)]
            [Range(0, int.MaxValue)]
            public int ID { get; set; }

            /// <summary>
            /// Purge the provider metadata from the database.
            /// </summary>
            public bool Purge { get; set; } = false;
        }

        public class UnlinkMovieBody : UnlinkCommonBody
        {
            /// <summary>
            /// Only unlink to the given AniDB episode by ID.
            /// </summary>
            [DefaultValue(0)]
            [Range(0, int.MaxValue)]
            public int EpisodeID { get; set; }
        }

        /// <summary>
        /// Body for auto-matching AniDB episodes to TMDB episodes.
        /// </summary>
        public class AutoMatchTmdbEpisodesBody
        {
            /// <summary>
            /// The specified TMDB Show ID to search for links. This parameter is used to select a specific show.
            /// </summary>
            [Range(1, int.MaxValue)]
            public int? TmdbShowID { get; set; }

            /// <summary>
            /// The specified TMDB Season ID to search for links. If not provided, links are searched for any season of the selected or first linked show.
            /// </summary>
            [Range(1, int.MaxValue)]
            public int? TmdbSeasonID { get; set; }

            /// <summary>
            /// Determines whether to retain existing links for the current series.
            /// </summary>
            [DefaultValue(true)]
            public bool KeepExisting { get; set; } = true;

            /// <summary>
            /// Determines whether to consider existing links for other series when picking episodes.
            /// </summary>
            public bool? ConsiderExistingOtherLinks { get; set; }
        }

        public class OverrideTmdbEpisodeMappingBody
        {
            /// <summary>
            /// Unset all existing links before applying the overrides.
            /// </summary>
            /// <remarks>
            /// This will ensure the auto-links won't override the new unset
            /// links, unlink if you had reset them through the DELETE endpoint.
            /// </remarks>
            public bool UnsetAll { get; set; } = false;

            /// <summary>
            /// Replacing existing links or add new additional links.
            /// </summary>
            [Required]
            public IReadOnlyList<OverrideTmdbEpisodeLinkBody> Mapping { get; set; } = [];
        }

        public class OverrideTmdbEpisodeLinkBody
        {
            /// <summary>
            /// AniDB Episode ID.
            /// </summary>
            [Required, Range(1, int.MaxValue)]
            public int AniDBID { get; set; }

            /// <summary>
            /// TMDB Episode ID. Set to <c>0</c> to not link to any episode.
            /// </summary>
            [Required, Range(0, int.MaxValue)]
            public int TmdbID { get; set; }

            /// <summary>
            /// Replace existing episode links.
            /// </summary>
            public bool Replace { get; set; } = false;

            /// <summary>
            /// Episode index. Set to <c>null</c> to automatically calculate the
            /// index.
            /// </summary>
            [Range(0, int.MaxValue)]
            public int? Index { get; set; } = null;
        }

        public class TitleOverrideBody
        {
            /// <summary>
            /// New title to be set as override for the series
            /// </summary>
            [Required(AllowEmptyStrings = true)]
            public string Title { get; set; } = string.Empty;
        }

        public class AddOrRemoveUserTagsBody
        {
            /// <summary>
            /// User Tag IDs to add/remove from the series.
            /// </summary>
            [Required]
            [MinLength(1)]
            public int[] IDs { get; set; } = [];
        }
    }

    #endregion

    /// <summary>
    /// An Extended Series Model with Values for Search Results
    /// </summary>
    public class SearchResult : Series
    {
        /// <summary>
        /// Indicates whether the search result is an exact match to the query.
        /// </summary>
        [Required]
        public bool ExactMatch { get; set; }

        /// <summary>
        /// Represents the position of the match within the sanitized string.
        /// This property is only applicable when ExactMatch is set to true.
        /// A lower value indicates a match that occurs earlier in the string.
        /// </summary>
        [Required]
        public int Index { get; set; }

        /// <summary>
        /// Represents the similarity measure between the sanitized query and the sanitized matched result.
        /// This may be the sorensen-dice distance or the tag weight when comparing tags for a series.
        /// A lower value indicates a more similar match.
        /// </summary>
        [Required]
        public double Distance { get; set; }

        /// <summary>
        /// Represents the absolute difference in length between the sanitized query and the sanitized matched result.
        /// A lower value indicates a match with a more similar length to the query.
        /// </summary>
        [Required]
        public int LengthDifference { get; set; }

        /// <summary>
        /// Contains the original matched substring from the original string.
        /// </summary>
        [Required]
        public string Match { get; set; } = string.Empty;

        public SearchResult(SeriesSearch.SearchResult<AnimeSeries> result, int userId = 0, bool randomizeImages = false, IReadOnlySet<MetadataSource>? includeDataFrom = null)
            : base(result.Result, userId, randomizeImages, includeDataFrom)
        {
            ExactMatch = result.ExactMatch;
            Index = result.Index;
            Distance = result.Distance;
            LengthDifference = result.LengthDifference;
            Match = result.Match;
        }
    }

    /// <summary>
    /// An extended model for use with the soft duplicate endpoint.
    /// </summary>
    public class WithEpisodeCount : Series
    {
        /// <summary>
        /// Number of episodes in the series which have multiple releases.
        /// </summary>
        [Required]
        public int EpisodeCount { get; set; }

        public WithEpisodeCount(int episodeCount, AnimeSeries ser, int userId = 0, IReadOnlySet<MetadataSource>? includeDataFrom = null)
            : base(ser, userId, false, includeDataFrom)
        {
            EpisodeCount = episodeCount;
        }
    }
}

/// <summary>
/// Downloaded, Watched, Total, etc
/// </summary>
public class SeriesSizes
{
    public SeriesSizes()
    {
        Hidden = 0;
        FileSources = new FileSourceCounts();
        Local = new EpisodeTypeCounts();
        Watched = new EpisodeTypeCounts();
        Missing = new ReducedEpisodeTypeCounts();
        Total = new EpisodeTypeCounts();
    }

    /// <summary>
    /// Count of hidden episodes, be it available or missing.
    /// </summary>
    [Required]
    public int Hidden { get; set; }

    /// <summary>
    /// Count of manually linked files.
    /// </summary>
    [Required]
    public int ManualLinks { get; set; }

    /// <summary>
    /// Counts of each file source type available within the local collection
    /// </summary>
    [Required]
    public FileSourceCounts FileSources { get; set; }

    /// <summary>
    /// What is downloaded and available
    /// </summary>
    [Required]
    public EpisodeTypeCounts Local { get; set; }

    /// <summary>
    /// What is local and watched.
    /// </summary>
    [Required]
    public EpisodeTypeCounts Watched { get; set; }

    /// <summary>
    /// Count of missing episodes that are not hidden.
    /// </summary>
    [Required]
    public ReducedEpisodeTypeCounts Missing { get; set; }

    /// <summary>
    /// Total count of each type
    /// </summary>
    [Required]
    public EpisodeTypeCounts Total { get; set; }

    /// <summary>
    /// Lists the count of each type of episode.
    /// </summary>
    public class ReducedEpisodeTypeCounts
    {
        [Required]
        public int Episodes { get; set; }

        [Required]
        public int Specials { get; set; }
    }

    /// <summary>
    /// Lists the count of each type of episode.
    /// </summary>
    public class EpisodeTypeCounts
    {
        [Required]
        public int Unknown { get; set; }

        [Required]
        public int Episodes { get; set; }

        [Required]
        public int Specials { get; set; }

        [Required]
        public int Credits { get; set; }

        [Required]
        public int Trailers { get; set; }

        [Required]
        public int Parodies { get; set; }

        [Required]
        public int Others { get; set; }
    }

    public class FileSourceCounts
    {
        [Required]
        public int Unknown { get; set; }

        [Required]
        public int Other { get; set; }

        [Required]
        public int TV { get; set; }

        [Required]
        public int DVD { get; set; }

        [Required]
        public int BluRay { get; set; }

        [Required]
        public int Web { get; set; }

        [Required]
        public int VHS { get; set; }

        [Required]
        public int VCD { get; set; }

        [Required]
        public int LaserDisc { get; set; }

        [Required]
        public int Camera { get; set; }
    }
}
