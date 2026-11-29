using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.API.v3.Models.AniDB;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;
using Shoko.Server.Services;
using Shoko.Server.Services.Ordering;

using TmdbEpisode = Shoko.Server.API.v3.Models.TMDB.TmdbEpisode;
using TmdbMovie = Shoko.Server.API.v3.Models.TMDB.TmdbMovie;

#pragma warning disable CS0618
namespace Shoko.Server.API.v3.Models.Shoko;

public class Episode : BaseModel
{
    /// <summary>
    /// The relevant IDs for the Episode: Shoko, AniDB, TMDB and every linked source.
    /// </summary>
    [Required]
    public EpisodeIDs IDs { get; set; }

    /// <summary>
    /// Indicates that the episode have a custom name set.
    /// </summary>
    [Required]
    public bool HasCustomName { get; set; }

    /// <summary>
    /// Preferred episode description based on the language preference.
    /// </summary>
    [Required]
    public string Description { get; set; }

    /// <summary>
    /// Indicates that the episode is marked as favorite by the user.
    /// </summary>
    [Required]
    public bool IsFavorite { get; set; }

    /// <summary>
    /// The preferred images for the episode.
    /// </summary>
    [Required]
    public Images Images { get; set; }

    /// <summary>
    /// The duration of the episode.
    /// </summary>
    [Required]
    public TimeSpan Duration { get; set; }

    /// <summary>
    /// Where to resume the next playback for the most recently watched file, if
    /// any. Otherwise `null` if no files for the episode have any resume
    /// positions.
    /// </summary>
    public TimeSpan? ResumePosition { get; set; }

    /// <summary>
    /// Total number of times the episode have been watched (till completion) by
    /// the user across all files.
    /// </summary>
    [Required]
    public int WatchCount { get; set; }

    /// <summary>
    /// Episode is marked as "ignored." Which means it won't be show up in the
    /// api unless explicitly requested, and will not count against the unwatched
    /// counts and missing counts for the series.
    /// </summary>
    [Required]
    public bool IsHidden { get; set; }

    /// <summary>
    /// The user's rating
    /// </summary>
    public Rating? UserRating { get; set; }

