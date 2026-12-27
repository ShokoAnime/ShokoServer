using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Stub;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.ModelBinders;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.API.v3.Models.AniDB;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.API.v3.Models.Shoko;
using Shoko.Server.API.v3.Models.TMDB;
using Shoko.Server.API.v3.Models.TMDB.Input;
using Shoko.Server.Extensions;
using Shoko.Server.Models.AniDB;
using Shoko.Server.Models.CrossReference;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Providers.AniDB.Titles;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.AniDB;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Server;
using Shoko.Server.Services;
using Shoko.Server.Settings;
using Shoko.Server.Utilities;

#pragma warning disable CS0618 // Type or member is obsolete
namespace Shoko.Server.API.v3.Controllers;

[ApiController]
[Route("/api/v{version:apiVersion}/[controller]")]
[ApiV3]
[Authorize]
public class SeriesController(
    ISettingsProvider settingsProvider,
    ActionService _actionService,
    AnimeSeriesService _seriesService,
    AniDBTitleHelper _titleHelper,
    IVideoHashingService _videoHashingService,
    IMetadataService _metadataService,
    IMetadataLinkingService _linkingService,
    IImageManager _imageManager,
    IUserDataService _userDataService,
    IVideoReleaseService _videoReleaseService,
    IVideoRelocationService _relocationService,
    IMetadataRefreshService _metadataRefreshService,
    IMetadataProviderManager _providerManager,
    IMetadataTextManager _textManager,
    AnidbAnimeCatalog _anidbCatalog,
    IAnidbService _anidbService,
    AniDB_AnimeRepository _anidbAnime,
    AniDB_Anime_RelationRepository _anidbAnimeRelations,
    AniDB_Anime_SimilarRepository _anidbAnimeSimilar,
    AniDB_GroupStatusRepository _anidbGroupStatus,
    AniDB_EpisodeRepository _anidbEpisodes,
    AnimeEpisodeRepository _animeEpisodes,
    AnimeEpisode_UserRepository _animeEpisodeUsers,
    AnimeGroupRepository _animeGroups,
    AnimeSeriesRepository _animeSeries,
    VideoLocal_PlaceRepository _videoLocalPlaces,
    VideoLocal_UserRepository _videoLocalUsers,
    IShokoGroupManager _groupManagementService,
    FilterPresetRepository _filterPresets,
    FilterFactory _filterFactory
) : BaseController(settingsProvider)
{
    #region Return messages

    internal const string SeriesNotFoundWithSeriesID = "No Series entry for the given seriesID";

    internal const string SeriesNotFoundWithAnidbID = "No Series entry for the given anidbID";

    internal const string SeriesForbiddenForUser = "Accessing Series is not allowed for the current user";

    internal const string AnidbNotFoundForSeriesID = "No AnidbAnime entry for the given seriesID";

    internal const string AnidbNotFoundForAnidbID = "No AnidbAnime entry for the given anidbID";

    internal const string AnidbForbiddenForUser = "Accessing AnidbAnime is not allowed for the current user";

    internal const string StartSeasonOverrideNotFoundForAnidbID = "No start season override for the given anidbID";

    internal const string TmdbNotFoundForSeriesID = "No TMDB.Show entry for the given seriesID";

    internal const string TmdbForbiddenForUser = "Accessing TMDB.Show is not allowed for the current user";

    internal const string TmdbLinkNotFoundForSeriesID = "No TMDB entry for the given seriesID";

    #endregion

    #region Metadata

    #region Shoko

    /// <summary>
    /// Get a paginated list of all <see cref="Series"/> available to the current <see cref="User"/>.
    /// </summary>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <param name="startsWith">Search only for series with a main title that start with the given query.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <returns></returns>
    [HttpGet]
    public ActionResult<ListResult<Series>> GetAllSeries(
        [FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] string startsWith = "",
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null)
    {
        var user = User;
        return _animeSeries.GetAll()
            .Select(series => (series, title: series.Title, sortTitle: series.SortTitle.Value))
            .Where(tuple =>
            {
                var (series, title, sortTitle) = tuple;
                if (!string.IsNullOrEmpty(startsWith) && !title.StartsWith(startsWith, StringComparison.OrdinalIgnoreCase) && !sortTitle.StartsWith(startsWith, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return user.AllowedSeries(series);
            })
            .OrderBy(a => a.sortTitle)
            .ThenBy(a => a.series.AniDB_ID)
            .ToListResult(tuple => new Series(tuple.series, user.ID, includeDataFrom: includeDataFrom), page, pageSize);
    }

    /// <summary>
    /// Get the series with ID
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="randomImages">Randomize images shown for the <see cref="Series"/>.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <returns></returns>
    [HttpGet("{seriesID}")]
    public ActionResult<Series> GetSeries([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromQuery] bool randomImages = false,
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        return new Series(series, User.ID, randomImages, includeDataFrom);
    }

    /// <summary>
    /// Delete a Series
    /// </summary>
    /// <param name="seriesID">The ID of the Series</param>
    /// <param name="deleteFiles">Whether to delete all the files in the series from the disk.</param>
    /// <param name="completelyRemove">Removes all records relating to the series. Use with caution, as you may get banned if it's abused.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpDelete("{seriesID}")]
    public async Task<ActionResult> DeleteSeries([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromQuery] bool deleteFiles = false, [FromQuery] bool completelyRemove = false)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        await _metadataService.DeleteShokoSeries(series, deleteFiles, purgeAnidbAnime: completelyRemove);

        return Ok();
    }

    /// <summary>
    /// Override the title of a Series
    /// </summary>
    /// <param name="seriesID">The ID of the Series</param>
    /// <param name="body"></param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/OverrideTitle")]
    public ActionResult OverrideSeriesTitle([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Series.Input.TitleOverrideBody body)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        _textManager.SetCustomTitle(((IMetadata)series).ID, body.Title);

        return Ok();
    }

    /// <summary>
    /// Get the auto-matching settings for the series.
    /// </summary>
    /// <param name="seriesID"></param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpGet("{seriesID}/AutoMatchSettings")]
    public ActionResult<Series.AutoMatchSettings> GetAutoMatchSettingsBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return new Series.AutoMatchSettings(series, _linkingService);
    }

    /// <summary>
    /// Patch the auto-matching settings in the v3 model and merge it back into
    /// the database model.
    /// </summary>
    /// <param name="seriesID"></param>
    /// <param name="patchDocument"></param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPatch("{seriesID}/AutoMatchSettings")]
    public ActionResult<Series.AutoMatchSettings> PatchAutoMatchSettingsBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromBody] JsonPatchDocument<Series.AutoMatchSettings> patchDocument)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        // Source keys are checked first, since JSON Patch would otherwise
        // take any valid text as a source.
        if (!MetadataSourcePatchKeys.Validate(patchDocument, ModelState))
            return ValidationProblem(ModelState);

        var autoMatchSettings = new Series.AutoMatchSettings(series, _linkingService);
        patchDocument.ApplyTo(autoMatchSettings, ModelState);
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        return autoMatchSettings.MergeWithExisting(series, _linkingService);
    }

    /// <summary>
    /// Replace the auto-matching settings with the representation sent from the
    /// client.
    /// </summary>
    /// <param name="seriesID"></param>
    /// <param name="autoMatchSettings"></param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPut("{seriesID}/AutoMatchSettings")]
    public ActionResult<Series.AutoMatchSettings> PutAutoMatchSettingsBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromBody] Series.AutoMatchSettings autoMatchSettings)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return autoMatchSettings.MergeWithExisting(series, _linkingService);
    }

    #region User Data

    /// <summary>
    /// Return the user stats for the series with the given <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko series ID</param>
    /// <returns>The user stats if found.</returns>
    [HttpGet("{seriesID}/UserData")]
    public ActionResult<Series.SeriesUserData> GetSeriesUserData([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        var user = HttpContext.GetUser();
        var userData = _userDataService.GetSeriesUserData(series, user);
        return new Series.SeriesUserData(userData);
    }

    /// <summary>
    /// Put a <see cref="Series.SeriesUserData"/> object down for the <see cref="Series"/> with the given <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko series ID</param>
    /// <param name="seriesUserStats">The new and/or update series stats to put for the series.</param>
    /// <returns>The new and/or updated user stats.</returns>
    [HttpPut("{seriesID}/UserData")]
    public ActionResult<Series.SeriesUserData> PutSeriesUserData([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromBody] Series.SeriesUserData seriesUserStats)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        // Get the user data.
        var user = HttpContext.GetUser();

        // Merge with the existing entry and return an updated version of the stats.
        return seriesUserStats.MergeWithExisting(user, series);
    }

    /// <summary>
    /// Patch a <see cref="Series.SeriesUserData"/> object down for the <see cref="Series"/> with the given <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko series ID</param>
    /// <param name="patchDocument">The JSON patch document to apply to the existing <see cref="Series.SeriesUserData"/>.</param>
    /// <returns>The new and/or updated user stats.</returns>
    [HttpPatch("{seriesID}/UserData")]
    public ActionResult<Series.SeriesUserData> PatchSeriesUserData([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromBody] JsonPatchDocument<Series.SeriesUserData> patchDocument)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        // Get the user data.
        var user = HttpContext.GetUser();
        var userData = _userDataService.GetSeriesUserData(series, user);

        // Patch the body with the existing model.
        var body = new Series.SeriesUserData(userData);
        patchDocument.ApplyTo(body, ModelState);
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        // Merge with the existing entry and return an updated version of the stats.
        return body.MergeWithExisting(user, series);
    }

    #endregion

    /// <summary>
    /// Get all relations to series available in the local database for series with ID
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/Relations")]
    public ActionResult<List<SeriesRelation>> GetShokoRelationsBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        // TODO: Replace with a more generic implementation capable of supplying relations from more than just AniDB.
        return _anidbAnimeRelations.GetByAnimeID(series.AniDB_ID).OfType<IRelatedMetadata>()
            .Concat(_anidbAnimeRelations.GetByRelatedAnimeID(series.AniDB_ID).OfType<IRelatedMetadata>().Select(a => a.Reversed))
            .Distinct()
            .Select(relation => (relation, relatedSeries: _animeSeries.GetByAnimeID(relation.RelatedID.GetNumericID<int>())))
            .Where(tuple => tuple.relatedSeries is not null)
            .OrderBy(tuple => tuple.relation.BaseID)
            .ThenBy(tuple => tuple.relation.RelatedID)
            .ThenBy(tuple => tuple.relation.RelationType)
            .Select(tuple => new SeriesRelation(tuple.relation, series, tuple.relatedSeries))
            .ToList();
    }

    /// <summary>
    /// Get a paginated list of <see cref="Series"/> without local files, available to the current <see cref="User"/>.
    /// </summary>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <param name="search">An optional search query to filter series based on their titles.</param>
    /// <param name="fuzzy">Indicates that fuzzy-matching should be used for the search query.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <returns></returns>
    [HttpGet("WithoutFiles")]
    public ActionResult<ListResult<Series>> GetSeriesWithoutFiles(
        [FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] string? search = null,
        [FromQuery] bool fuzzy = true,
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null)
    {
        var user = User;
        var query = _animeSeries.GetAll()
            .Where(series => user.AllowedSeries(series) && series.VideoLocals.Count == 0);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var languages = SettingsProvider.GetSettings()
                .Language.SeriesTitleLanguageOrder
                .Select(lang => lang.GetTitleLanguage())
                .Concat([TitleLanguage.English, TitleLanguage.Romaji])
                .ToHashSet();
            return query
                .Search(
                    search,
                    series => series.Titles
                        .Where(title => languages.Contains(title.Language))
                        .Select(title => title.Value)
                        .Distinct()
                        .ToList(),
                    fuzzy
                )
                .ToListResult(searchResult => new Series(searchResult.Result, User.ID, includeDataFrom: includeDataFrom), page, pageSize);
        }
        return query
            .OrderBy(series => series.SortTitle.Value)
            .ThenBy(series => series.AniDB_ID)
            .ToListResult(series => new Series(series, User.ID, includeDataFrom: includeDataFrom), page, pageSize);
    }

    /// <summary>
    /// Get a paginated list of <see cref="Series"/> with manually linked local files, available to the current <see cref="User"/>.
    /// </summary>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <param name="search">An optional search query to filter series based on their titles.</param>
    /// <param name="fuzzy">Indicates that fuzzy-matching should be used for the search query.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <returns></returns>
    [HttpGet("WithManuallyLinkedFiles")]
    public ActionResult<ListResult<Series>> GetSeriesWithManuallyLinkedFiles(
        [FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] string? search = null,
        [FromQuery] bool fuzzy = true,
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null)
    {
        var user = User;
        var query = _animeSeries.GetAll()
            .Where(series => user.AllowedSeries(series) && series.FileCrossReferences.Any(xref => xref.IsManuallyLinked));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var languages = SettingsProvider.GetSettings()
                .Language.SeriesTitleLanguageOrder
                .Select(lang => lang.GetTitleLanguage())
                .Concat([TitleLanguage.English, TitleLanguage.Romaji])
                .ToHashSet();
            return query
                .Search(
                    search,
                    series => series.Titles
                        .Where(title => languages.Contains(title.Language))
                        .Select(title => title.Value)
                        .Distinct()
                        .ToList(),
                    fuzzy
                )
                .ToListResult(searchResult => new Series(searchResult.Result, User.ID, includeDataFrom: includeDataFrom), page, pageSize);
        }
        return query
            .OrderBy(series => series.SortTitle.Value)
            .ThenBy(series => series.AniDB_ID)
            .ToListResult(series => new Series(series, User.ID, includeDataFrom: includeDataFrom), page, pageSize);
    }

    #endregion

    #region AniDB

    /// <summary>
    /// Get a paginated list of the cached <see cref="AnidbAnime"/> available to
    /// the current <see cref="User"/>, in the collection or not. Every filter
    /// is optional. The season view's anime, with what its cards show, are at
    /// <c>/api/v3/AiringSchedule/Season/{year}/{season}</c>.
    /// </summary>
    /// <param name="pageSize">The page size, or <c>0</c> for every anime.</param>
    /// <param name="page">The page index.</param>
    /// <param name="startsWith">Only anime whose preferred title starts with the given query.</param>
    /// <param name="seasons">Only anime in any of these seasons, comma-separated as <c>{Season} {Year}</c>, like <c>Fall 2026,Winter 2027</c>. An anime starts in the season of its first regular episode, where seasons are whole weeks starting with the week of their first day less a lead-in of four weeks for TV and one for the rest; a lone premiere up to two weeks before a season with the run going on in it starts there, and five or more episodes released together with nothing for four weeks take no lead-in. After that, it is in every calendar quarter holding one of its dated regular episodes, up to the fourth from the end once it has an end date, and without dated regular episodes in its start season alone. A season after the one following the season under way matches nothing.</param>
    /// <param name="type">Only anime of these types, comma-separated.</param>
    /// <param name="inCollection">Whether to include the anime with a Shoko series: <c>true</c> for every anime, <c>only</c> for those with one, <c>false</c> for those without.</param>
    /// <param name="includeRestricted">Whether to include restricted anime. The user's own restrictions apply on top.</param>
    /// <param name="filterID">Only the anime of the Shoko series passing this stored filter, for the current user. Anime not in the collection are left out, and with a sorting expression the anime come in the filter's order.</param>
    /// <param name="orderBy">The order. Defaults to <c>AirDate</c> with <paramref name="seasons"/>, else to <c>Title</c>. Ignored when the filter has a sorting expression.</param>
    /// <returns>The anime.</returns>
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    [HttpGet("AniDB")]
    public ActionResult<ListResult<AnidbAnime>> GetAllAnime(
        [FromQuery, Range(0, 250)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] string startsWith = "",
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<SeasonWithYear>? seasons = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<AnimeType>? type = null,
        [FromQuery] IncludeOnlyFilter inCollection = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter includeRestricted = IncludeOnlyFilter.False,
        [FromQuery, Range(1, int.MaxValue)] int? filterID = null,
        [FromQuery] AnidbAnimeListOrder? orderBy = null
    )
    {
        FilterPreset? filter = null;
        if (filterID is { } id && (filter = _filterPresets.GetByID(id)) is null)
            return NotFound(FilterController.FilterNotFound);

        return ListAnime(pageSize, page, startsWith, seasons, type, inCollection, includeRestricted, filter, orderBy);
    }

    /// <summary>
    /// Get the anime of <c>GET /api/v3/Series/AniDB</c> for only the Shoko
    /// series passing the filter sent in the body.
    /// </summary>
    /// <remarks>
    /// The filter is evaluated once for the current user, and anime not in
    /// the collection are left out. With a sorting expression, the anime come
    /// in the filter's order.
    /// </remarks>
    /// <param name="body">The filter, as <c>POST /api/v3/Filter/Preview/Series</c> takes it.</param>
    /// <param name="pageSize">The page size, or <c>0</c> for every anime.</param>
    /// <param name="page">The page index.</param>
    /// <param name="startsWith">Only anime whose preferred title starts with the given query.</param>
    /// <param name="seasons">Only anime in any of these seasons, comma-separated as <c>{Season} {Year}</c>, like <c>Fall 2026,Winter 2027</c>, by the rule of <c>GET /api/v3/Series/AniDB</c>.</param>
    /// <param name="type">Only anime of these types, comma-separated.</param>
    /// <param name="inCollection">Whether to include the anime with a Shoko series: <c>true</c> for every anime, <c>only</c> for those with one, <c>false</c> for those without.</param>
    /// <param name="includeRestricted">Whether to include restricted anime. The user's own restrictions apply on top.</param>
    /// <param name="orderBy">The order. Defaults to <c>AirDate</c> with <paramref name="seasons"/>, else to <c>Title</c>. Ignored when the filter has a sorting expression.</param>
    /// <returns>The anime.</returns>
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [HttpPost("AniDB")]
    public ActionResult<ListResult<AnidbAnime>> GetAllAnimeWithFilter(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Filter.Input.CreateOrUpdateFilterBody body,
        [FromQuery, Range(0, 250)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] string startsWith = "",
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<SeasonWithYear>? seasons = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<AnimeType>? type = null,
        [FromQuery] IncludeOnlyFilter inCollection = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter includeRestricted = IncludeOnlyFilter.False,
        [FromQuery] AnidbAnimeListOrder? orderBy = null
    )
    {
        var filter = _filterFactory.GetFilterPreset(body, ModelState);
        if (!ModelState.IsValid || filter is null)
            return ValidationProblem(ModelState);

        return ListAnime(pageSize, page, startsWith, seasons, type, inCollection, includeRestricted, filter, orderBy);
    }

    /// <summary>
    /// Lists a page of the cached AniDB anime for the catalogue routes.
    /// </summary>
    /// <param name="pageSize">The page size, or <c>0</c> for every anime.</param>
    /// <param name="page">The page index.</param>
    /// <param name="startsWith">Only anime whose preferred title starts with this.</param>
    /// <param name="seasons">Only anime in any of these seasons.</param>
    /// <param name="type">Only anime of these types.</param>
    /// <param name="inCollection">Whether to include the anime with a Shoko series.</param>
    /// <param name="includeRestricted">Whether to include restricted anime.</param>
    /// <param name="filter">Only the anime of the Shoko series this filter passes, if any.</param>
    /// <param name="orderBy">The order, if any.</param>
    /// <returns>The page, or a validation problem for a bad season.</returns>
    private ActionResult<ListResult<AnidbAnime>> ListAnime(
        int pageSize,
        int page,
        string startsWith,
        HashSet<SeasonWithYear>? seasons,
        HashSet<AnimeType>? type,
        IncludeOnlyFilter inCollection,
        IncludeOnlyFilter includeRestricted,
        FilterPreset? filter,
        AnidbAnimeListOrder? orderBy
    )
    {
        // The comma-delimited binder drops what it cannot read, which would
        // quietly widen the list, so a bad season is refused instead.
        var invalidSeasons = Request.Query[nameof(seasons)]
            .SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(value => !SeasonWithYear.TryParse(value, out _))
            .ToList();
        if (invalidSeasons.Count > 0)
        {
            ModelState.AddModelError(nameof(seasons), $"Invalid season(s) {string.Join(", ", invalidSeasons.Select(value => $"\"{value}\""))}; use \"{{Season}} {{Year}}\", like \"Fall 2026\".");
            return ValidationProblem(ModelState);
        }

        var options = new AnidbAnimeListOptions
        {
            TitlePrefix = startsWith,
            Seasons = seasons is null ? null : [.. seasons.Select(season => (season.Year, season.AnimeSeason))],
            Types = type,
            InCollection = inCollection.InclusionFilter,
            IncludeRestricted = includeRestricted.InclusionFilter,
            Filter = filter,
            User = User,
            OrderBy = orderBy,
        };
        var entries = _anidbCatalog.GetAnime(options);
        var pageEntries = pageSize <= 0 ? entries : entries.Skip(pageSize * (page - 1)).Take(pageSize).ToList();
        return new ListResult<AnidbAnime>
        {
            Total = entries.Count,
            List = [.. pageEntries.Select(entry => new AnidbAnime(entry.Anime, entry.Series))],
        };
    }

    /// <summary>
    /// Get a paginated list of all AniDB <see cref="SeriesRelation"/>s.
    /// </summary>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <returns></returns>
    [HttpGet("AniDB/Relations")]
    public ActionResult<ListResult<SeriesRelation>> GetAnidbRelations([FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1)
    {
        return _anidbAnimeRelations.GetAll()
            .OfType<IRelatedMetadata>()
            .SelectMany<IRelatedMetadata, IRelatedMetadata>(a => [a, a.Reversed])
            .Distinct()
            .OrderBy(a => a.BaseID)
            .ThenBy(a => a.RelatedID)
            .ThenBy(a => a.RelationType)
            .ToListResult(relation => new SeriesRelation(relation), page, pageSize);
    }

    /// <summary>
    /// Get AniDB Info for series with ID
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/AniDB")]
    public ActionResult<AnidbAnime> GetSeriesAnidbBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return InternalError(AnidbNotFoundForSeriesID);
        }

        return new AnidbAnime(anidb, series);
    }

    /// <summary>
    /// Get all similar <see cref="AnidbAnime"/> entries for the <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/AniDB/Similar")]
    public ActionResult<List<AnidbAnime>> GetAnidbSimilarBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return InternalError(AnidbNotFoundForSeriesID);
        }

        return _anidbAnimeSimilar.GetByAnimeID(anidb.AnimeID)
            .Where(similar => !IsHiddenAnime(similar.SimilarAnimeID))
            .Select(similar => new AnidbAnime(similar))
            .ToList();
    }

    /// <summary>
    /// Get everything the linked sources suggest to someone looking at
    /// the <paramref name="seriesID"/>, best first within each source.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="source">Optional. Only suggestions from this provider.</param>
    /// <param name="kind">Optional. Only recommendations, or only similar titles.</param>
    /// <param name="onlyInCollection">Only suggestions pointing at a series in the collection.</param>
    /// <returns>The suggestions.</returns>
    [HttpGet("{seriesID}/Suggested")]
    public ActionResult<List<SeriesSuggestion>> GetSuggestedBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] MetadataSource? source = null,
        [FromQuery] SuggestionKind? kind = null,
        [FromQuery] bool onlyInCollection = false
    )
        => GetSuggestionsForSeries(seriesID, reverse: false, source, kind, onlyInCollection);

    /// <summary>
    /// Get the entries that suggest the <paramref name="seriesID"/>, which is
    /// the same set read from the other end.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="source">Optional. Only suggestions from this provider.</param>
    /// <param name="kind">Optional. Only recommendations, or only similar titles.</param>
    /// <param name="onlyInCollection">Only suggestions made by a series in the collection.</param>
    /// <returns>The suggestions.</returns>
    [HttpGet("{seriesID}/SuggestedBy")]
    public ActionResult<List<SeriesSuggestion>> GetSuggestedByForSeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] MetadataSource? source = null,
        [FromQuery] SuggestionKind? kind = null,
        [FromQuery] bool onlyInCollection = false
    )
        => GetSuggestionsForSeries(seriesID, reverse: true, source, kind, onlyInCollection);

    private ActionResult<List<SeriesSuggestion>> GetSuggestionsForSeries(int seriesID, bool reverse, MetadataSource? source, SuggestionKind? kind, bool onlyInCollection)
    {
        if (_animeSeries.GetByID(seriesID) is not { } series)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var suggestions = new List<SeriesSuggestion>();
        if (source is null || source == MetadataSource.AniDB)
            suggestions.AddRange(GetAnidbSuggestions(series.AniDB_ID, reverse));

        if (source is null || source == MetadataSource.TMDB)
        {
            suggestions.AddRange(GetTmdbSuggestions(series, MetadataEntityType.Series, reverse));
            suggestions.AddRange(GetTmdbSuggestions(series, MetadataEntityType.Movie, reverse));
        }

        // Every other source's suggestions are read off the entries the series
        // is linked to.
        suggestions.AddRange(GetLinkedEntrySuggestions(series, source, reverse));

        return FilterSuggestions(suggestions, reverse, kind, onlyInCollection);
    }

    /// <summary>
    /// Get the shows TMDB suggests for the shows linked to the
    /// <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="kind">Optional. Only recommendations, or only similar titles.</param>
    /// <param name="onlyInCollection">Only suggestions pointing at a series in the collection.</param>
    /// <returns>The suggestions.</returns>
    [HttpGet("{seriesID}/TMDB/Show/Suggested")]
    public ActionResult<List<SeriesSuggestion>> GetTmdbShowSuggestedBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] SuggestionKind? kind = null,
        [FromQuery] bool onlyInCollection = false
    )
        => GetTmdbSuggestionsForSeries(seriesID, MetadataEntityType.Series, reverse: false, kind, onlyInCollection);

    /// <summary>
    /// Get the shows whose TMDB suggestions point at the shows linked to the
    /// <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="kind">Optional. Only recommendations, or only similar titles.</param>
    /// <param name="onlyInCollection">Only suggestions made by a series in the collection.</param>
    /// <returns>The suggestions.</returns>
    [HttpGet("{seriesID}/TMDB/Show/SuggestedBy")]
    public ActionResult<List<SeriesSuggestion>> GetTmdbShowSuggestedByForSeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] SuggestionKind? kind = null,
        [FromQuery] bool onlyInCollection = false
    )
        => GetTmdbSuggestionsForSeries(seriesID, MetadataEntityType.Series, reverse: true, kind, onlyInCollection);

    /// <summary>
    /// Get the movies TMDB suggests for the movies linked to the
    /// <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="kind">Optional. Only recommendations, or only similar titles.</param>
    /// <param name="onlyInCollection">Only suggestions pointing at a series in the collection.</param>
    /// <returns>The suggestions.</returns>
    [HttpGet("{seriesID}/TMDB/Movie/Suggested")]
    public ActionResult<List<SeriesSuggestion>> GetTmdbMovieSuggestedBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] SuggestionKind? kind = null,
        [FromQuery] bool onlyInCollection = false
    )
        => GetTmdbSuggestionsForSeries(seriesID, MetadataEntityType.Movie, reverse: false, kind, onlyInCollection);

    /// <summary>
    /// Get the movies whose TMDB suggestions point at the movies linked to the
    /// <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="kind">Optional. Only recommendations, or only similar titles.</param>
    /// <param name="onlyInCollection">Only suggestions made by a series in the collection.</param>
    /// <returns>The suggestions.</returns>
    [HttpGet("{seriesID}/TMDB/Movie/SuggestedBy")]
    public ActionResult<List<SeriesSuggestion>> GetTmdbMovieSuggestedByForSeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] SuggestionKind? kind = null,
        [FromQuery] bool onlyInCollection = false
    )
        => GetTmdbSuggestionsForSeries(seriesID, MetadataEntityType.Movie, reverse: true, kind, onlyInCollection);

    private ActionResult<List<SeriesSuggestion>> GetTmdbSuggestionsForSeries(int seriesID, MetadataEntityType entityType, bool reverse, SuggestionKind? kind, bool onlyInCollection)
    {
        if (_animeSeries.GetByID(seriesID) is not { } series)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return FilterSuggestions(GetTmdbSuggestions(series, entityType, reverse), reverse, kind, onlyInCollection);
    }

    private List<SeriesSuggestion> GetAnidbSuggestions(int anidbAnimeID, bool reverse)
        => (reverse ? _anidbAnimeSimilar.GetBySimilarAnimeID(anidbAnimeID) : _anidbAnimeSimilar.GetByAnimeID(anidbAnimeID))
            .Select(suggestion => new SeriesSuggestion(suggestion))
            .ToList();

    private List<SeriesSuggestion> GetTmdbSuggestions(AnimeSeries series, MetadataEntityType entityType, bool reverse)
    {
        var entries = entityType == MetadataEntityType.Movie
            ? series.TmdbMovieCrossReferences.Select(xref => TmdbMovieEntry(xref.TmdbMovieID)).Distinct()
            : series.TmdbShowCrossReferences.Select(xref => TmdbShowEntry(xref.TmdbShowID)).Distinct();
        return entries
            .SelectMany(entry => TmdbCompatibility.GetSuggestions(entry, reverse))
            .Select(suggestion => new SeriesSuggestion(suggestion.Suggestion) { Order = suggestion.Order })
            .ToList();
    }

    private static List<SeriesSuggestion> GetLinkedEntrySuggestions(AnimeSeries series, MetadataSource? source, bool reverse)
        => series.LinkedSeries
            .Where(entry => entry.Source != MetadataSource.AniDB && entry.Source != MetadataSource.TMDB && (source is null || entry.Source == source))
            .SelectMany(entry => reverse ? entry.SuggestedBy : entry.Suggestions)
            .Select(suggestion => new SeriesSuggestion(suggestion))
            .ToList();

    /// <summary>
    ///   Drops the suggestions the caller asked not to see, and the ones
    ///   pointing at a series they are not allowed to see. A suggestion
    ///   pointing outside the collection has nothing to check.
    /// </summary>
    /// <param name="suggestions">The suggestions.</param>
    /// <param name="reverse">Which end is the other one.</param>
    /// <param name="kind">Optional. Only this kind.</param>
    /// <param name="onlyInCollection">Drop suggestions whose other end is not in the collection.</param>
    /// <returns>The suggestions that survive.</returns>
    private List<SeriesSuggestion> FilterSuggestions(List<SeriesSuggestion> suggestions, bool reverse, SuggestionKind? kind, bool onlyInCollection)
        => suggestions
            .Where(suggestion =>
            {
                if (kind is not null && suggestion.Kind != kind)
                    return false;

                var otherEnd = reverse ? suggestion.IDs : suggestion.SuggestedIDs;
                if (otherEnd.Shoko is not { } shokoID)
                    return !onlyInCollection;

                return _animeSeries.GetByID(shokoID) is { } otherSeries && User.AllowedSeries(otherSeries);
            })
            .ToList();

    /// <summary>
    /// Get all similar <see cref="AnidbAnime"/> entries for the <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/AniDB/Related")]
    public ActionResult<List<AnidbAnime>> GetAnidbRelatedBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return InternalError(AnidbNotFoundForSeriesID);
        }

        return _anidbAnimeRelations.GetByAnimeID(anidb.AnimeID).Where(relation => !IsHiddenAnime(relation.RelatedAnimeID)).OfType<IRelatedMetadata>()
            .Concat(_anidbAnimeRelations.GetByRelatedAnimeID(anidb.AnimeID).Where(relation => !IsHiddenAnime(relation.AnimeID)).OfType<IRelatedMetadata>().Select(a => a.Reversed))
            .Distinct()
            .OrderBy(a => a.BaseID)
            .ThenBy(a => a.RelatedID)
            .ThenBy(a => a.RelationType)
            .Select(relation => new AnidbAnime(relation))
            .ToList();
    }

    /// <summary>
    /// Get all AniDB relations for the <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/AniDB/Relations")]
    public ActionResult<List<SeriesRelation>> GetAnidbRelationsBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return InternalError(AnidbNotFoundForSeriesID);
        }

        return _anidbAnimeRelations.GetByAnimeID(anidb.AnimeID).Where(relation => !IsHiddenAnime(relation.RelatedAnimeID)).OfType<IRelatedMetadata>()
            .Concat(_anidbAnimeRelations.GetByRelatedAnimeID(anidb.AnimeID).Where(relation => !IsHiddenAnime(relation.AnimeID)).OfType<IRelatedMetadata>().Select(a => a.Reversed))
            .Distinct()
            .OrderBy(a => a.BaseID)
            .ThenBy(a => a.RelatedID)
            .ThenBy(a => a.RelationType)
            .Select(relation => new SeriesRelation(relation, series))
            .ToList();
    }

    /// <summary>
    ///   Get all <see cref="AnidbReleaseGroupStatus"/> entries for the
    ///   <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">
    ///   Shoko ID
    /// </param>
    [HttpGet("{seriesID}/AniDB/ReleaseGroupStatus")]
    public ActionResult<List<AnidbReleaseGroupStatus>> GetAnidbReleaseGroupStatusBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return InternalError(AnidbNotFoundForSeriesID);
        }

        return _anidbGroupStatus.GetByAnimeID(anidb.AnimeID)
            .OrderBy(status => status.GroupID)
            .Select(status => new AnidbReleaseGroupStatus(status))
            .ToList();
    }

    #region Recommended For You

    /// <summary>
    /// Gets anidb recommendation for the user.
    /// </summary>
    /// <param name="pageSize">Limits the number of results per page. Set to 0 to disable the limit.</param>
    /// <param name="page">Page number.</param>
    /// <param name="showAll">If enabled will show recommendations across all the anidb available in Shoko, if disabled will only show for the user's collection.</param>
    /// <param name="includeRestricted">Include restricted (H) series.</param>
    /// <param name="startDate">Start date to use if recommending for a watch period. Only setting the <paramref name="startDate"/> and not <paramref name="endDate"/> will result in using the watch history from the start date to the present date.</param>
    /// <param name="endDate">End date to use if recommending for a watch period.</param>
    /// <param name="approval">Minimum approval percentage for similar anime.</param>
    /// <returns></returns>
    [HttpGet("AniDB/RecommendedForYou")]
    public ActionResult<ListResult<AnidbAnimeRecommendedForYou>> GetAnimeRecommendedForYou(
        [FromQuery, Range(0, 100)] int pageSize = 30,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] bool showAll = false,
        [FromQuery] bool includeRestricted = false,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null,
        [FromQuery, Range(0, 1)] double? approval = null
    )
    {
        startDate = startDate?.ToLocalTime();
        endDate = endDate?.ToLocalTime();
        if (startDate.HasValue && !endDate.HasValue)
            endDate = DateTime.Now;

        if (endDate.HasValue && !startDate.HasValue)
            ModelState.AddModelError(nameof(startDate), "Missing start date.");

        if (startDate.HasValue)
        {
            if (endDate!.Value > DateTime.Now)
                ModelState.AddModelError(nameof(endDate), "End date cannot be set into the future.");

            if (startDate.Value > endDate.Value)
                ModelState.AddModelError(nameof(startDate), "Start date cannot be newer than the end date.");
        }

        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var user = User;
        var watchedAnimeList = GetWatchedAnimeForPeriod(user, includeRestricted, startDate, endDate);
        var unwatchedAnimeDict = GetUnwatchedAnime(user, showAll,
            includeRestricted, !startDate.HasValue && !endDate.HasValue ? watchedAnimeList : null);
        return watchedAnimeList
            .SelectMany(anime =>
            {
                if (approval.HasValue)
                {
                    return anime.SimilarAnime.Where(similar =>
                        unwatchedAnimeDict.ContainsKey(similar.SimilarAnimeID) &&
                        (double)similar.Approval / similar.Total >= approval.Value);
                }

                return anime.SimilarAnime
                    .Where(similar => unwatchedAnimeDict.ContainsKey(similar.SimilarAnimeID));
            })
            .GroupBy(anime => anime.SimilarAnimeID)
            .Select(similarTo =>
            {
                var (anime, series) = unwatchedAnimeDict[similarTo.Key];
                var similarToCount = similarTo.Count();
                return new AnidbAnimeRecommendedForYou(new AnidbAnime(anime, series), similarToCount);
            })
            .OrderByDescending(e => e.SimilarTo)
            .ToListResult(page, pageSize);
    }

    /// <summary>
    /// Get all watched anime in a given period of time for the <paramref name="user"/>.
    /// If the <paramref name="startDate"/> and <paramref name="endDate"/>
    /// is omitted then it will return all watched anime for the <paramref name="user"/>.
    /// </summary>
    /// <param name="user">The user to get the watched anime for.</param>
    /// <param name="includeRestricted">Include restricted (H) series.</param>
    /// <param name="startDate">The start date of the period.</param>
    /// <param name="endDate">The end date of the period.</param>
    /// <returns>The watched anime for the user.</returns>
    [NonAction]
    private List<AniDB_Anime> GetWatchedAnimeForPeriod(
        ShokoUser user,
        bool includeRestricted = false,
        DateTime? startDate = null,
        DateTime? endDate = null)
    {
        startDate = startDate?.ToLocalTime();
        endDate = endDate?.ToLocalTime();
        IEnumerable<VideoLocal_User> userDataQuery = _videoLocalUsers.GetByUserID(user.ID);
        if (startDate.HasValue && endDate.HasValue)
        {
            userDataQuery = userDataQuery
                .Where(userData => userData.WatchedDate.HasValue && userData.WatchedDate.Value >= startDate.Value &&
                                   userData.WatchedDate.Value <= endDate.Value);
        }
        else
        {
            userDataQuery = userDataQuery
                .Where(userData => userData.WatchedDate.HasValue);
        }

        return userDataQuery
            .OrderByDescending(userData => userData.LastUpdated)
            .Select(userData => userData.VideoLocal)
            .WhereNotNull()
            .Select(file => file.EpisodeCrossReferences.OrderBy(xref => xref.EpisodeOrder).ThenBy(xref => xref.Percentage).FirstOrDefault())
            .WhereNotNull()
            .Select(xref => xref.AnimeEpisode)
            .WhereNotNull()
            .DistinctBy(episode => episode.AnimeSeriesID)
            .Select(episode => episode.AnimeSeries?.AniDB_Anime)
            .WhereNotNull()
            .Where(anime => user.AllowedAnime(anime) && (includeRestricted || !anime.IsRestricted))
            .ToList();
    }

    /// <summary>
    /// Get all unwatched anime for the user.
    /// </summary>
    /// <param name="user">The user to get the unwatched anime for.</param>
    /// <param name="showAll">If true will get a list of all available anime in shoko, regardless of if it's part of the user's collection or not.</param>
    /// <param name="includeRestricted">Include restricted (H) series.</param>
    /// <param name="watchedAnime">Optional. Re-use an existing list of the watched anime.</param>
    /// <returns>The unwatched anime for the user.</returns>
    [NonAction]
    private Dictionary<int, (AniDB_Anime, AnimeSeries?)> GetUnwatchedAnime(
        ShokoUser user,
        bool showAll,
        bool includeRestricted = false,
        IEnumerable<AniDB_Anime>? watchedAnime = null)
    {
        // Get all watched series (reuse if date is not set)
        var watchedSeriesSet = (watchedAnime ?? GetWatchedAnimeForPeriod(user))
            .Select(series => series.AnimeID)
            .ToHashSet();

        if (showAll)
        {
            return _anidbAnime.GetAll()
                .Where(anime => user.AllowedAnime(anime) && !watchedSeriesSet.Contains(anime.AnimeID) && (includeRestricted || !anime.IsRestricted))
                .ToDictionary<AniDB_Anime, int, (AniDB_Anime, AnimeSeries?)>(anime => anime.AnimeID,
                    anime => (anime, null));
        }

        return _animeSeries.GetAll()
            .Where(series => user.AllowedSeries(series) && !watchedSeriesSet.Contains(series.AniDB_ID))
            .Select(series => (anime: series.AniDB_Anime, series))
            .Where(tuple => tuple.anime is not null && (includeRestricted || !tuple.anime.IsRestricted))
            .ToDictionary<(AniDB_Anime? anime, AnimeSeries series), int, (AniDB_Anime, AnimeSeries?)>(tuple => tuple.anime!.AnimeID, tuple => (tuple.anime!, tuple.series));
    }

    #endregion

    /// <summary>
    /// Get AniDB Info from the AniDB ID
    /// </summary>
    /// <param name="anidbID">AniDB ID</param>
    /// <returns></returns>
    [HttpGet("AniDB/{anidbID}")]
    public ActionResult<AnidbAnime> GetSeriesAnidbByAnidbID([FromRoute] int anidbID)
    {
        var anidb = _anidbAnime.GetByAnimeID(anidbID);
        if (anidb == null)
        {
            return NotFound(AnidbNotFoundForAnidbID);
        }

        if (!User.AllowedAnime(anidb))
        {
            return Forbid(AnidbForbiddenForUser);
        }

        return new AnidbAnime(anidb);
    }

    /// <summary>
    /// Get all similar <see cref="AnidbAnime"/> entries for the <paramref name="anidbID"/>.
    /// </summary>
    /// <param name="anidbID">AniDB ID</param>
    /// <returns></returns>
    [HttpGet("AniDB/{anidbID}/Similar")]
    public ActionResult<List<AnidbAnime>> GetAnidbSimilarByAnidbID([FromRoute] int anidbID)
    {
        var anidb = _anidbAnime.GetByAnimeID(anidbID);
        if (anidb == null)
        {
            return NotFound(AnidbNotFoundForAnidbID);
        }

        if (!User.AllowedAnime(anidb))
        {
            return Forbid(AnidbForbiddenForUser);
        }

        return _anidbAnimeSimilar.GetByAnimeID(anidbID)
            .Where(similar => !IsHiddenAnime(similar.SimilarAnimeID))
            .Select(similar => new AnidbAnime(similar))
            .ToList();
    }

    /// <summary>
    /// Get all related <see cref="AnidbAnime"/> entries for the <paramref name="anidbID"/>.
    /// </summary>
    /// <param name="anidbID">AniDB ID</param>
    /// <returns></returns>
    [HttpGet("AniDB/{anidbID}/Related")]
    public ActionResult<List<AnidbAnime>> GetAnidbRelatedByAnidbID([FromRoute] int anidbID)
    {
        var anidb = _anidbAnime.GetByAnimeID(anidbID);
        if (anidb == null)
        {
            return NotFound(AnidbNotFoundForAnidbID);
        }

        if (!User.AllowedAnime(anidb))
        {
            return Forbid(AnidbForbiddenForUser);
        }

        return _anidbAnimeRelations.GetByAnimeID(anidbID)
            .Where(relation => !IsHiddenAnime(relation.RelatedAnimeID))
            .Select(relation => new AnidbAnime(relation))
            .ToList();
    }

    /// <summary>
    /// Get all anidb relations for the <paramref name="anidbID"/>.
    /// </summary>
    /// <param name="anidbID">AniDB ID</param>
    /// <returns></returns>
    [HttpGet("AniDB/{anidbID}/Relations")]
    public ActionResult<List<SeriesRelation>> GetAnidbRelationsByAnidbID([FromRoute] int anidbID)
    {
        var anidb = _anidbAnime.GetByAnimeID(anidbID);
        if (anidb == null)
        {
            return NotFound(AnidbNotFoundForAnidbID);
        }

        if (!User.AllowedAnime(anidb))
        {
            return Forbid(AnidbForbiddenForUser);
        }

        return _anidbAnimeRelations.GetByAnimeID(anidbID)
            .Select(relation => new SeriesRelation(relation))
            .ToList();
    }

    /// <summary>
    ///   Get all <see cref="AnidbReleaseGroupStatus"/> entries for the
    ///   <paramref name="anidbID"/>.
    /// </summary>
    /// <param name="anidbID">
    ///   AniDB ID
    /// </param>
    [HttpGet("AniDB/{anidbID}/ReleaseGroupStatus")]
    public ActionResult<List<AnidbReleaseGroupStatus>> GetAnidbReleaseGroupStatusByAnidbID([FromRoute] int anidbID)
    {
        var anidb = _anidbAnime.GetByAnimeID(anidbID);
        if (anidb == null)
        {
            return NotFound(AnidbNotFoundForAnidbID);
        }

        if (!User.AllowedAnime(anidb))
        {
            return Forbid(AnidbForbiddenForUser);
        }

        return _anidbGroupStatus.GetByAnimeID(anidbID)
            .OrderBy(status => status.GroupID)
            .Select(status => new AnidbReleaseGroupStatus(status))
            .ToList();
    }

    #region AniDB | Start Season

    /// <summary>
    ///   Get the season an AniDB anime starts in: the one a user set by hand,
    ///   else the one the yearly season rule works out.
    /// </summary>
    /// <remarks>
    ///   Answers for an anime not in the local cache too, when it has an
    ///   override; <c>Computed</c> is then <c>null</c>.
    /// </remarks>
    /// <param name="anidbID">AniDB anime ID.</param>
    /// <returns>The start season, or <c>404 Not Found</c> when the anime is neither cached nor overridden.</returns>
    [HttpGet("AniDB/{anidbID}/StartSeason")]
    public ActionResult<AnidbStartSeason> GetAnidbStartSeason([FromRoute] int anidbID)
    {
        var anime = _anidbAnime.GetByAnimeID(anidbID);
        if (anime is not null && !User.AllowedAnime(anime))
            return Forbid(AnidbForbiddenForUser);

        var startOverride = _anidbService.GetStartSeasonOverride(anidbID);
        if (anime is null && startOverride is null)
            return NotFound(AnidbNotFoundForAnidbID);

        return AnidbStartSeason.From(_anidbService.GetComputedStartSeason(anidbID), startOverride);
    }

    /// <summary>
    ///   Set the season an AniDB anime starts in, in place of the one the
    ///   yearly season rule works out. The seasons it carries over into are
    ///   still worked out from its episodes, from that season on.
    /// </summary>
    /// <remarks>
    ///   The anime need not be in the local cache yet; the override applies
    ///   once it is.
    /// </remarks>
    /// <param name="anidbID">AniDB anime ID.</param>
    /// <param name="body">The year, from 1900 to 9999, and the season.</param>
    /// <returns>The start season as it is now.</returns>
    [Authorize("admin")]
    [HttpPut("AniDB/{anidbID}/StartSeason")]
    public ActionResult<AnidbStartSeason> SetAnidbStartSeason([FromRoute] int anidbID, [FromBody] AnidbStartSeason.Body body)
    {
        if (anidbID <= 0)
            return ValidationProblem("The AniDB anime ID must be above 0.", nameof(anidbID));

        var startOverride = _anidbService.SetStartSeasonOverride(anidbID, body.Year!.Value, body.Season!.Value);
        return AnidbStartSeason.From(_anidbService.GetComputedStartSeason(anidbID), startOverride);
    }

    /// <summary>
    ///   Remove the start season set by hand for an AniDB anime, so the
    ///   yearly season rule applies again.
    /// </summary>
    /// <param name="anidbID">AniDB anime ID.</param>
    /// <returns><c>204 No Content</c>, or <c>404 Not Found</c> when no override was set.</returns>
    [Authorize("admin")]
    [HttpDelete("AniDB/{anidbID}/StartSeason")]
    public ActionResult RemoveAnidbStartSeason([FromRoute] int anidbID)
        => _anidbService.RemoveStartSeasonOverride(anidbID) ? NoContent() : NotFound(StartSeasonOverrideNotFoundForAnidbID);

    /// <summary>
    ///   List every start season set by hand, by AniDB anime ID, each with
    ///   the anime's preferred title when it is cached and the user may see
    ///   it.
    /// </summary>
    /// <returns>The overrides.</returns>
    [HttpGet("AniDB/StartSeason/Overrides")]
    public ActionResult<List<Models.AniDB.AnidbStartSeasonOverride>> GetAnidbStartSeasonOverrides()
        => _anidbService.GetStartSeasonOverrides()
            .Select(entry => new Models.AniDB.AnidbStartSeasonOverride(entry, _anidbCatalog.GetTitle(entry.AnidbAnimeID, User)))
            .ToList();

    /// <summary>
    ///   Export every start season set by hand as a CSV file, with the header
    ///   <c>AnidbAnimeID,Year,Season</c> and one override per line.
    /// </summary>
    /// <returns>The file.</returns>
    [HttpGet("AniDB/StartSeason/Overrides.csv")]
    [Produces("text/csv")]
    public ActionResult ExportAnidbStartSeasonOverrides()
    {
        var text = AnidbStartSeasonOverrideCsv.Export(_anidbService.GetStartSeasonOverrides());
        return File(Encoding.UTF8.GetBytes(text), "text/csv", "anidb_start_season_overrides.csv");
    }

    /// <summary>
    ///   Import start seasons from a CSV file in the export's layout, sent as
    ///   the raw <c>text/csv</c> body or as a multipart form field named
    ///   <c>file</c>.
    /// </summary>
    /// <remarks>
    ///   Each line sets one override, or leaves it alone when it is set to
    ///   that season already. An override the file leaves out is kept. A
    ///   line is rejected, with the reason, when it does not hold an AniDB
    ///   anime ID above 0, a year from 1900 to 9999 and a season by name, or
    ///   when an earlier line named the same anime; the other lines are
    ///   imported all the same.
    /// </remarks>
    /// <param name="cancellationToken">Cancels reading the file.</param>
    /// <returns>How many overrides were added, updated and left unchanged, and the rejected lines.</returns>
    [Authorize("admin")]
    [HttpPost("AniDB/StartSeason/Overrides.csv")]
    [Consumes("text/csv", "text/plain", "multipart/form-data")]
    public async Task<ActionResult<AnidbStartSeasonOverrideImportSummary>> ImportAnidbStartSeasonOverrides(CancellationToken cancellationToken = default)
    {
        string text;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            if (form.Files.GetFile("file") is not { Length: > 0 } file)
                return ValidationProblem("The form needs a non-empty file in a field named 'file'.", "file");

            using var fileReader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, true);
            text = await fileReader.ReadToEndAsync(cancellationToken);
        }
        else
        {
            using var bodyReader = new StreamReader(Request.Body, Encoding.UTF8, true);
            text = await bodyReader.ReadToEndAsync(cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(text))
            return ValidationProblem("The file cannot be empty.", "Body");

        using var reader = new StringReader(text);
        return new AnidbStartSeasonOverrideImportSummary(AnidbStartSeasonOverrideCsv.Import(reader, _anidbService));
    }

    #endregion

    /// <summary>
    /// Get a Series from the AniDB ID
    /// </summary>
    /// <param name="anidbID">AniDB ID</param>
    /// <param name="randomImages">Randomize images shown for the <see cref="Series"/>.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <returns></returns>
    [HttpGet("AniDB/{anidbID}/Series")]
    public ActionResult<Series> GetSeriesByAnidbID([FromRoute] int anidbID, [FromQuery] bool randomImages = false,
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null)
    {
        var series = _animeSeries.GetByAnimeID(anidbID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithAnidbID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        return new Series(series, User.ID, randomImages, includeDataFrom);
    }

    /// <summary>
    /// Queue a refresh of the AniDB Info for series with AniDB ID
    /// </summary>
    /// <param name="anidbID">AniDB ID</param>
    /// <param name="force">Try to forcefully retrieve updated data from AniDB if
    /// we're not banned and if the last update is outside the no-update
    /// window (configured in the settings).</param>
    /// <param name="downloadRelations">Download relations for the series</param>
    /// <param name="createSeriesEntry">Also create the Series entries if
    /// it/they do not exist</param>
    /// <param name="immediate">Try to immediately refresh the data if we're
    /// not HTTP banned.</param>
    /// <param name="cacheOnly">Only used data from the cache when performing the refresh. <paramref name="force"/> takes precedence over this option.</param>
    /// <param name="skipTmdbUpdate">Skip updating related TMDB entities after refresh.</param>
    /// <returns>True if the refresh was performed at once, otherwise false if it was queued.</returns>
    [Authorize("admin")]
    [HttpPost("AniDB/{anidbID}/Refresh")]
    public async Task<ActionResult<bool>> RefreshAniDBByAniDBID([FromRoute] int anidbID, [FromQuery] bool force = false,
        [FromQuery] bool downloadRelations = false, [FromQuery] bool? createSeriesEntry = null,
        [FromQuery] bool immediate = false, [FromQuery] bool cacheOnly = false,
        [FromQuery] bool skipTmdbUpdate = false)
    {
        if (!createSeriesEntry.HasValue)
        {
            var settings = SettingsProvider.GetSettings();
            createSeriesEntry = settings.AniDb.AutomaticallyImportSeries;
        }

        // TODO No
        return await _actionService.QueueAniDBRefresh(anidbID, force, downloadRelations,
            createSeriesEntry.Value, immediate, cacheOnly, skipTmdbUpdate);
    }

    /// <summary>
    /// Queue a refresh of the AniDB Info for series with ID
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="force">Try to forcefully retrieve updated data from AniDB if
    /// we're not banned and if the last update is outside the no-update
    /// window (configured in the settings).</param>
    /// <param name="downloadRelations">Download relations for the series</param>
    /// <param name="createSeriesEntry">Also create the Series entries if
    /// it/they do not exist</param>
    /// <param name="immediate">Try to immediately refresh the data if we're
    /// not HTTP banned.</param>
    /// <param name="cacheOnly">Only used data from the cache when performing the refresh. <paramref name="force"/> takes precedence over this option.</param>
    /// <param name="skipTmdbUpdate">Skip updating related TMDB entities after refresh.</param>
    /// <returns>True if the refresh is done, otherwise false if it was queued.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/AniDB/Refresh")]
    public async Task<ActionResult<bool>> RefreshAniDBBySeriesID([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromQuery] bool force = false,
        [FromQuery] bool downloadRelations = false, [FromQuery] bool? createSeriesEntry = null,
        [FromQuery] bool immediate = false, [FromQuery] bool cacheOnly = false, [FromQuery] bool skipTmdbUpdate = false)
    {
        if (!createSeriesEntry.HasValue)
        {
            var settings = SettingsProvider.GetSettings();
            createSeriesEntry = settings.AniDb.AutomaticallyImportSeries;
        }

        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return InternalError(AnidbNotFoundForSeriesID);
        }

        // TODO No
        return await _actionService.QueueAniDBRefresh(anidb.AnimeID, force, downloadRelations,
            createSeriesEntry.Value, immediate, cacheOnly, skipTmdbUpdate);
    }

    #endregion

    #region TMDB

    /// <summary>
    /// Automagically search for one or more matches for the Shoko Series by ID,
    /// and return every show and movie scored without linking anything, the
    /// ones an automatic search would not link saying why.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <returns>The matches, the ones linked first.</returns>
    [HttpGet("{seriesID}/TMDB/Action/AutoSearch")]
    public async Task<ActionResult<List<Search.AutoMatchResult>>> PreviewAutoMatchTMDBMoviesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var anime = series.AniDB_Anime;
        if (anime is null)
            return InternalError($"Unable to get AnidbAnime with ID {series.AniDB_ID} for Series with ID {series.AnimeSeriesID}!");

        // Reviewed by the core as a forced search (the only one run over a
        // linked anime) would review them when applying them.
        var candidates = await _linkingService.PreviewAutoLink(MetadataSource.TMDB, anime.AnimeID, HttpContext.RequestAborted);
        return candidates.Select(candidate => new Search.AutoMatchResult(candidate)).ToList();
    }

    /// <summary>
    /// Schedule an automagically search for one or more matches for the Shoko
    /// Series by ID to take place in the background.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="force">
    /// Search even when the series is already linked, left alone or TMDB does
    /// not auto-link, and replace every TMDB link it has, verified ones and
    /// episode links included, with what is taken. Left off, a series already
    /// linked is not searched.
    /// </param>
    /// <returns>
    /// No content, or <c>503 Service Unavailable</c> while TMDB is not
    /// configured.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Action/AutoSearch")]
    public async Task<ActionResult> ScheduleAutoMatchTMDBMoviesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] bool force = false
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        if (_providerManager.MetadataProviders.FirstOrDefault(info => info.Source == MetadataSource.TMDB && info.IsAutoLinker) is { Provider.IsConfigured: false } unconfigured)
            return MetadataPauseResponses.NotConfigured(unconfigured);

        await _metadataRefreshService.AutoSearch(MetadataSource.TMDB, series.AniDB_ID, force);

        return NoContent();
    }

    /// <summary>
    ///   The identifier of a TMDB show.
    /// </summary>
    /// <param name="showID">The TMDB show ID.</param>
    /// <returns>The identifier.</returns>
    private static MetadataGuid TmdbShowEntry(int showID)
        => new(MetadataSource.TMDB, MetadataEntityType.Series, showID.ToString());

    /// <summary>
    ///   The identifier of a TMDB movie.
    /// </summary>
    /// <param name="movieID">The TMDB movie ID.</param>
    /// <returns>The identifier.</returns>
    private static MetadataGuid TmdbMovieEntry(int movieID)
        => new(MetadataSource.TMDB, MetadataEntityType.Movie, movieID.ToString());

    /// <summary>
    ///   The identifier of a TMDB season, if one is given.
    /// </summary>
    /// <param name="seasonID">The TMDB season ID, or <c>null</c>.</param>
    /// <returns>The identifier, or <c>null</c>.</returns>
    private static MetadataGuid? TmdbSeasonEntry(int? seasonID)
        => seasonID is { } id ? new(MetadataSource.TMDB, MetadataEntityType.Season, id.ToString()) : null;

    /// <summary>
    ///   Wait out a running refresh or purge of a TMDB show.
    /// </summary>
    /// <param name="showID">The TMDB show ID.</param>
    /// <returns><c>true</c> when there was one, so a copy read before may be stale.</returns>
    private bool WaitForTmdbShow(int showID)
        => _metadataRefreshService.WaitForRefresh(TmdbShowEntry(showID)).GetAwaiter().GetResult();

    /// <summary>
    ///   Wait out a running refresh or purge of a TMDB movie.
    /// </summary>
    /// <param name="movieID">The TMDB movie ID.</param>
    /// <returns><c>true</c> when there was one, so a copy read before may be stale.</returns>
    private bool WaitForTmdbMovie(int movieID)
        => _metadataRefreshService.WaitForRefresh(TmdbMovieEntry(movieID)).GetAwaiter().GetResult();

    /// <summary>
    ///   A refresh of a TMDB entry somebody asked for, with its images.
    /// </summary>
    private static MetadataRefreshOptions RequestedWithImages
        => new() { DownloadImages = true, Reason = MetadataRefreshReason.Requested };

    /// <summary>
    ///   Link a TMDB show to an anime, which matches its episodes at once, as
    ///   TMDB has always done for a show linked by hand.
    /// </summary>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="showID">The TMDB show ID.</param>
    /// <param name="additive">Whether to keep the anime's other show links.</param>
    /// <returns>A task that completes once the link and its episodes are written.</returns>
    private async Task LinkTmdbShow(int anidbAnimeID, int showID, bool additive)
    {
        await _linkingService.AddSeriesLink(new()
        {
            Source = MetadataSource.TMDB,
            EntityType = MetadataEntityType.Series,
            ProviderID = TmdbShowEntry(showID),
            AnidbAnimeID = anidbAnimeID,
            Additive = additive,
        });
    }

    /// <summary>
    ///   TMDB's view of episode links read back from the linking service.
    /// </summary>
    /// <param name="links">The links.</param>
    /// <returns>The same links, as TMDB's cross-references.</returns>
    private static IEnumerable<CrossRef_AniDB_TMDB_Episode> AsTmdbEpisodeLinks(IEnumerable<IMetadataEpisodeCrossReference> links)
        => links.OfType<CrossRef_AniDB_Metadata_Episode>().Select(row => new CrossRef_AniDB_TMDB_Episode(row));

    #region Movie

    /// <summary>
    /// Get all TMDB Movies linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="include">Extra details to include.</param>
    /// <param name="language">Language to fetch some details in. Omitting will fetch all languages.</param>
    /// <returns>All TMDB Movies linked to the Shoko Series.</returns>
    [HttpGet("{seriesID}/TMDB/Movie")]
    public ActionResult<List<TmdbMovie>> GetTMDBMoviesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<TmdbMovie.IncludeDetails>? include = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<TitleLanguage>? language = null
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return series.TmdbMovieCrossReferences
            .DistinctBy(o => o.TmdbMovieID)
            .Select(xref =>
            {
                var movie = xref.TmdbMovie;
                if (movie is not null && WaitForTmdbMovie(movie.TmdbMovieID))
                    movie = TmdbCompatibility.GetMovie(movie.TmdbMovieID);
                return movie;
            })
            .WhereNotNull()
            .Select(tmdbMovie => new TmdbMovie(tmdbMovie, include?.CombineFlags(), language))
            .ToList();
    }

    /// <summary>
    /// Add a new TMDB Movie cross-reference to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Body containing the information about the new cross-reference to be made.</param>
    /// <returns>Void.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Movie")]
    [NotSupportedAsBadRequest]
    public async Task<ActionResult> AddLinkToTMDBMoviesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Series.Input.LinkMovieBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        if (_anidbEpisodes.GetByEpisodeID(body.EpisodeID) is not { } episode)
            return ValidationProblem("Episode not found.", nameof(body.EpisodeID));

        if (episode.AnimeID != series.AniDB_ID)
            return ValidationProblem("Episode does not belong to the series.", nameof(body.EpisodeID));

        await _linkingService.AddMovieLink(new()
        {
            Source = MetadataSource.TMDB,
            EntityType = MetadataEntityType.Movie,
            ProviderID = TmdbMovieEntry(body.ID),
            AnidbEpisodeID = body.EpisodeID,
            AnidbAnimeID = series.AniDB_ID,
            Additive = !body.Replace,
        });

        var needRefresh = TmdbCompatibility.GetMovie(body.ID) is null || body.Refresh;
        if (needRefresh)
            await _metadataRefreshService.RefreshEntry(TmdbMovieEntry(body.ID), body.Refresh, RequestedWithImages);

        return NoContent();
    }

    /// <summary>
    /// Remove one or all TMDB Movie links from the series.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Optional. Body containing information about the link to be removed.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpDelete("{seriesID}/TMDB/Movie")]
    public async Task<ActionResult> RemoveLinkToTMDBMoviesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] Series.Input.UnlinkMovieBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);
        var episodeIDs = series.AllAnimeEpisodes.Select(e => e.AniDB_EpisodeID).ToList();
        if (body.EpisodeID > 0)
        {
            if (!episodeIDs.Contains(body.EpisodeID))
                return ValidationProblem("The specified episode is not part of the series.", nameof(body.EpisodeID));
            episodeIDs = [body.EpisodeID];
        }

        foreach (var episodeID in episodeIDs)
        {
            if (body is not null && body.ID > 0)
                await _linkingService.RemoveMovieLink(new()
                {
                    Source = MetadataSource.TMDB,
                    EntityType = MetadataEntityType.Movie,
                    ProviderID = TmdbMovieEntry(body.ID),
                    AnidbEpisodeID = episodeID,
                    AnidbAnimeID = series.AniDB_ID,
                    Purge = body.Purge,
                    DisableAutoLinking = true,
                });
            else
                await _linkingService.RemoveLinksForEpisode(
                    MetadataSource.TMDB,
                    episodeID,
                    MetadataEntityType.Movie,
                    body is { Purge: true },
                    disableAutoLinking: true
                );
        }

        return NoContent();
    }

    /// <summary>
    /// Refresh all TMDB Movies linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Body containing options for refreshing or downloading metadata.</param>
    /// <returns>
    /// If <paramref name="body.Immediate"/> is <c>true</c>, returns an <see cref="OkResult"/>,
    /// otherwise returns a <see cref="NoContentResult"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Movie/Action/Refresh")]
    public async Task<ActionResult> RefreshTMDBMoviesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] TmdbRefreshMovieBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var options = new MetadataRefreshOptions
        {
            DownloadImages = body.DownloadImages,
            Reason = MetadataRefreshReason.Requested,
        };
        await Task.WhenAll(
            TmdbCompatibility.GetMovieLinks(series.AniDB_ID)
                .Select(xref => body.SkipIfExists && TmdbCompatibility.GetMovie(xref.TmdbMovieID) is not null
                    ? Task.CompletedTask
                    : _metadataRefreshService.RefreshEntry(TmdbMovieEntry(xref.TmdbMovieID), body.Force, options, body.Immediate))
        );
        return body.Immediate ? Ok() : NoContent();
    }

    /// <summary>
    /// Download all images for all TMDB Movies linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Body containing options for refreshing or downloading metadata.</param>
    /// <returns>
    /// If <paramref name="body.Immediate"/> is <c>true</c>, returns an <see cref="OkResult"/>,
    /// otherwise returns a <see cref="NoContentResult"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Movie/Action/DownloadImages")]
    public async Task<ActionResult> DownloadTMDBMovieImagesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] TmdbDownloadImagesBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        await Task.WhenAll(
            TmdbCompatibility.GetMovieLinks(series.AniDB_ID)
                .Select(xref => _metadataRefreshService.DownloadImages(TmdbMovieEntry(xref.TmdbMovieID), body.Force, body.Immediate))
        );
        return body.Immediate ? Ok() : NoContent();
    }

    /// <summary>
    /// Get all TMDB Movie cross-references for the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <returns>All TMDB Movie cross-references for the Shoko Series.</returns>
    [HttpGet("{seriesID}/TMDB/Movie/CrossReferences")]
    public ActionResult<IReadOnlyList<TmdbMovie.CrossReference>> GetTMDBMovieCrossReferenceBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return series.TmdbMovieCrossReferences
            .Select(xref => new TmdbMovie.CrossReference(xref))
            .OrderBy(xref => xref.TmdbMovieID)
            .ToList();
    }

    #endregion

    #region Show

    /// <summary>
    /// Get all TMDB Shows linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="include">Extra details to include.</param>
    /// <param name="language">Language to fetch some details in. Omitting will fetch all languages.</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/TMDB/Show")]
    public ActionResult<List<TmdbShow>> GetTMDBShowsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<TmdbShow.IncludeDetails>? include = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<TitleLanguage>? language = null
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return series.TmdbShowCrossReferences
            .Select(o => o.TmdbShow)
            .WhereNotNull()
            .Select(o =>
            {
                if (WaitForTmdbShow(o.Id))
                    o = TmdbCompatibility.GetShow(o.Id) ?? o;
                return new TmdbShow(o, o.PreferredAlternateOrdering, include?.CombineFlags(), language);
            })
            .ToList();
    }

    /// <summary>
    /// Add a new TMDB Show cross-reference to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Body containing the information about the new cross-reference to be made.</param>
    /// <returns>Void.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Show")]
    [NotSupportedAsBadRequest]
    public async Task<ActionResult> AddLinkToTMDBShowsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Series.Input.LinkShowBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        await LinkTmdbShow(series.AniDB_ID, body.ID, additive: !body.Replace);

        var needRefresh = body.Refresh || TmdbCompatibility.GetShow(body.ID) is not { } tmdbShow || tmdbShow.CreatedAt == tmdbShow.LastUpdatedAt;
        if (needRefresh)
            await _metadataRefreshService.RefreshEntry(TmdbShowEntry(body.ID), body.Refresh, RequestedWithImages);

        return NoContent();
    }

    /// <summary>
    /// Remove one or all TMDB Show cross-reference(s) for the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Optional. The unlink body with the details about the TMDB Show to remove.</param>
    /// <returns>Void.</returns>
    [Authorize("admin")]
    [HttpDelete("{seriesID}/TMDB/Show")]
    public async Task<ActionResult> RemoveLinkToTMDBShowsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] Series.Input.UnlinkCommonBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        if (body is not null && body.ID > 0)
            await _linkingService.RemoveSeriesLink(new()
            {
                Source = MetadataSource.TMDB,
                EntityType = MetadataEntityType.Series,
                ProviderID = TmdbShowEntry(body.ID),
                AnidbAnimeID = series.AniDB_ID,
                Purge = body.Purge,
                DisableAutoLinking = true,
            });
        else
            await _linkingService.RemoveLinksForAnime(
                MetadataSource.TMDB,
                series.AniDB_ID,
                MetadataEntityType.Series,
                body?.Purge ?? false,
                disableAutoLinking: true
            );

        return NoContent();
    }

    /// <summary>
    /// Refresh all TMDB Shows linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Body containing options for refreshing or downloading metadata.</param>
    /// <returns>
    /// If <paramref name="body.Immediate"/> is <c>true</c>, returns an <see cref="OkResult"/>,
    /// otherwise returns a <see cref="NoContentResult"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Show/Action/Refresh")]
    public async Task<ActionResult> RefreshTMDBShowsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] TmdbRefreshShowBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        // A quick refresh only means something to a caller waiting for it.
        var options = new MetadataRefreshOptions
        {
            QuickRefresh = body.Immediate && body.QuickRefresh,
            DownloadImages = body.DownloadImages,
            DownloadAlternateOrdering = body.DownloadAlternateOrdering,
            Reason = MetadataRefreshReason.Requested,
        };
        await Task.WhenAll(
            TmdbCompatibility.GetShowLinks(series.AniDB_ID)
                .Select(xref => _metadataRefreshService.RefreshEntry(TmdbShowEntry(xref.TmdbShowID), body.Force, options, body.Immediate))
        );
        return body.Immediate ? Ok() : NoContent();
    }

    /// <summary>
    /// Download all images for all TMDB Shows linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Body containing options for refreshing or downloading metadata.</param>
    /// <returns>
    /// If <paramref name="body.Immediate"/> is <c>true</c>, returns an <see cref="OkResult"/>,
    /// otherwise returns a <see cref="NoContentResult"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Show/Action/DownloadImages")]
    public async Task<ActionResult> DownloadTMDBShowImagesBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] TmdbDownloadImagesBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        await Task.WhenAll(
            TmdbCompatibility.GetShowLinks(series.AniDB_ID)
                .Select(xref => _metadataRefreshService.DownloadImages(TmdbShowEntry(xref.TmdbShowID), body.Force, body.Immediate))
        );
        return body.Immediate ? Ok() : NoContent();
    }

    /// <summary>
    /// Get all TMDB Show cross-references for the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <returns>All TMDB Show cross-references for the Shoko Series.</returns>
    [HttpGet("{seriesID}/TMDB/Show/CrossReferences")]
    public ActionResult<IReadOnlyList<TmdbShow.CrossReference>> GetTMDBShowCrossReferenceBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return series.TmdbShowCrossReferences
            .Select(xref => new TmdbShow.CrossReference(xref))
            .OrderBy(xref => xref.TmdbShowID)
            .ToList();
    }

    #region Episode Cross-references

    /// <summary>
    /// Shows all existing episode mappings for a Shoko Series. Optionally
    /// allows filtering it to a specific TMDB show.
    /// </summary>
    /// <param name="seriesID">The Shoko Series ID.</param>
    /// <param name="tmdbShowID">The TMDB Show ID to filter the episode mappings. If not specified, mappings for any show may be included.</param>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <returns>A list of TMDB episode cross-references as part of the preview result, based on the provided filtering and pagination settings.</returns>
    [HttpGet("{seriesID}/TMDB/Show/CrossReferences/Episode")]
    public ActionResult<ListResult<TmdbEpisode.CrossReference>> GetTMDBEpisodeMappingsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery, Range(0, int.MaxValue)] int? tmdbShowID,
        [FromQuery, Range(0, 1000)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        if (tmdbShowID.HasValue && tmdbShowID.Value > 0)
        {
            var xrefs = series.TmdbShowCrossReferences;
            var xref = xrefs.FirstOrDefault(s => s.TmdbShowID == tmdbShowID.Value);
            if (xref == null)
                return ValidationProblem("Unable to find an existing cross-reference for the given TMDB Show ID. Please first link the TMDB Show to the Shoko Series.", "tmdbShowID");
        }

        return series.GetTmdbEpisodeCrossReferences(tmdbShowID)
            .ToListResult(x => new TmdbEpisode.CrossReference(x), page, pageSize);
    }

    /// <summary>
    /// Modifies the existing episode mappings by resetting, replacing, adding,
    /// or removing links between Shoko episodes and TMDB episodes of any TMDB
    /// shows linked to the Shoko series.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">The payload containing the operations to be applied, detailing which mappings to reset, replace, add, or remove.</param>
    /// <returns>Void.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Show/CrossReferences/Episode")]
    [NotSupportedAsBadRequest]
    public async Task<ActionResult> OverrideTMDBEpisodeMappingsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Series.Input.OverrideTmdbEpisodeMappingBody body
    )
    {
        if (body == null || (body.Mapping.Count == 0 && !body.UnsetAll))
            return ValidationProblem("Empty body.");

        if (body.Mapping.Count > 0)
        {
            body.Mapping = body.Mapping.DistinctBy(x => (x.AniDBID, x.TmdbID)).ToList();
        }

        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        // Validate the mappings.
        var xrefs = series.TmdbShowCrossReferences;
        var showIDs = xrefs
            .Select(xref => xref.TmdbShowID)
            .ToHashSet();
        var missingIDs = new HashSet<int>();
        var mapping = new List<(Series.Input.OverrideTmdbEpisodeLinkBody link, AniDB_Episode aniDBEpisode)>();
        foreach (var link in body.Mapping)
        {
            var shokoEpisode = _animeEpisodes.GetByAniDBEpisodeID(link.AniDBID);
            var anidbEpisode = shokoEpisode?.AniDB_Episode;
            if (anidbEpisode is null)
            {
                ModelState.AddModelError("Mapping", $"Unable to find an AniDB Episode with id '{link.AniDBID}'");
                continue;
            }
            if (shokoEpisode is null || shokoEpisode.AnimeSeriesID != series.AnimeSeriesID)
            {
                ModelState.AddModelError("Mapping", $"The AniDB Episode with id '{link.AniDBID}' is not part of the series.");
                continue;
            }
            var tmdbEpisode = link.TmdbID == 0 ? null : TmdbCompatibility.GetEpisode(link.TmdbID);
            if (link.TmdbID != 0)
            {
                if (tmdbEpisode is null)
                {
                    ModelState.AddModelError("Mapping", $"Unable to find TMDB Episode with the id '{link.TmdbID}' locally.");
                    continue;
                }
                if (!showIDs.Contains(tmdbEpisode.TmdbShowID))
                    missingIDs.Add(tmdbEpisode.TmdbShowID);
            }

            mapping.Add((link, anidbEpisode));
        }
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        // Add any missing links if needed.
        foreach (var showId in missingIDs)
            await LinkTmdbShow(series.AniDB_ID, showId, additive: true);

        // Unset all links if we want to manually replace some or all of them.
        if (body.UnsetAll)
            await _linkingService.ResetEpisodeLinks(MetadataSource.TMDB, series.AniDB_ID, allowAutoMatch: false);

        // Make sure the mappings are in the correct order before linking.
        mapping = mapping
            .OrderByDescending(x => x.link.Replace)
            .ThenBy(x => x.aniDBEpisode.EpisodeType)
            .ThenBy(x => x.aniDBEpisode.EpisodeNumber)
            .ToList();

        // Do the actual linking.
        // A zero is an explicitly empty link, which always replaces the rest.
        foreach (var (link, _) in mapping)
            await _linkingService.SetEpisodeLink(
                MetadataSource.TMDB,
                link.AniDBID,
                link.TmdbID is 0 ? null : new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, link.TmdbID.ToString()),
                additive: link.TmdbID is not 0 && !link.Replace,
                ordering: link.Index
            );

        var scheduled = false;
        foreach (var showId in missingIDs)
            if (TmdbCompatibility.GetShow(showId) is not { } tmdbShow || tmdbShow.CreatedAt == tmdbShow.LastUpdatedAt)
            {
                scheduled = true;
                await _metadataRefreshService.RefreshEntry(TmdbShowEntry(showId), options: RequestedWithImages);
            }

        if (scheduled)
            return Created();

        return NoContent();
    }

    /// <summary>
    /// Preview the automagically matched Shoko episodes with the specified TMDB
    /// show and/or season. If no season is specified, the operation applies to
    /// any season of either the selected show or the first show already linked.
    /// This endpoint allows for replacing all existing links or adding links to
    /// episodes that currently lack any.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="tmdbShowID">The specified TMDB Show ID to search for links. This parameter is used to select a specific show.</param>
    /// <param name="tmdbSeasonID">The specified TMDB Season ID to search for links. If not provided, links are searched for any season of the selected or first linked show.</param>
    /// <param name="keepExisting">Determines whether to retain existing links when picking episodes.</param>
    /// <param name="considerExistingOtherLinks">Determines whether to consider existing links for other series when picking episodes.</param>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <returns>A preview of the automagically matched episodes.</returns>
    [Authorize("admin")]
    [HttpGet("{seriesID}/TMDB/Show/CrossReferences/Episode/Auto")]
    [NotSupportedAsBadRequest]
    public async Task<ActionResult<ListResult<TmdbEpisode.CrossReference>>> PreviewAutoTMDBEpisodeMappingsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] int? tmdbShowID,
        [FromQuery] int? tmdbSeasonID,
        [FromQuery] bool keepExisting = true,
        [FromQuery] bool? considerExistingOtherLinks = null,
        [FromQuery, Range(0, 1000)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        if (!tmdbShowID.HasValue)
        {
            var xrefs = series.TmdbShowCrossReferences;
            var xref = xrefs.Count > 0 ? xrefs[0] : null;
            if (xref == null)
                return ValidationProblem("Unable to find an existing cross-reference for the series to use. Make sure at least one TMDB Show is linked to the Shoko Series.", "tmdbShowID");

            tmdbShowID = xref.TmdbShowID;
        }

        if (tmdbSeasonID.HasValue)
        {
            var season = TmdbCompatibility.GetSeason(tmdbSeasonID.Value);
            if (season == null)
                return ValidationProblem("Unable to find existing TMDB Season with the given season ID.", "tmdbSeasonID");

            if (season.TmdbShowID != tmdbShowID.Value)
                return ValidationProblem("The selected tmdbSeasonID does not belong to the selected tmdbShowID", "tmdbSeasonID");
        }

        var links = await _linkingService.MatchEpisodes(
            series.AniDB_ID,
            TmdbShowEntry(tmdbShowID.Value),
            TmdbSeasonEntry(tmdbSeasonID),
            useExisting: keepExisting,
            considerOtherLinks: considerExistingOtherLinks
        );
        return AsTmdbEpisodeLinks(links)
            .ToListResult(x => new TmdbEpisode.CrossReference(x), page, pageSize);
    }

    /// <summary>
    /// Automagically matches Shoko episodes with the specified TMDB show and/or
    /// season. If no season is specified, the operation applies to any season
    /// of either the selected show or the first show already linked. This
    /// endpoint allows for replacing all existing links or adding links to
    /// episodes that currently lack any.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="body">Optional. Any auto-match options.</param>
    /// <returns>Void.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/TMDB/Show/CrossReferences/Episode/Auto")]
    [NotSupportedAsBadRequest]
    public async Task<ActionResult> AutoTMDBEpisodeMappingsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] Series.Input.AutoMatchTmdbEpisodesBody? body = null
    )
    {
        body ??= new();
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        var isMissing = false;
        var xrefs = series.TmdbShowCrossReferences;
        if (body.TmdbShowID.HasValue)
        {
            isMissing = !xrefs.Any(s => s.TmdbShowID == body.TmdbShowID.Value);
        }
        else
        {
            var xref = xrefs.Count > 0 ? xrefs[0] : null;
            if (xref == null)
                return ValidationProblem("Unable to find an existing cross-reference for the series to use. Make sure at least one TMDB Show is linked to the Shoko Series.", "tmdbShowID");

            body.TmdbShowID = xref.TmdbShowID;
        }

        // Hard bail if the TMDB show isn't locally available.
        if (TmdbCompatibility.GetShow(body.TmdbShowID.Value) is not { } tmdbShow)
            return ValidationProblem("Unable to find the selected TMDB Show locally. Add the TMDB Show locally first.", "tmdbShowID");

        if (body.TmdbSeasonID.HasValue)
        {
            var season = TmdbCompatibility.GetSeason(body.TmdbSeasonID.Value);
            if (season == null)
                return ValidationProblem("Unable to find existing TMDB Season with the given season ID.", "tmdbSeasonID");

            if (season.TmdbShowID != body.TmdbShowID.Value)
                return ValidationProblem("The selected tmdbSeasonID does not belong to the selected tmdbShowID", "tmdbSeasonID");
        }

        // Add the missing link if needed.
        if (isMissing)
            await LinkTmdbShow(series.AniDB_ID, body.TmdbShowID.Value, additive: true);
        else
            await _linkingService.MatchEpisodes(
                series.AniDB_ID,
                TmdbShowEntry(body.TmdbShowID.Value),
                TmdbSeasonEntry(body.TmdbSeasonID),
                useExisting: body.KeepExisting,
                save: true,
                considerOtherLinks: body.ConsiderExistingOtherLinks
            );

        if (tmdbShow.CreatedAt == tmdbShow.LastUpdatedAt)
        {
            await _metadataRefreshService.RefreshEntry(TmdbShowEntry(tmdbShow.Id), options: RequestedWithImages);
            return Created();
        }

        return NoContent();
    }

    /// <summary>
    /// Reset all existing episode mappings for the shoko series.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <returns>Void.</returns>
    [Authorize("admin")]
    [HttpDelete("{seriesID}/TMDB/Show/CrossReferences/Episode")]
    public async Task<ActionResult> RemoveTMDBEpisodeMappingsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        await _linkingService.ResetEpisodeLinks(MetadataSource.TMDB, series.AniDB_ID, allowAutoMatch: true);

        return NoContent();
    }

    /// <summary>
    /// Shows all existing episode cross-references for a Shoko Series grouped
    /// by their corresponding cross-reference groups. Optionally allows
    /// filtering it to a specific TMDB show.
    /// </summary>
    /// <param name="seriesID">The Shoko Series ID.</param>
    /// <param name="tmdbShowID">The TMDB Show ID to filter the episode mappings. If not specified, mappings for any show may be included.</param>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <returns>The list of grouped episode cross-references.</returns>
    [HttpGet("{seriesID}/TMDB/Show/CrossReferences/EpisodeGroups")]
    public ActionResult<ListResult<List<TmdbEpisode.CrossReference>>> GetGroupedTMDBEpisodeMappingsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] int? tmdbShowID,
        [FromQuery, Range(0, 1000)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        if (tmdbShowID.HasValue)
        {
            var xrefs = series.TmdbShowCrossReferences;
            var xref = xrefs.FirstOrDefault(s => s.TmdbShowID == tmdbShowID.Value);
            if (xref == null)
                return ValidationProblem("Unable to find an existing cross-reference for the given TMDB Show ID. Please first link the TMDB Show to the Shoko Series.", "tmdbShowID");
        }

        return series.GetTmdbEpisodeCrossReferences(tmdbShowID)
            .GroupByCrossReferenceType()
            .ToListResult(list => list.Select((xref, index) => new TmdbEpisode.CrossReference(xref, index)).ToList(), page, pageSize);
    }

    #endregion

    #endregion

    #region Season

    /// <summary>
    /// Get all TMDB Season indirectly linked to the Shoko Series by ID.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID.</param>
    /// <param name="include">Extra details to include.</param>
    /// <param name="language">Language to fetch some details in.</param>
    /// <returns>All TMDB Seasons indirectly linked to the Shoko Series.</returns>
    [HttpGet("{seriesID}/TMDB/Season")]
    public ActionResult<List<TmdbSeason>> GetTMDBSeasonsBySeriesID(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<TmdbSeason.IncludeDetails>? include = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<TitleLanguage>? language = null
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(TmdbNotFoundForSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(TmdbForbiddenForUser);

        var includeFlags = include?.CombineFlags();
        return series.TmdbEpisodeCrossReferences
            .Select(xref =>
            {
                var episode = xref.TmdbEpisode;
                if (episode is not null && WaitForTmdbShow(episode.TmdbShowID))
                    episode = TmdbCompatibility.GetEpisode(episode.TmdbEpisodeID);
                return episode;
            })
            .WhereNotNull()
            .GroupBy(tmdbEpisode => tmdbEpisode.TmdbShowID)
            .OrderBy(group => group.Key)
            .Select(group => (TmdbShow: group.First().TmdbShow!, TmdbEpisodes: group.ToList()))
            .Where(tuple => tuple.TmdbShow is not null)
            .SelectMany(tuple =>
            {
                if (!string.IsNullOrEmpty(tuple.TmdbShow.PreferredAlternateOrderingID)
                    && TmdbCompatibility.GetAlternateOrdering(tuple.TmdbShow.PreferredAlternateOrderingID) is { } alternateOrdering)
                {
                    var episodeIDs = tuple.TmdbEpisodes.Select(tmdbEpisode => tmdbEpisode.ID).ToHashSet();
                    var seasonIDs = alternateOrdering.GetPlaces(true)
                        .Where(place => episodeIDs.Contains(place.EpisodeID))
                        .GroupBy(place => place.EpisodeID)
                        .Select(places => places.MinBy(place => place.SeasonNumber)!.TmdbEpisodeGroupID)
                        .ToHashSet(StringComparer.Ordinal);
                    return alternateOrdering.Seasons
                        .Where(season => seasonIDs.Contains(season.TmdbEpisodeGroupID))
                        .OrderBy(season => season.SeasonNumber)
                        .Select(season => new TmdbSeason(season, includeFlags, language));
                }

                return tuple.TmdbEpisodes
                    .Select(tmdbEpisode => tmdbEpisode.TmdbSeason)
                    .WhereNotNull()
                    .DistinctBy(season => season.TmdbSeasonID)
                    .OrderBy(season => season.SeasonNumber)
                    .Select(season => new TmdbSeason(season, includeFlags, language));
            })
            .ToList();
    }

    #endregion

    #endregion

    #endregion

    #region Episode

    /// <summary>
    /// Get the <see cref="Episode"/>s for the <see cref="Series"/> with <paramref name="seriesID"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Filter"/> or <see cref="Group"/> is irrelevant at this level.
    /// </remarks>
    /// <param name="seriesID">Series ID</param>
    /// <param name="pageSize">The page size. Set to <code>0</code> to disable pagination.</param>
    /// <param name="page">The page index.</param>
    /// <param name="includeMissing">Include missing episodes in the list.</param>
    /// <param name="includeUnaired">Include unaired episodes in the list.</param>
    /// <param name="includeHidden">Include hidden episodes in the list.</param>
    /// <param name="includeVoted">Include voted episodes in the list.</param>
    /// <param name="includeWatched">Include watched episodes in the list.</param>
    /// <param name="includeManuallyLinked">Include manually linked episodes in the list.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <param name="type">Filter episodes by the specified <see cref="EpisodeType"/>s.</param>
    /// <param name="includeFiles">Include files with the episodes.</param>
    /// <param name="includeMediaInfo">Include media info data.</param>
    /// <param name="includeAbsolutePaths">Include absolute paths for the file locations.</param>
    /// <param name="includeXRefs">Include file/episode cross-references with the episodes.</param>
    /// <param name="search">An optional search query to filter episodes based on their titles.</param>
    /// <param name="fuzzy">Indicates that fuzzy-matching should be used for the search query.</param>
    /// <param name="include">Extra details to include: <c>Placement</c> adds <c>Placements</c>, where each source places a special among the regular episodes, by Shoko episode IDs.</param>
    /// <param name="placementSource">Limits <c>Placements</c> to one source, such as <c>anidb</c> or a linked plugin source.</param>
    /// <returns>A list of episodes based on the specified filters.</returns>
    [HttpGet("{seriesID}/Episode")]
    public ActionResult<ListResult<Episode>> GetEpisodes(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery, Range(0, 1000)] int pageSize = 20,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] IncludeOnlyFilter includeMissing = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeUnaired = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeHidden = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeVoted = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter includeWatched = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter includeManuallyLinked = IncludeOnlyFilter.True,
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<EpisodeType>? type = null,
        [FromQuery] bool includeFiles = false,
        [FromQuery] bool includeMediaInfo = false,
        [FromQuery] bool includeAbsolutePaths = false,
        [FromQuery] bool includeXRefs = false,
        [FromQuery] string? search = null,
        [FromQuery] bool fuzzy = true,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<Episode.IncludeDetails>? include = null,
        [FromQuery] MetadataSource? placementSource = null
    )
    {
        var placements = Episode.PlacementResolver(HttpContext, include);
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        return GetEpisodesInternal(series, includeMissing, includeUnaired, includeHidden, includeVoted, includeWatched, includeManuallyLinked, type, search, fuzzy)
            .ToListResult(a => new Episode(HttpContext, a, includeDataFrom, includeFiles, includeMediaInfo, includeAbsolutePaths, includeXRefs, placements: placements, placementSource: placementSource), page, pageSize);
    }

    /// <summary>
    /// Toggles the watched state for all the episodes that fit the query.
    /// </summary>
    /// <param name="seriesID">Series ID</param>
    /// <param name="value">The new watched state.</param>
    /// <param name="includeMissing">Include missing episodes in the list.</param>
    /// <param name="includeUnaired">Include unaired episodes in the list.</param>
    /// <param name="includeHidden">Include hidden episodes in the list.</param>
    /// <param name="includeVoted">Include voted episodes in the list.</param>
    /// <param name="includeWatched">Include watched episodes in the list.</param>
    /// <param name="type">Filter episodes by the specified <see cref="EpisodeType"/>s.</param>
    /// <param name="search">An optional search query to filter episodes based on their titles.</param>
    /// <param name="fuzzy">Indicates that fuzzy-matching should be used for the search query.</param>
    /// <returns></returns>
    [HttpPost("{seriesID}/Episode/Watched")]
    public async Task<ActionResult> MarkSeriesWatched(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] bool value = true,
        [FromQuery] IncludeOnlyFilter includeMissing = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeUnaired = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeHidden = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeVoted = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter includeWatched = IncludeOnlyFilter.True,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<EpisodeType>? type = null,
        [FromQuery] string? search = null,
        [FromQuery] bool fuzzy = true)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var user = User;
        var now = DateTime.Now;
        // this has a parallel query to evaluate filters and data in parallel, but that makes awaiting the SetWatchedStatus calls more difficult, so we ToList() it
        await Task.WhenAll(GetEpisodesInternal(series, includeMissing, includeUnaired, includeHidden, includeVoted, includeWatched, IncludeOnlyFilter.True, type, search, fuzzy).ToList()
            .Select(episode => _userDataService.SetEpisodeWatchedStatus(episode, user, value, now, updateStatsNow: false)));

        _seriesService.UpdateStats(series, true, false);

        return Ok();
    }

    [NonAction]
    public ParallelQuery<AnimeEpisode> GetEpisodesInternal(
        AnimeSeries series,
        IncludeOnlyFilter includeMissing,
        IncludeOnlyFilter includeUnaired,
        IncludeOnlyFilter includeHidden,
        IncludeOnlyFilter includeVoted,
        IncludeOnlyFilter includeWatched,
        IncludeOnlyFilter includeManuallyLinked,
        HashSet<EpisodeType>? type,
        string? search,
        bool fuzzy)
    {
        var user = User;
        var episodes = series.AllAnimeEpisodes
            .AsParallel()
            .Select(episode => new { Shoko = episode, AniDB = episode?.AniDB_Episode })
            .Where(both =>
            {
                // Make sure we have an anidb entry for the episode, otherwise,
                // just hide it.
                var shoko = both.Shoko;
                var anidb = both.AniDB;
                if (anidb == null)
                    return false;

                // Filter by hidden state, if specified
                if (includeHidden != IncludeOnlyFilter.True)
                {
                    // If we should hide hidden episodes and the episode is hidden, then hide it.
                    // Or if we should only show hidden episodes and the episode is not hidden, then hide it.
                    var shouldHideHidden = includeHidden == IncludeOnlyFilter.False;
                    if (shouldHideHidden == shoko.IsHidden)
                        return false;
                }

                // Filter by episode type, if specified
                if (type is not null && type.Count > 0 && !type.Contains(anidb.EpisodeType))
                    return false;

                // Filter by availability, if specified
                if (includeMissing != IncludeOnlyFilter.True)
                {
                    // If we should hide missing episodes and the episode has no files, then hide it.
                    // Or if we should only show missing episodes and the episode has files, the hide it.
                    var shouldHideMissing = includeMissing == IncludeOnlyFilter.False;
                    var isMissing = shoko.VideoLocals.Count == 0 && anidb.HasAired;
                    if (shouldHideMissing == isMissing)
                        return false;
                }
                if (includeUnaired != IncludeOnlyFilter.True)
                {
                    // If we should hide unaired episodes and the episode has no files, then hide it.
                    // Or if we should only show unaired episodes and the episode has files, the hide it.
                    var shouldHideUnaired = includeUnaired == IncludeOnlyFilter.False;
                    var isUnaired = shoko.VideoLocals.Count == 0 && !anidb.HasAired;
                    if (shouldHideUnaired == isUnaired)
                        return false;
                }

                // Filter by manually linked, if specified
                if (includeManuallyLinked != IncludeOnlyFilter.True)
                {
                    // If we should hide manually linked episodes and the episode is manually linked, then hide it.
                    // Or if we should only show manually linked episodes and the episode is not manually linked, then hide it.
                    var shouldHideManuallyLinked = includeManuallyLinked == IncludeOnlyFilter.False;
                    var isManuallyLinked = shoko.FileCrossReferences.Any(xref => xref.IsManuallyLinked);
                    if (shouldHideManuallyLinked == isManuallyLinked)
                        return false;
                }

                // Filter by user watched status, if specified
                if (includeWatched != IncludeOnlyFilter.True)
                {
                    // If we should hide watched episodes and the episode is watched, then hide it.
                    // Or if we should only show watched episodes and the episode is not watched, then hide it.
                    var shouldHideWatched = includeWatched == IncludeOnlyFilter.False;
                    var isWatched = shoko.GetUserRecord(user.ID)?.WatchedDate is not null;
                    if (shouldHideWatched == isWatched)
                        return false;
                }

                // Filter by voted status, if specified
                if (includeVoted != IncludeOnlyFilter.True)
                {
                    // If we should hide voted episodes and the episode is voted, then hide it.
                    // Or if we should only show voted episodes and the episode is not voted, then hide it.
                    var shouldHideVoted = includeVoted == IncludeOnlyFilter.False;
                    var isVoted = _animeEpisodeUsers.GetByUserAndEpisodeID(user.ID, shoko.AniDB_EpisodeID) is { HasUserRating: true };
                    if (shouldHideVoted == isVoted)
                        return false;
                }

                return true;
            });
        if (!string.IsNullOrWhiteSpace(search))
        {
            var languages = SettingsProvider.GetSettings()
                .Language.EpisodeTitleLanguageOrder
                .Select(lang => lang.GetTitleLanguage())
                .Concat([TitleLanguage.English, TitleLanguage.Romaji])
                .ToHashSet();
            return episodes
                .Search(
                    search,
                    ep => ep.AniDB!.GetTitles()
                        .Where(title => title is not null && languages.Contains(title.Language))
                        .Select(title => title.Value)
                        .Append(ep.Shoko.Title)
                        .Distinct()
                        .ToList(),
                    fuzzy
                )
                .Select(a => a.Result.Shoko);
        }

        // Order the episodes since we're not using the search ordering.
        return episodes
            .OrderBy(episode => episode.AniDB!.EpisodeType)
            .ThenBy(episode => episode.AniDB!.EpisodeNumber)
            .Select(a => a.Shoko);
    }

    /// <summary>
    /// Get the <see cref="AnidbEpisode"/>s for the <see cref="AnidbAnime"/> with <paramref name="anidbID"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Filter"/> or <see cref="Group"/> is irrelevant at this level.
    /// </remarks>
    /// <param name="anidbID">AniDB series ID</param>
    /// <param name="pageSize">The page size. Set to <code>0</code> to disable pagination.</param>
    /// <param name="page">The page index.</param>
    /// <param name="includeMissing">Include missing episodes in the list.</param>
    /// <param name="includeUnaired">Include unaired episodes in the list.</param>
    /// <param name="includeHidden">Include hidden episodes in the list.</param>
    /// <param name="includeWatched">Include watched episodes in the list.</param>
    /// <param name="type">Filter episodes by the specified <see cref="EpisodeType"/>s.</param>
    /// <param name="search">An optional search query to filter episodes based on their titles.</param>
    /// <param name="fuzzy">Indicates that fuzzy-matching should be used for the search query.</param>
    /// <returns>A list of episodes based on the specified filters.</returns>
    [HttpGet("AniDB/{anidbID}/Episode")]
    public ActionResult<ListResult<AnidbEpisode>> GetAniDBEpisodes(
        [FromRoute] int anidbID,
        [FromQuery, Range(0, 1000)] int pageSize = 20,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] IncludeOnlyFilter includeMissing = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeUnaired = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeHidden = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter includeWatched = IncludeOnlyFilter.True,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<EpisodeType>? type = null,
        [FromQuery] string? search = null,
        [FromQuery] bool fuzzy = true)
    {
        var anidbSeries = _anidbAnime.GetByAnimeID(anidbID);
        if (anidbSeries == null)
            return NotFound(AnidbNotFoundForAnidbID);

        if (!User.AllowedAnime(anidbSeries))
            return Forbid(AnidbForbiddenForUser);

        var user = User;
        var episodes = anidbSeries.AniDBEpisodes
            .AsParallel()
            .Select(episode => new { Shoko = _animeEpisodes.GetByAniDBEpisodeID(episode.EpisodeID), AniDB = episode })
            .Where(both =>
            {
                // Make sure we have an anidb entry for the episode, otherwise,
                // just hide it.
                var shoko = both.Shoko;
                var anidb = both.AniDB;
                if (anidb == null)
                    return false;

                // Filter by hidden state, if specified
                if (includeHidden != IncludeOnlyFilter.True)
                {
                    // If we should hide hidden episodes and the episode is hidden, then hide it.
                    // Or if we should only show hidden episodes and the episode is not hidden, then hide it.
                    var shouldHideHidden = includeHidden == IncludeOnlyFilter.False;
                    var isHidden = shoko?.IsHidden ?? false;
                    if (shouldHideHidden == isHidden)
                        return false;
                }

                // Filter by episode type, if specified
                if (type is not null && type.Count > 0 && !type.Contains(anidb.EpisodeType))
                    return false;

                // Filter by availability, if specified
                if (includeMissing != IncludeOnlyFilter.True)
                {
                    // If we should hide missing episodes and the episode has no files, then hide it.
                    // Or if we should only show missing episodes and the episode has files, the hide it.
                    var shouldHideMissing = includeMissing == IncludeOnlyFilter.False;
                    var isMissing = shoko is not null && shoko.VideoLocals.Count == 0 && anidb.HasAired;
                    if (shouldHideMissing == isMissing)
                        return false;
                }
                if (includeUnaired != IncludeOnlyFilter.True)
                {
                    // If we should hide unaired episodes and the episode has no files, then hide it.
                    // Or if we should only show unaired episodes and the episode has files, the hide it.
                    var shouldHideUnaired = includeUnaired == IncludeOnlyFilter.False;
                    var isUnaired = shoko is not null && shoko.VideoLocals.Count == 0 && !anidb.HasAired;
                    if (shouldHideUnaired == isUnaired)
                        return false;
                }

                // Filter by user watched status, if specified
                if (includeWatched != IncludeOnlyFilter.True)
                {
                    // If we should hide watched episodes and the episode is watched, then hide it.
                    // Or if we should only show watched episodes and the episode is not watched, then hide it.
                    var shouldHideWatched = includeWatched == IncludeOnlyFilter.False;
                    var isWatched = shoko?.GetUserRecord(user.ID)?.WatchedDate is not null;
                    if (shouldHideWatched == isWatched)
                        return false;
                }

                return true;
            });
        if (!string.IsNullOrWhiteSpace(search))
        {
            var languages = SettingsProvider.GetSettings()
                .Language.SeriesTitleLanguageOrder
                .Select(lang => lang.GetTitleLanguage())
                .Concat([TitleLanguage.English, TitleLanguage.Romaji])
                .ToHashSet();
            return episodes
                .Search(
                    search,
                    ep => ep.AniDB.GetTitles()
                        .Where(title => title is not null && languages.Contains(title.Language))
                        .Select(title => title.Value)
                        .Append(ep.Shoko?.Title)
                        .WhereNotNullOrDefault()
                        .Distinct()
                        .ToList(),
                    fuzzy
                )
                .ToListResult(a => new AnidbEpisode(a.Result.AniDB), page, pageSize);
        }

        // Order the episodes since we're not using the search ordering.
        return episodes
            .OrderBy(episode => episode.AniDB.EpisodeType)
            .ThenBy(episode => episode.AniDB.EpisodeNumber)
            .ToListResult(a => new AnidbEpisode(a.AniDB), page, pageSize);
    }

    /// <summary>
    /// Get the next <see cref="Episode"/> for the <see cref="Series"/> with <paramref name="seriesID"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Filter"/> or <see cref="Group"/> is irrelevant at this level.
    /// </remarks>
    /// <param name="seriesID">Series ID</param>
    /// <param name="onlyUnwatched">Only show the next unwatched episode.</param>
    /// <param name="includeSpecials">Include specials in the search.</param>
    /// <param name="includeOthers">Include other type episodes in the search.</param>
    /// <param name="includeMissing">Include missing episodes in the list.</param>
    /// <param name="includeUnaired">Include unaired episodes in the list.</param>
    /// <param name="includeRewatching">Include already watched episodes in the
    /// search if we determine the user is "re-watching" the series.</param>
    /// <param name="includeFiles">Include files with the episodes.</param>
    /// <param name="includeMediaInfo">Include media info data.</param>
    /// <param name="includeAbsolutePaths">Include absolute paths for the file locations.</param>
    /// <param name="includeXRefs">Include file/episode cross-references with the episodes.</param>
    /// <param name="includeDataFrom">Include data from the selected sources: AniDB, TMDB, or any metadata source a plugin registered, by value, alias or old spelling, whose linked entries are added under <c>Sources</c>.</param>
    /// <param name="include">Extra details to include: <c>Placement</c> adds <c>Placements</c>, where each source places a special among the regular episodes, by Shoko episode IDs.</param>
    /// <param name="placementSource">Limits <c>Placements</c> to one source, such as <c>anidb</c> or a linked plugin source.</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/NextUpEpisode")]
    public ActionResult<Episode> GetNextUnwatchedEpisode([FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] bool onlyUnwatched = true,
        [FromQuery] bool includeSpecials = true,
        [FromQuery] bool includeOthers = false,
        [FromQuery] bool includeMissing = true,
        [FromQuery] bool includeUnaired = false,
        [FromQuery] bool includeRewatching = false,
        [FromQuery] bool includeFiles = false,
        [FromQuery] bool includeMediaInfo = false,
        [FromQuery] bool includeAbsolutePaths = false,
        [FromQuery] bool includeXRefs = false,
        [FromQuery, ModelBinder(typeof(MetadataSourceSetModelBinder))] HashSet<MetadataSource>? includeDataFrom = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<Episode.IncludeDetails>? include = null,
        [FromQuery] MetadataSource? placementSource = null)
    {
        if (_animeSeries.GetByID(seriesID) is not { } series)
            return NotFound(SeriesNotFoundWithSeriesID);

        var user = User;
        if (!user.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var (episode, _) = _seriesService.GetNextUpEpisode(series, user.ID, new()
        {
            IncludeCurrentlyWatching = !onlyUnwatched,
            IncludeMissing = includeMissing,
            IncludeUnaired = includeUnaired,
            IncludeRewatching = includeRewatching,
            IncludeSpecials = includeSpecials,
            IncludeOthers = includeOthers,
        });
        if (episode is null)
            return NoContent();

        return new Episode(HttpContext, episode, includeDataFrom, includeFiles, includeMediaInfo, includeAbsolutePaths, includeXRefs, placements: Episode.PlacementResolver(HttpContext, include), placementSource: placementSource);
    }

    #endregion

    #region File

    /// <summary>
    /// Rescan all files for a series.
    /// </summary>
    /// <param name="seriesID">Series ID.</param>
    /// <param name="priority">Increase the priority to the max for the queued commands.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/File/Rescan")]
    public async Task<ActionResult> RescanSeriesFiles([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromQuery] bool priority = false)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        if (!_videoReleaseService.AutoMatchEnabled)
            return ValidationProblem("Release auto-matching is currently disabled.", "IVideoReleaseService");

        foreach (var file in series.VideoLocals)
            await _videoReleaseService.ScheduleFindReleaseForVideo(file, force: true, prioritize: priority);

        return Ok();
    }

    /// <summary>
    /// Rehash all files for a series.
    /// </summary>
    /// <param name="seriesID">Series ID.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/File/Rehash")]
    public async Task<ActionResult> RehashSeriesFiles([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);
        foreach (var file in series.VideoLocals)
        {
            if (file.FirstResolvedPlace is not { Path.Length: > 0 } place)
                continue;

            try
            {
                await _videoHashingService.ScheduleGetHashesForFile(place, useExistingHashes: false, prioritize: true).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                // Gone from disk since it was last seen; skip it.
            }
        }

        return Ok();
    }

    /// <summary>
    /// Relocate all files for a series.
    /// </summary>
    /// <param name="seriesID">Series ID.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/File/Relocate")]
    public async Task<ActionResult> RelocateSeriesFiles([FromRoute, Range(1, int.MaxValue)] int seriesID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        foreach (var file in series.VideoLocals)
            await _relocationService.ScheduleAutoRelocationForVideo(file);

        return Ok();
    }

    #endregion

    #region Vote

    /// <summary>
    /// Add a permanent or temporary user-submitted rating for the series.
    /// </summary>
    /// <param name="seriesID"></param>
    /// <param name="vote"></param>
    /// <returns></returns>
    [HttpPost("{seriesID}/Vote")]
    public async Task<ActionResult> PostSeriesUserVote([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromBody] Vote vote)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        if (vote.Value > vote.MaxValue)
            return ValidationProblem($"Value must be less than or equal to the set max value ({vote.MaxValue}).", nameof(vote.Value));

        var pluginVoteType = (vote.Type?.ToLowerInvariant() ?? "") switch
        {
            "temporary" => SeriesVoteType.Temporary,
            "permanent" => SeriesVoteType.Permanent,
            _ => (SeriesVoteType?)null,
        };
        await _userDataService.RateSeries(series, User, vote.GetRating(), pluginVoteType);

        return NoContent();
    }

    #endregion

    #region Images

    private const string ImageNotFound = "The requested image does not exist.";

    private const string NoDefaultImageForType = "No default image for type.";

    #region All images

    /// <summary>
    /// Get every image for the series, grouped by image type.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="showLinkedIDs">Include linked image IDs in the response.</param>
    /// <param name="includeDisabled">Include disabled images.</param>
    /// <param name="includeUndesired">Include undesired images.</param>
    /// <param name="includeRemoteUrl">Whether to hand out a URL for fetching each image from its source. Defaults to only doing so for images the server does not hold locally.</param>
    /// <returns>Every image for the series, grouped by image type.</returns>
    [HttpGet("{seriesID}/Images")]
    public ActionResult<Images> GetSeriesImages(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] bool showLinkedIDs = false,
        [FromQuery] bool includeDisabled = false,
        [FromQuery] bool includeUndesired = false,
        [FromQuery] RemoteUrlInclusion includeRemoteUrl = RemoteUrlInclusion.WhenUnavailable
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var options = new ImageFilteringOptions { IsEnabled = includeDisabled ? null : true, IsDesired = includeUndesired ? null : true };
        return ((IWithImages)series).GetImages(options)
            .OrderBy(a => a.Type)
            .ThenBy(a => a.Source)
            .ThenByDescending(a => a.LanguageCode is null)
            .ThenBy(a => a.LanguageCode)
            .ThenByDescending(a => a.CountryCode is null)
            .ThenBy(a => a.CountryCode)
            .ToDto(showLinkedIDs: showLinkedIDs, includeRemoteUrl: includeRemoteUrl, remoteUrlTemplate: _imageManager.GetTemplateUrlForSource)
            .WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, options));
    }

    /// <summary>
    /// Get a paginated list of images of the given <paramref name="imageType"/> for the series.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="imageType">Primary, Backdrop, Banner, Logo, Disc</param>
    /// <param name="showLinkedIDs">Include linked image IDs in the response.</param>
    /// <param name="includeDisabled">Include disabled images.</param>
    /// <param name="includeUndesired">Include undesired images.</param>
    /// <param name="includeRemoteUrl">Whether to hand out a URL for fetching each image from its source. Defaults to only doing so for images the server does not hold locally.</param>
    /// <param name="pageSize">Number of results per page (0-100, default 50).</param>
    /// <param name="page">Page number (default 1).</param>
    /// <returns>A paginated list of images.</returns>
    [HttpGet("{seriesID}/Images/{imageType}")]
    public ActionResult<ListResult<Image>> GetSeriesImagesForType(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromRoute] ImageEntityType imageType,
        [FromQuery] bool showLinkedIDs = false,
        [FromQuery] bool includeDisabled = false,
        [FromQuery] bool includeUndesired = false,
        [FromQuery] RemoteUrlInclusion includeRemoteUrl = RemoteUrlInclusion.WhenUnavailable,
        [FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var options = new ImageFilteringOptions { ImageType = imageType, IsEnabled = includeDisabled ? null : true, IsDesired = includeUndesired ? null : true };
        return ((IWithImages)series)
            .GetImages(options)
            .OrderBy(a => a.Source)
            .ThenByDescending(a => a.LanguageCode is null)
            .ThenBy(a => a.LanguageCode)
            .ThenByDescending(a => a.CountryCode is null)
            .ThenBy(a => a.CountryCode)
            .ToListResult(image => new Image(image, showLinkedIDs, null, includeRemoteUrl, _imageManager.GetTemplateUrlForSource(image.Source)), page, pageSize)
            .WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, options));
    }

    #endregion

    #region Default image

    /// <summary>
    /// Upload an image for the <see cref="Series"/> with the given <paramref name="seriesID"/>.
    /// </summary>
    /// <param name="seriesID">Shoko Series ID</param>
    /// <param name="imageType">Primary, Backdrop, Banner, Logo, Disc</param>
    /// <param name="file">The image file to upload.</param>
    /// <param name="preferred">Whether to make the image the preferred one of its type for the series.</param>
    /// <param name="includeRemoteUrl">Whether to hand out a URL for fetching the image from its source. Defaults to only doing so when the server does not hold it locally.</param>
    /// <returns>The created image.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/Images/{imageType}/Upload")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(100 * 1024 * 1024)]
    public ActionResult<Image> UploadImageForSeries(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromRoute] ImageEntityType imageType,
        IFormFile file,
        [FromQuery] bool preferred = false,
        [FromQuery] RemoteUrlInclusion includeRemoteUrl = RemoteUrlInclusion.WhenUnavailable
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        if (file is null || file.Length == 0)
            return ValidationProblem("File cannot be empty.", nameof(file));

        try
        {
            using var stream = file.OpenReadStream();
            var uploaded = _imageManager.UploadImage(stream, file.ContentType, userSubmitted: true);
            var (image, xref, created) = _imageManager.LinkUploadedImage(series, uploaded, imageType, preferred);
            var dto = new Image(ImageStub.Wrap(image, xref), false, null, includeRemoteUrl, _imageManager.GetTemplateUrlForSource(image.Source))
                .WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, new() { ImageType = imageType }));
            return created ? Created($"/api/v3/Image/Management/{image.ID}", dto) : Ok(dto);
        }
        catch (ArgumentException ex)
        {
            return ValidationProblem(ex.Message);
        }
    }

    /// <summary>
    /// Get the default <see cref="Image"/> for the given <paramref name="imageType"/> for the <see cref="Series"/>.
    /// </summary>
    /// <param name="seriesID">Series ID</param>
    /// <param name="imageType">Primary, Backdrop, Banner, Logo, Disc</param>
    /// <param name="includeRemoteUrl">Whether to hand out a URL for fetching the image from its source. Defaults to only doing so when the server does not hold it locally.</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/Images/{imageType}/Default")]
    public ActionResult<Image> GetSeriesDefaultImageForType([FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromRoute] ImageEntityType imageType,
        [FromQuery] RemoteUrlInclusion includeRemoteUrl = RemoteUrlInclusion.WhenUnavailable)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var preferredImage = ((IWithImages)series).GetPreferredImageForType(imageType);
        if (preferredImage is not null)
            return new Image(preferredImage, false, null, includeRemoteUrl, _imageManager.GetTemplateUrlForSource(preferredImage.Source))
                .WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, new() { ImageType = imageType }));

        var images = ((IWithImages)series).GetImages(new() { ImageType = imageType }).ToDto();
        var image = imageType switch
        {
            ImageEntityType.Primary => images.Posters.FirstOrDefault(),
            ImageEntityType.Banner => images.Banners.FirstOrDefault(),
            ImageEntityType.Backdrop => images.Backdrops.FirstOrDefault(),
            ImageEntityType.Logo => images.Logos.FirstOrDefault(),
            ImageEntityType.Disc => images.Discs.FirstOrDefault(),
            _ => null,
        };

        if (image is null)
            return NotFound(NoDefaultImageForType);

        return image.WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, new() { ImageType = imageType }));
    }

    /// <summary>
    /// Set the default <see cref="Image"/> for the given <paramref name="imageType"/> for the <see cref="Series"/>.
    /// </summary>
    /// <param name="seriesID">Series ID</param>
    /// <param name="imageType">Primary, Backdrop, Banner, Logo, Disc</param>
    /// <param name="body">The body containing the source and id used to set.</param>
    /// <param name="includeRemoteUrl">Whether to hand out a URL for fetching the image from its source. Defaults to only doing so when the server does not hold it locally.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPut("{seriesID}/Images/{imageType}/Default")]
    public ActionResult<Image> SetSeriesDefaultImageForType([FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromRoute] ImageEntityType imageType, [FromBody] Image.Input.DefaultImageBody body,
        [FromQuery] RemoteUrlInclusion includeRemoteUrl = RemoteUrlInclusion.WhenUnavailable)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var image = _imageManager.GetImageByID(body.ID);
        if (image is null)
            return NotFound(ImageNotFound);

        var xref = _imageManager.SetPreferredImageForEntity(series, imageType, image);
        return new Image(ImageStub.Wrap(image, xref), false, null, includeRemoteUrl, _imageManager.GetTemplateUrlForSource(image.Source))
            .WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, new() { ImageType = imageType }));
    }

    /// <summary>
    /// Unset the default <see cref="Image"/> for the given <paramref name="imageType"/> for the <see cref="Series"/>.
    /// </summary>
    /// <param name="seriesID"></param>
    /// <param name="imageType">Primary, Backdrop, Banner, Logo, Disc</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpDelete("{seriesID}/Images/{imageType}/Default")]
    public ActionResult DeleteSeriesDefaultImageForType([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromRoute] ImageEntityType imageType)
    {
        // Check if the series exists and if the user can access the series.
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        // Check if a default image is set.
        var xref = _imageManager
            .GetImageCrossReferencesForEntity(series, new() { ImageType = imageType, IsPreferred = true }).FirstOrDefault();
        if (xref is null)
            return ValidationProblem("No default image for the selected type.");

        switch (xref)
        {
            // Unset the preferred if it's not a user xref, or if it's a user xref to a local image, which could not be fetched again.
            case var _ when xref.Source != MetadataSource.User || xref.ImageSource.IsLocal:
                _imageManager.UnsetPreferredImageForEntity(xref);
                break;
            // Otherwise remove the user created xref.
            default:
                _imageManager.RemoveImageCrossReference(xref);
                break;
        }

        // Don't return any content.
        return NoContent();
    }

    #endregion

    #region Enabled image

    /// <summary>
    /// Enable or disable an image of the given <paramref name="imageType"/> for the <see cref="Series"/>.
    /// </summary>
    /// <remarks>
    /// Every link the series sees the image through is changed, so an image it shows through a linked entry is enabled or disabled on that
    /// entry's link too. A link is shared by everything that shows the image through it, so this also changes the image for every other
    /// entry that sees it through that link. Unlike the preferred image, the enabled state is per link and not overridden per entry.
    /// </remarks>
    /// <param name="seriesID">Shoko Series ID</param>
    /// <param name="imageType">Primary, Backdrop, Banner, Logo, Disc</param>
    /// <param name="imageID">The image's ID, as <see cref="Image.UID"/> gives it.</param>
    /// <param name="body">The enabled state to set.</param>
    /// <param name="includeRemoteUrl">Whether to hand out a URL for fetching the image from its source. Defaults to only doing so when the server does not hold it locally.</param>
    /// <returns>The image, with the links the series sees it through.</returns>
    [Authorize("admin")]
    [HttpPost("{seriesID}/Images/{imageType}/{imageID:guid}/Enabled")]
    public ActionResult<Image> EnableSeriesImageForType(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromRoute] ImageEntityType imageType,
        [FromRoute] Guid imageID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Image.Input.EnableImageBody body,
        [FromQuery] RemoteUrlInclusion includeRemoteUrl = RemoteUrlInclusion.WhenUnavailable
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var image = _imageManager.GetImageByID(imageID);
        if (image is null)
            return NotFound(ImageNotFound);

        var xrefs = _imageManager.SetImageEnabledForEntity(series, imageType, image, body.Enabled);
        if (xrefs.Count is 0)
            return NotFound("The image is not shown for the series as that type.");

        return new Image(ImageStub.Wrap(image, xrefs[0]), false, null, includeRemoteUrl, _imageManager.GetTemplateUrlForSource(image.Source))
            .WithCrossReferences(_imageManager.GetCrossReferencesForImageList(series, new() { ImageType = imageType }));
    }

    #endregion

    #endregion

    #region Tags

    /// <summary>
    /// Get tags for Series with ID, optionally applying the given <see cref="TagFilter.Filter" />
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="filter"></param>
    /// <param name="excludeDescriptions"></param>
    /// <param name="orderByName">Order tags by name (and source) only. Don't use the tag weights for ordering.</param>
    /// <param name="onlyVerified">Only show verified tags.</param>
    /// <param name="includeCount">Include a count of series with each tag.</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/Tags")]
    public ActionResult<List<Tag>> GetSeriesTags(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] TagFilter.Filter filter = 0,
        [FromQuery] bool excludeDescriptions = false,
        [FromQuery] bool orderByName = false,
        [FromQuery] bool onlyVerified = true,
        [FromQuery] bool includeCount = false)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var anidb = series.AniDB_Anime;
        if (anidb == null)
        {
            return new List<Tag>();
        }

        return Series.GetTags(anidb, filter, excludeDescriptions, orderByName, onlyVerified, includeCount);
    }

    /// <summary>
    /// Get user tags for Series with ID.
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="excludeDescriptions">Exclude tag descriptions.</param>
    /// <param name="includeCount">Include a count of series with each tag.</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/Tags/User")]
    public ActionResult<List<Tag>> GetSeriesUserTags(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery] bool excludeDescriptions = false,
        [FromQuery] bool includeCount = false)
        => GetSeriesTags(seriesID, TagFilter.Filter.User | TagFilter.Filter.Invert, excludeDescriptions: excludeDescriptions, orderByName: true, onlyVerified: true, includeCount: includeCount);

    /// <summary>
    /// Add user tags for Series with ID.
    /// </summary>
    /// <param name="seriesID">Shoko ID.</param>
    /// <param name="body">Body containing the user tag ids to add.</param>
    /// <returns>No content if nothing was added, Created if any cross-references were added, otherwise an error action result.</returns>
    [HttpPost("{seriesID}/Tags/User")]
    [Authorize("admin")]
    public ActionResult AddSeriesUserTags(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Series.Input.AddOrRemoveUserTagsBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var added = _metadataService.AddCustomTagsToSeries(
            series,
            body.IDs.Select(id => _metadataService.GetCustomTagByID(id)).WhereNotNull()
        );
        if (!added)
            return NoContent();

        return Created();
    }

    /// <summary>
    /// Remove user tags for Series with ID.
    /// </summary>
    /// <param name="seriesID">Shoko ID.</param>
    /// <param name="body">Body containing the user tag ids to remove.</param>
    /// <returns>No content if nothing was removed, Ok if any cross-references were removed, otherwise an error action result.</returns>
    [HttpDelete("{seriesID}/Tags/User")]
    [Authorize("admin")]
    public ActionResult RemoveSeriesUserTags(
        [FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Series.Input.AddOrRemoveUserTagsBody body
    )
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        var removed = _metadataService.RemoveCustomTagsFromSeries(
            series,
            body.IDs.Select(id => _metadataService.GetCustomTagByID(id)).WhereNotNull()
        );
        if (!removed)
            return NoContent();

        return Ok();
    }

    #endregion

    #region Cast

    /// <summary>
    /// Get the cast listing for series with ID
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="roleType">Filter by role type</param>
    /// <returns></returns>
    [HttpGet("{seriesID}/Cast")]
    public ActionResult<List<Role>> GetSeriesCast([FromRoute, Range(1, int.MaxValue)] int seriesID,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] HashSet<CreatorRoleType>? roleType = null)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
        {
            return NotFound(SeriesNotFoundWithSeriesID);
        }

        if (!User.AllowedSeries(series))
        {
            return Forbid(SeriesForbiddenForUser);
        }

        return Series.GetCast(series.AniDB_ID, roleType);
    }

    #endregion

    #region Group

    /// <summary>
    /// Move the series to a new group, and update accordingly
    /// </summary>
    /// <param name="seriesID">Shoko ID</param>
    /// <param name="groupID"></param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPatch("{seriesID}/Move/{groupID}")]
    public ActionResult MoveSeries([FromRoute, Range(1, int.MaxValue)] int seriesID, [FromRoute, Range(1, int.MaxValue)] int groupID)
    {
        var series = _animeSeries.GetByID(seriesID);
        if (series == null)
            return NotFound(SeriesNotFoundWithSeriesID);

        if (!User.AllowedSeries(series))
            return Forbid(SeriesForbiddenForUser);

        var group = _animeGroups.GetByID(groupID);
        if (group == null)
            return ValidationProblem("No Group entry for the given groupID", "groupID");

        _groupManagementService.MoveSeries(series, group);

        return Ok();
    }

    #endregion

    #region Search

    /// <summary>
    /// Search for series with given query in name or tag
    /// </summary>
    /// <param name="query">target string</param>
    /// <param name="fuzzy">whether or not to use fuzzy search</param>
    /// <param name="limit">number of return items</param>
    /// <param name="searchById">Enable search by anidb anime id.</param>
    /// <returns>List<see cref="Series.SearchResult"/></returns>
    [HttpGet("Search")]
    public ActionResult<IEnumerable<Series.SearchResult>> SearchQuery([FromQuery] string query = "", [FromQuery] bool fuzzy = true,
        [FromQuery, Range(0, 1000)] int limit = 50, [FromQuery] bool searchById = false)
        => SearchInternal(query, fuzzy, limit, searchById);

    /// <summary>
    /// Search for series with given query in name or tag
    /// </summary>
    /// <param name="query">target string</param>
    /// <param name="fuzzy">whether or not to use fuzzy search</param>
    /// <param name="limit">number of return items</param>
    /// <param name="searchById">Enable search by anidb anime id.</param>
    /// <returns>List<see cref="Series.SearchResult"/></returns>
    [Obsolete("Use the other endpoint instead.")]
    [HttpGet("Search/{query}")]
    public ActionResult<IEnumerable<Series.SearchResult>> SearchPath([FromRoute] string query, [FromQuery] bool fuzzy = true,
        [FromQuery, Range(0, 1000)] int limit = 50, [FromQuery] bool searchById = false)
        => SearchInternal(HttpUtility.UrlDecode(query), fuzzy, limit, searchById);

    [NonAction]
    internal ActionResult<IEnumerable<Series.SearchResult>> SearchInternal(string query, bool fuzzy = true, int limit = 50, bool searchById = false)
    {
        var flags = SeriesSearch.SearchFlags.Titles;
        if (fuzzy)
            flags |= SeriesSearch.SearchFlags.Fuzzy;

        return SeriesSearch.SearchSeries(User, query, limit, flags, searchById: searchById)
            .Select(result => new Series.SearchResult(result, User.ID))
            .ToList();
    }

    /// <summary>
    /// Search the title dump for the given query or directly using the anidb id.
    /// </summary>
    /// <param name="query">Query to search for</param>
    /// <param name="fuzzy">Indicates fuzzy-matching should be used for the search.</param>
    /// <param name="local">Only search for results in the local collection if it's true and only search for results not in the local collection if false. Omit to include both.</param>
    /// <param name="includeTitles">Include titles in the results.</param>
    /// <param name="searchById">Enable search by anidb anime id.</param>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <returns></returns>
    [HttpGet("AniDB/Search")]
    public ActionResult<ListResult<AnidbAnime>> AnidbSearchQuery([FromQuery] string query = "",
        [FromQuery] bool fuzzy = true,
        [FromQuery] bool? local = null,
        [FromQuery] bool includeTitles = true,
        [FromQuery] bool searchById = true,
        [FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1)
        => AnidbSearchInternal(query, fuzzy, local, searchById, includeTitles, pageSize, page);

    /// <summary>
    /// Search the title dump for the given query or directly using the anidb id.
    /// </summary>
    /// <param name="query">Query to search for</param>
    /// <param name="fuzzy">Indicates fuzzy-matching should be used for the search.</param>
    /// <param name="local">Only search for results in the local collection if it's true and only search for results not in the local collection if false. Omit to include both.</param>
    /// <param name="includeTitles">Include titles in the results.</param>
    /// <param name="searchById">Enable search by anidb anime id.</param>
    /// <param name="pageSize">The page size.</param>
    /// <param name="page">The page index.</param>
    /// <returns></returns>
    [Obsolete("Use the other endpoint instead.")]
    [HttpGet("AniDB/Search/{query}")]
    public ActionResult<ListResult<AnidbAnime>> AnidbSearchPath([FromRoute] string query,
        [FromQuery] bool fuzzy = true,
        [FromQuery] bool? local = null,
        [FromQuery] bool includeTitles = true,
        [FromQuery] bool searchById = true,
        [FromQuery, Range(0, 100)] int pageSize = 50,
        [FromQuery, Range(1, int.MaxValue)] int page = 1)
        => AnidbSearchInternal(HttpUtility.UrlDecode(query), fuzzy, local, searchById, includeTitles, pageSize, page);

    [NonAction]
    internal ListResult<AnidbAnime> AnidbSearchInternal(
        string query,
        bool fuzzy = true,
        bool? local = null,
        bool searchById = true,
        bool includeTitles = true,
        int pageSize = 50,
        int page = 1
    )
    {
        // We're searching using the anime ID, so first check the local db then the title cache for a match.
        if (searchById && int.TryParse(query, out var animeID))
        {
            var anime = _anidbAnime.GetByAnimeID(animeID);
            if (anime is not null)
            {
                return User.AllowedAnime(anime) ? new(1, [new(anime, includeTitles: includeTitles)]) : new();
            }

            // Check the title cache for a match.
            var result = _titleHelper.SearchAnimeID(animeID);
            if (result is not null)
            {
                return new(1, [new(result, includeTitles: includeTitles)]);
            }

            return new();
        }

        // Return all known entries on anidb if no query is given.
        if (string.IsNullOrEmpty(query))
            return _titleHelper.GetAll()
                .OrderBy(anime => anime.AnimeID)
                .Select(result =>
                {
                    var series = _animeSeries.GetByAnimeID(result.AnimeID);
                    if ((local.HasValue && series is null == local.Value) || IsHiddenAnime(result.AnimeID))
                        return null;

                    return new AnidbAnime(result, series, includeTitles);
                })
                .WhereNotNull()
                .ToListResult(page, pageSize);

        // Search the title cache for anime matching the query.
        return _titleHelper.SearchTitle(query, fuzzy)
            .Select(result =>
            {
                var series = _animeSeries.GetByAnimeID(result.Result.AnimeID);
                if ((local.HasValue && series is null == local.Value) || IsHiddenAnime(result.Result.AnimeID))
                    return null;

                return new AnidbAnime(result.Result, series, includeTitles);
            })
            .WhereNotNull()
            .ToListResult(page, pageSize);
    }

    /// <summary>
    /// Whether the user's restricted tags hide an AniDB anime. Only an anime
    /// stored locally has tags to check, so one known only from the title
    /// list is never hidden.
    /// </summary>
    /// <param name="animeID">The AniDB anime ID.</param>
    /// <returns><c>true</c> when the anime is hidden from the user.</returns>
    private bool IsHiddenAnime(int animeID)
        => User.HasRestrictions() && _anidbAnime.GetByAnimeID(animeID) is { } anime && !User.AllowedAnime(anime);

    /// <summary>
    /// Searches for series whose title starts with a string
    /// </summary>
    /// <param name="query"></param>
    /// <param name="limit"></param>
    /// <returns></returns>
    [HttpGet("StartsWith/{query}")]
    public ActionResult<List<Series.SearchResult>> StartsWith([FromRoute] string query,
        [FromQuery] int limit = int.MaxValue)
    {
        var user = User;
        query = query.ToLowerInvariant();

        var seriesList = new List<Series.SearchResult>();
        var tempSeries = new ConcurrentDictionary<AnimeSeries, string>();
        var allSeries = _animeSeries.GetAll()
            .Where(user.AllowedSeries)
            .AsParallel();

        #region Search_TitlesOnly

        allSeries.ForAll(a => CheckTitlesStartsWith(a, query, ref tempSeries, limit));
        var series =
            tempSeries.OrderBy(a => a.Value).ToDictionary(a => a.Key, a => a.Value);

        foreach (var (ser, match) in series)
        {
            seriesList.Add(new Series.SearchResult(new() { Result = ser, Match = match }, User.ID));
            if (seriesList.Count >= limit)
            {
                break;
            }
        }

        #endregion

        return seriesList;
    }

    /// <summary>
    /// Get the series that reside in the path that ends with <param name="path"></param>
    /// </summary>
    /// <returns></returns>
    [HttpGet("PathEndsWith/{*path}")]
    public ActionResult<List<Series>> PathEndsWith([FromRoute] string path)
    {
        var user = User;
        var query = path;
        if (query.Contains('%') || query.Contains('+'))
        {
            query = Uri.UnescapeDataString(query);
        }

        if (query.Contains('%'))
        {
            query = Uri.UnescapeDataString(query);
        }

        query = query.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
        // There should be no circumstance where FullServerPath has no Directory Name, unless you have missing managed folders
        return _videoLocalPlaces.GetAll()
            .Where(a =>
            {
                if (a.Path == null) return false;
                var dir = Path.GetDirectoryName(a.Path);
                return dir is not null && dir.EndsWith(query, StringComparison.OrdinalIgnoreCase);
            })
            .SelectMany(a => a.VideoLocal?.AnimeEpisodes ?? Enumerable.Empty<AnimeEpisode>())
            .DistinctBy(a => a.AnimeSeriesID)
            .Select(a => a.AnimeSeries)
            .WhereNotNull()
            .Where(user.AllowedSeries)
            .Select(a => new Series(a, User.ID))
            .ToList();
    }

    #region Helpers

    [NonAction]
    private static void CheckTitlesStartsWith(AnimeSeries a, string query,
        ref ConcurrentDictionary<AnimeSeries, string> series, int limit)
    {
        if (series.Count >= limit)
        {
            return;
        }

        var titles = a.AniDB_Anime?.GetAllTitles();
        if (titles is null || titles.Count == 0)
        {
            return;
        }

        var match = string.Empty;
        foreach (var title in titles)
        {
            if (string.IsNullOrEmpty(title))
            {
                continue;
            }

            if (title.StartsWith(query, StringComparison.InvariantCultureIgnoreCase))
            {
                match = title;
            }
        }

        // Keep the lowest distance
        if (match != string.Empty)
        {
            series.TryAdd(a, match);
        }
    }

    #endregion

    #endregion

    /// <summary>
    /// Get a list of all years that series that you have aired in. One Piece would return every year from 1999 to preset (assuming it's still airing *today*)
    /// </summary>
    /// <returns></returns>
    [HttpGet("Years")]
    public ActionResult<IEnumerable<int>> GetAllYears()
        => _animeSeries.GetAllYears().ToList();

    /// <summary>
    /// Get a list of all years and seasons (2024 Winter) that series that you have aired in. One Piece would return every Season from 1999 Fall to preset (assuming it's still airing *today*)
    /// </summary>
    /// <returns></returns>
    [HttpGet("Seasons")]
    public ActionResult<IEnumerable<SeasonWithYear>> GetAllSeasons()
        => _animeSeries.GetAllSeasons().Select(a => new SeasonWithYear(a.Year, a.Season)).Order().ToList();
}