    /// <summary>
    /// The last watched date and time for the current user for the most
    /// recently watched file, if any. Or `null` if it is considered
    /// "unwatched."
    /// </summary>
    [JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime? Watched { get; set; }

    /// <summary>
    /// The time when the episode was created.
    /// </summary>
    [JsonConverter(typeof(IsoDateTimeConverter))]
    [Required]
    public DateTime Created { get; set; }

    /// <summary>
    /// The time when the episode was last updated,
    /// </summary>
    [JsonConverter(typeof(IsoDateTimeConverter))]
    [Required]
    public DateTime Updated { get; set; }

    /// <summary>
    /// The <see cref="Episode.AniDB"/>, if AniDB is included in the data to
    /// add.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public AnidbEpisode? AniDB { get; set; }

    /// <summary>
    /// The <see cref="TmdbData"/> entries, if TMDB is included in the data to
    /// add.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public TmdbData? TMDB { get; set; }

    /// <summary>
    /// The episodes and movies the episode is linked to on each plugin source
    /// asked for in <c>includeDataFrom</c>, keyed by the source, if any were.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<MetadataSource, LinkedEpisodeMetadata>? Sources { get; set; }

    /// <summary>
    /// Files associated with the episode, if included with the metadata.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public IEnumerable<File>? Files { get; set; }

    /// <summary>
    /// File/episode cross-references linked to the episode.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public IEnumerable<FileCrossReference.EpisodeCrossReferenceIDs>? CrossReferences { get; set; }

    /// <summary>
    /// Where each source places the special among the regular episodes of
    /// its series, by Shoko episode IDs, if <see cref="IncludeDetails.Placement"/>
    /// was asked for: AniDB by its titles first, then each linked source by
    /// its linked episode's place in its series' default ordering. Empty for
    /// a regular episode or a special no source places.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public List<Placement>? Placements { get; set; }

    public Episode(
        HttpContext context,
        AnimeEpisode episode,
        IReadOnlySet<MetadataSource>? includeDataFrom = null,
        bool includeFiles = false,
        bool includeMediaInfo = false,
        bool includeAbsolutePaths = false,
        bool withXRefs = false,
        bool includeReleaseInfo = false,
        EpisodePlacementResolver? placements = null,
        MetadataSource? placementSource = null
    )
    {
        includeDataFrom ??= new HashSet<MetadataSource>();
        var userID = context.GetUser()?.ID ?? 0;
        var episodeUserRecord = episode.GetUserRecord(userID);
        var anidbEpisode = episode.AniDB_Episode ??
            throw new NullReferenceException($"Unable to get AniDB Episode {episode.AniDB_EpisodeID} for Anime Episode {episode.AnimeEpisodeID}");
        var tmdbMovieXRefs = episode.TmdbMovieCrossReferences;
        var tmdbEpisodeXRefs = episode.TmdbEpisodeCrossReferences;
        var files = episode.VideoLocals;
        var (file, fileUserRecord) = files
            .Select(file => (file, userRecord: RepoFactory.VideoLocalUser.GetByUserAndVideoLocalID(userID, file.VideoLocalID)))
            .OrderByDescending(tuple => tuple.userRecord?.LastUpdated)
            .FirstOrDefault();
        IDs = new EpisodeIDs
        {
            ID = episode.AnimeEpisodeID,
            ParentSeries = episode.AnimeSeriesID,
            AniDB = episode.AniDB_EpisodeID,
            TvDB = tmdbEpisodeXRefs.Select(xref => xref.TmdbEpisode?.TvdbEpisodeID).WhereNotNull().Distinct().ToList(),
            IMDB = tmdbMovieXRefs
                .Select(xref => xref.TmdbMovie?.ImdbMovieID)
                .WhereNotNull()
                .Distinct()
                .ToList(),
            TMDB = new()
            {
                Episode = tmdbEpisodeXRefs
                    .Where(xref => xref.TmdbEpisodeID != 0)
                    .Select(xref => xref.TmdbEpisodeID)
                    .ToList(),
                Movie = tmdbMovieXRefs
                    .Select(xref => xref.TmdbMovieID)
                    .ToList(),
                Show = tmdbEpisodeXRefs
                    .Where(xref => xref.TmdbShowID != 0)
                    .Select(xref => xref.TmdbShowID)
                    .Distinct()
                    .ToList(),
            },
            Linked = Series.LinkedIDs([
                .. ((IShokoEpisode)episode).GetMetadataEpisodeCrossReferences(),
                .. ((IShokoEpisode)episode).GetMetadataMovieCrossReferences(),
            ]),
        };
        HasCustomName = episode.CustomTitle is not null;
        Images = ((IWithImages)episode).GetImages(new() { IsEnabled = true, IsDesired = true }).ToDto(preferredImages: true);
        Duration = file?.DurationTimeSpan ?? new TimeSpan(0, 0, anidbEpisode.LengthSeconds);
        ResumePosition = fileUserRecord?.ProgressPosition;
        Watched = episodeUserRecord?.WatchedDate?.ToUniversalTime();
        WatchCount = episodeUserRecord?.WatchedCount ?? 0;
        IsFavorite = episodeUserRecord?.IsFavorite ?? false;
        IsHidden = episode.IsHidden;
        Name = episode.Title;
        Description = episode.PreferredOverview?.Value ?? string.Empty;
        Size = files.Count;
        Created = episode.DateTimeCreated.ToUniversalTime();
        Updated = episode.DateTimeUpdated.ToUniversalTime();

        if (episodeUserRecord is { HasUserRating: true } userData)
        {
            UserRating = new()
            {
                Value = userData.UserRating.Value,
                MaxValue = 10,
                Type = "Episode",
                Source = "User"
            };
        }

        if (includeDataFrom.Contains(MetadataSource.AniDB))
            AniDB = new AnidbEpisode(anidbEpisode);
        if (LinkedMetadataHelper.GenericSources(includeDataFrom) is { Count: > 0 } sources)
            Sources = LinkedMetadataHelper.ForEpisode(ISystemService.StaticServices.GetRequiredService<IMetadataService>(), episode.AniDB_EpisodeID, sources);
        if (includeDataFrom.Contains(MetadataSource.TMDB))
            TMDB = BuildTmdbData(tmdbEpisodeXRefs, tmdbMovieXRefs);

        if (includeFiles)
            Files = files
                .Select(f => new File(context, f, false, includeReleaseInfo, includeMediaInfo, includeAbsolutePaths))
                .ToList();
        if (withXRefs)
            CrossReferences = FileCrossReference.From(episode.FileCrossReferences).FirstOrDefault()?.EpisodeIDs ?? [];
        if (placements is not null)
            Placements = Placement.From(placements, episode, placementSource);
    }

    /// <summary>
    /// Builds the TMDB episodes and movies an episode is linked to, waiting
    /// for any refresh under way and reading the refreshed data.
    /// </summary>
    private static TmdbData BuildTmdbData(
        IReadOnlyList<global::Shoko.Server.API.v3.Models.TMDB.CrossRef_AniDB_TMDB_Episode> tmdbEpisodeXRefs,
        IReadOnlyList<global::Shoko.Server.API.v3.Models.TMDB.CrossRef_AniDB_TMDB_Movie> tmdbMovieXRefs
    )
    {
        var refreshService = ISystemService.StaticServices.GetRequiredService<IMetadataRefreshService>();
        return new()
        {
            Episodes = tmdbEpisodeXRefs
                .Select(tmdbEpisodeXref =>
                {
                    var tmdbEpisode = tmdbEpisodeXref.TmdbEpisode;
                    if (tmdbEpisode is not null && refreshService.WaitForRefresh(((IEpisode)tmdbEpisode).SeriesID).GetAwaiter().GetResult())
                        tmdbEpisode = TmdbCompatibility.GetEpisode(tmdbEpisode.TmdbEpisodeID);
                    return tmdbEpisode;
                })
                .WhereNotNull()
                .GroupBy(tmdbEpisode => tmdbEpisode.TmdbShowID)
                .Select(groupBy => (TmdbShow: groupBy.First().TmdbShow!, TmdbEpisodes: groupBy.ToList()))
                .Where(tuple => tuple.TmdbShow is not null)
                .SelectMany(tuple0 =>
                    tuple0.TmdbShow.PreferredAlternateOrderingID is not { Length: > 0 } preferredOrderingID
                        ? tuple0.TmdbEpisodes.Select(tmdbEpisode => new TmdbEpisode(tuple0.TmdbShow, tmdbEpisode))
                        : tuple0.TmdbEpisodes
                            .Select(tmdbEpisode => (
                                TmdbEpisode: tmdbEpisode,
                                TmdbAlternateOrdering: tmdbEpisode.GetTmdbAlternateOrderingEpisodeById(preferredOrderingID)
                            ))
                            .Where(tuple1 => tuple1.TmdbAlternateOrdering is not null)
                            .Select(tuple1 => new TmdbEpisode(tuple0.TmdbShow, tuple1.TmdbEpisode, tuple1.TmdbAlternateOrdering)
                ))
                .ToList(),
            Movies = tmdbMovieXRefs
                .Select(tmdbMovieXref =>
                {
                    var movie = tmdbMovieXref.TmdbMovie;
                    if (movie is not null && refreshService.WaitForRefresh(movie.ID).GetAwaiter().GetResult())
                        movie = TmdbCompatibility.GetMovie(movie.TmdbMovieID);
                    return movie;
                })
                .WhereNotNull()
                .Select(tmdbMovie => new TmdbMovie(tmdbMovie))
                .ToList(),
        };
    }

    /// <summary>
    /// Makes what a request needs for <see cref="Placements"/>, once for
    /// every episode it sends, or nothing when it did not ask for them.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="include">The extra details asked for.</param>
    /// <returns>The resolver, or <c>null</c> when <see cref="IncludeDetails.Placement"/> was not asked for.</returns>
    public static EpisodePlacementResolver? PlacementResolver(HttpContext context, IReadOnlySet<IncludeDetails>? include)
        => include?.Contains(IncludeDetails.Placement) is true
            ? context.RequestServices.GetRequiredService<MetadataOrderingService>().CreatePlacementResolver()
            : null;

    /// <summary>
    /// The extra details a Shoko episode can be sent with.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum IncludeDetails
    {
        /// <summary>
        /// Where each source places a special, in <see cref="Placements"/>.
        /// </summary>
        Placement,
    }

    /// <summary>
    /// Where one source places a special among the regular episodes of its
    /// series.
    /// </summary>
    public class Placement
    {
        /// <summary>
        /// The source placing it: <c>anidb</c> for its AniDB titles, or a
        /// linked source.
        /// </summary>
        [Required]
        public required MetadataSource Source { get; init; }

        /// <summary>
        /// The Shoko episode it airs right after, or <c>null</c> when it
        /// airs first.
        /// </summary>
        public int? AirsAfterEpisodeID { get; init; }

        /// <summary>
        /// The Shoko episode it airs right before, or <c>null</c> when it
        /// airs last.
        /// </summary>
        public int? AirsBeforeEpisodeID { get; init; }

        /// <summary>
        /// Lists where each source places an episode.
        /// </summary>
        /// <param name="resolver">The request's resolver.</param>
        /// <param name="episode">The episode.</param>
        /// <param name="source">One source, or every source when <c>null</c>.</param>
        /// <returns>The placements.</returns>
        public static List<Placement> From(EpisodePlacementResolver resolver, IShokoEpisode episode, MetadataSource? source)
            =>
            [
                .. resolver.GetPlacements(episode, source).Select(placement => new Placement
                {
                    Source = placement.Source,
                    AirsAfterEpisodeID = ShokoID(placement.AirsAfterEpisodeID),
                    AirsBeforeEpisodeID = ShokoID(placement.AirsBeforeEpisodeID),
                }),
            ];

        /// <summary>
        /// The local ID of a Shoko episode.
        /// </summary>
        /// <param name="episodeID">The episode.</param>
        /// <returns>The ID, or <c>null</c>.</returns>
        private static int? ShokoID(MetadataGuid? episodeID)
            => episodeID is { } id && id.Source == MetadataSource.Shoko && int.TryParse(id.ID, out var local) ? local : null;
    }

    public class EpisodeIDs : IDs
    {
        #region Series

        /// <summary>
        /// The id of the parent <see cref="Series"/>.
        /// </summary>
        [Required]
        public int ParentSeries { get; set; }

        #endregion

        #region XRefs

        // These are useful for many things, but for clients, it is mostly auxiliary

        /// <summary>
        /// The AniDB Episode ID.
        /// </summary>
        [Required]
        public int AniDB { get; set; }

        /// <summary>
        /// The TvDB Episode IDs.
        /// </summary>
        [Required]
        public List<int> TvDB { get; set; } = [];

        /// <summary>
        /// The IMDB Movie IDs.
        /// </summary>
        [Required]
        public List<string> IMDB { get; set; } = [];

        #endregion
        /// <summary>
        /// The Movie DataBase (TMDB) Cross-Reference IDs.
        /// </summary>
        [Required]
        public TmdbEpisodeIDs TMDB { get; init; } = new();

        /// <summary>
        /// The IDs of what the episode is linked to on every source, by source.
        /// </summary>
        [Required]
        public Dictionary<MetadataSource, List<string>> Linked { get; set; } = [];

        public class TmdbEpisodeIDs
        {
            [Required]
            public List<int> Episode { get; init; } = [];

            [Required]
            public List<int> Movie { get; init; } = [];

            [Required]
            public List<int> Show { get; init; } = [];
        }
    }

    public class TmdbData
    {
        [Required]
        public IEnumerable<TmdbEpisode> Episodes { get; init; } = [];

        [Required]
        public IEnumerable<TmdbMovie> Movies { get; init; } = [];
    }

    /// <summary>
    ///   The user data for an episode.
    /// </summary>
    public class EpisodeUserData
    {
        /// <summary>
        ///   Gets the number of times the episode has been played for the user,
        ///   locally or otherwise.
        /// </summary>
        [Required]
        public int PlaybackCount { get; set; }

        /// <summary>
        ///   Gets the date and time when the episode was last played to completion,
        ///   locally or otherwise.
        /// </summary>
        [JsonConverter(typeof(IsoDateTimeConverter))]
        public DateTime? LastPlayedAt { get; set; }

        /// <summary>
        ///   Indicates that the user has marked the episode as favorite.
        /// </summary>
        [Required]
        public bool IsFavorite { get; set; }

        /// <summary>
        ///   The unique tags assigned to the episode by the user. Left out or
        ///   <c>null</c>, it is empty.
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
        public IReadOnlyList<string> UserTags { get; set; } = [];

        /// <summary>
        ///   The user rating, on a scale of 1-10 with a maximum of 1 decimal places, or <c>null</c> if unrated.
        /// </summary>
        public double? UserRating { get; set; }

        /// <summary>
        /// When the entry was last updated. Defaults to now when omitted.
        /// </summary>
        [JsonConverter(typeof(IsoDateTimeConverter))]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
        [Required]
        public DateTime LastUpdatedAt { get; set; }

        public EpisodeUserData()
        {
            PlaybackCount = 0;
            LastPlayedAt = null;
            IsFavorite = false;
            UserTags = [];
            UserRating = null;
            LastUpdatedAt = DateTime.UtcNow;
        }

        public EpisodeUserData(IEpisodeUserData userData)
        {
            PlaybackCount = userData.PlaybackCount;
            LastPlayedAt = userData.LastPlayedAt;
            IsFavorite = userData.IsFavorite;
            UserTags = userData.UserTags;
            UserRating = userData.UserRating;
            LastUpdatedAt = userData.LastUpdatedAt;
        }

        public EpisodeUserData MergeWithExisting(ShokoUser user, AnimeEpisode episode)
        {
            var userDataService = ISystemService.StaticServices.GetRequiredService<IUserDataService>();
            var userData = userDataService.SaveEpisodeUserData(episode, user, new()
            {
                IsFavorite = IsFavorite,
                UserTags = UserTags ?? [],
                UserRating = UserRating,
                LastPlayedAt = LastPlayedAt,
                LastUpdatedAt = LastUpdatedAt,
                PlaybackCount = PlaybackCount,
            }).GetAwaiter().GetResult();
            return new(userData);
        }
    }

    public static class Input
    {
        public class EpisodeTitleOverrideBody
        {
            /// <summary>
            /// New title to be set as override for the series
            /// </summary>
            [Required(AllowEmptyStrings = true)]
            public string Title { get; set; } = string.Empty;
        }
    }
}
