using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Events;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Metadata.Shoko;

namespace Shoko.Abstractions.Metadata.Services;

/// <summary>
/// Provides functionality for interacting with metadata from various providers,
/// including Shoko and other providers.
/// </summary>
public interface IMetadataService
{
    #region Resource Providers

    /// <summary>
    ///   Gets a read-only list of the resource providers registered with the
    ///   service.
    /// </summary>
    IReadOnlyList<IResourceResolver> ResourceResolvers { get; }

    /// <summary>
    ///   Collects additional <see cref="Resource"/> entries for
    ///   <paramref name="entity"/> from all registered
    ///   <see cref="IResourceResolver"/> instances.
    /// </summary>
    /// <param name="entity">
    ///   The entity to gather resources for.  The entity's own
    ///   <see cref="IWithResources.Resources"/> getter should call this method
    ///   and append the result to its built-in list.
    /// </param>
    /// <returns>
    ///   A flattened sequence of resources contributed by all applicable
    ///   providers, or an empty sequence if none apply.
    /// </returns>
    IEnumerable<Resource> GatherResourcesForEntity(IWithResources entity);

    #endregion

    #region Batches

    /// <summary>
    ///   Begins a batch, so the writes made in the current flow until it is
    ///   disposed are told of together: each entry whose texts changed is
    ///   told of as updated once, through the event of its own kind, and the
    ///   links written are reported in one
    ///   <see cref="IMetadataLinkingService.LinksChanged"/> event.
    /// </summary>
    /// <remarks>
    ///   A batch begun inside an open one joins it, and everything is told of
    ///   once the outermost batch is disposed, for the actor who began it. An
    ///   entry whose texts were added and removed again in the batch is not
    ///   told of.
    /// </remarks>
    /// <param name="options">How the batch tells of its writes, or <c>null</c> to take every option from the outer batch or the flow.</param>
    /// <returns>The batch, to dispose once the writes are done.</returns>
    IDisposable BeginBatch(MetadataBatchOptions? options = null);

    #endregion

    #region Lookup

    /// <summary>
    ///   Gets a read-only list of the metadata resolvers registered with the
    ///   service, in plugin load order. Each source and kind is taken by the
    ///   first resolver claiming it; a pair on a core source, or one another
    ///   resolver already took, is refused, and a resolver left with no pair
    ///   is left out.
    /// </summary>
    IReadOnlyList<IMetadataResolver> MetadataResolvers { get; }

    /// <summary>
    ///   Looks up any entry by its identifier, of any kind and from whichever
    ///   source it names.
    /// </summary>
    /// <remarks>
    ///   The core answers <c>shoko</c>, <c>user</c>, <c>generated</c> and
    ///   <c>anidb</c> itself. Other sources ask the
    ///   <see cref="IMetadataResolver"/> that took the source and kind, then the
    ///   metadata stores; orderings and their groups come from
    ///   <see cref="IMetadataOrderingService"/>. A removed plugin's stored
    ///   entries still resolve; a source that only links resolves to nothing.
    /// </remarks>
    /// <param name="id">The entry, e.g. <c>anidb://series/1</c>.</param>
    /// <returns>The entry, or <c>null</c> when nothing holds it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    IMetadata? GetEntry(MetadataGuid id);

    /// <summary>
    ///   Looks up an entry by its identifier, as
    ///   <see cref="GetEntry(MetadataGuid)"/> does, when it is a
    ///   <typeparamref name="TMetadata"/>.
    /// </summary>
    /// <typeparam name="TMetadata">
    ///   The type wanted, e.g. <see cref="ISeries"/> or a plugin's own entry
    ///   type. An ID of another of the core's kinds than the one the type is
    ///   finds nothing without a lookup; an ID of a kind a plugin registered
    ///   is always looked up.
    /// </typeparam>
    /// <param name="id">The entry, e.g. <c>tmdb://studio/1</c>.</param>
    /// <returns>
    ///   The entry, or <c>null</c> when nothing holds it or it is
    ///   not a <typeparamref name="TMetadata"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    TMetadata? GetEntry<TMetadata>(MetadataGuid id) where TMetadata : class, IMetadata;

    /// <summary>
    ///   Looks up a series by its identifier, as
    ///   <see cref="GetEntry{TMetadata}(MetadataGuid)"/> does.
    /// </summary>
    /// <param name="id">The series, e.g. <c>tmdb://series/1</c>.</param>
    /// <returns>The series, or <c>null</c> when nothing holds it or the ID names another kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    ISeries? GetSeries(MetadataGuid id);

    /// <summary>
    ///   Looks up a series as one of its orderings presents it: the
    ///   ordering's <see cref="IOrdering.Series"/>, whose seasons are the
    ///   ordering's groups and whose episodes are numbered there.
    /// </summary>
    /// <param name="id">The series.</param>
    /// <param name="orderingID">The ordering; the series' default ordering gives the series itself.</param>
    /// <returns>
    ///   The series in the ordering, or <c>null</c> when the series or the
    ///   ordering is not found, or the ordering orders another series.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="orderingID"/> is <c>null</c>.</exception>
    ISeries? GetSeries(MetadataGuid id, MetadataGuid orderingID);

    /// <summary>
    ///   Looks up a season by its identifier, as
    ///   <see cref="GetEntry{TMetadata}(MetadataGuid)"/> does: one of a
    ///   series' own seasons, or a group of a stored ordering.
    /// </summary>
    /// <param name="id">The season.</param>
    /// <returns>The season, or <c>null</c> when nothing holds it or the ID names another kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    ISeason? GetSeason(MetadataGuid id);

    /// <summary>
    ///   Looks up an episode by its identifier, as
    ///   <see cref="GetEntry{TMetadata}(MetadataGuid)"/> does.
    /// </summary>
    /// <param name="id">The episode.</param>
    /// <returns>The episode, or <c>null</c> when nothing holds it or the ID names another kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    IEpisode? GetEpisode(MetadataGuid id);

    /// <summary>
    ///   Looks up an episode as one of its series' orderings presents it:
    ///   the untyped <see cref="IEpisodeOrderingInformation.Episode"/> of its
    ///   first place there, numbered and typed by that place, with synthesized
    ///   titles in that numbering.
    /// </summary>
    /// <param name="id">The episode.</param>
    /// <param name="orderingID">The ordering; the series' default ordering gives the episode itself.</param>
    /// <returns>
    ///   The episode in the ordering, or <c>null</c> when the episode or the
    ///   ordering is not found, the ordering orders another series, or the
    ///   episode has no place in it.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="orderingID"/> is <c>null</c>.</exception>
    IEpisode? GetEpisode(MetadataGuid id, MetadataGuid orderingID);

    /// <summary>
    ///   Looks up a movie by its identifier, as
    ///   <see cref="GetEntry{TMetadata}(MetadataGuid)"/> does.
    /// </summary>
    /// <param name="id">The movie.</param>
    /// <returns>The movie, or <c>null</c> when nothing holds it or the ID names another kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    IMovie? GetMovie(MetadataGuid id);

    /// <summary>
    ///   Looks up a collection by its identifier, as
    ///   <see cref="GetEntry{TMetadata}(MetadataGuid)"/> does.
    /// </summary>
    /// <remarks>
    ///   A collection that is not stored is queued for a fetch through the
    ///   collection provider of its source, when one has the collection kind
    ///   enabled and a linked film names it, so a later read finds it.
    /// </remarks>
    /// <param name="id">The collection.</param>
    /// <returns>The collection, or <c>null</c> when nothing holds it or the ID names another kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    ICollection? GetCollection(MetadataGuid id);

    /// <summary>
    ///   Looks up the stored collections a series, movie or group is in, from
    ///   the same places as <see cref="GetEntry(MetadataGuid)"/>.
    /// </summary>
    /// <remarks>
    ///   A TMDB movie is in the TMDB collection it names, a Shoko series in
    ///   its group and a Shoko group in its parent, and a plugin source's
    ///   entry in the collections its collection store holds it in. A
    ///   collection that is not stored is left out.
    /// </remarks>
    /// <param name="member">The series, movie or group, e.g. <c>tmdb://movie/81</c>.</param>
    /// <returns>The collections, or an empty list when it is in none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="member"/> is <c>null</c>.</exception>
    IReadOnlyList<ICollection> GetCollectionsWith(MetadataGuid member);

    #endregion

    #region Site URLs

    /// <summary>
    ///   Gets the address of an entry's own page on its source's site, such as
    ///   an anime's page on AniDB.
    /// </summary>
    /// <remarks>
    ///   Asks the <see cref="IMetadataResolver"/> that took the entry's source
    ///   and kind, then the source's series provider for a series, season or
    ///   episode, or its movie provider for a movie or collection, enabled or
    ///   not. A throwing implementation is logged and answers nothing.
    /// </remarks>
    /// <param name="entry">The entry.</param>
    /// <returns>
    ///   The absolute URL, or <c>null</c> when nobody owns the
    ///   entry's source and kind or the entry has no page.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <c>null</c>.</exception>
    string? GetSiteUrl(IMetadata entry);

    /// <summary>
    ///   Gets the address of an entry's own page on its source's site, as
    ///   <see cref="GetSiteUrl(IMetadata)"/> does, looking the entry up first.
    /// </summary>
    /// <remarks>
    ///   An entry nothing holds, such as a search hit not stored yet, is asked
    ///   about as a bare <see cref="IMetadata"/> carrying only its ID.
    /// </remarks>
    /// <param name="id">The entry, e.g. <c>anidb://series/1</c>.</param>
    /// <returns>
    ///   The absolute URL, or <c>null</c> when nobody owns the
    ///   entry's source and kind or the entry has no page.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <c>null</c>.</exception>
    string? GetSiteUrl(MetadataGuid id);

    #endregion

    #region Movie

    /// <summary>
    /// Dispatched when movie metadata from any provider is added.
    /// </summary>
    event EventHandler<MovieInfoUpdatedEventArgs> MovieAdded;

    /// <summary>
    /// Dispatched when movie metadata from any provider is updated.
    /// </summary>
    event EventHandler<MovieInfoUpdatedEventArgs> MovieUpdated;

    /// <summary>
    /// Dispatched when movie metadata from any provider is removed.
    /// </summary>
    event EventHandler<MovieInfoUpdatedEventArgs> MovieRemoved;

    /// <summary>
    /// Looks up all movies from a given metadata source as an enumerable list.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <returns>A collection of movies if found, otherwise an empty collection.</returns>
    IEnumerable<IMovie> GetAllMoviesForSource(MetadataSource source);

    #endregion

    #region Episode

    /// <summary>
    /// Dispatched when episode metadata from any provider is added.
    /// </summary>
    event EventHandler<EpisodeInfoUpdatedEventArgs> EpisodeAdded;

    /// <summary>
    /// Dispatched when episode metadata from any provider is updated.
    /// </summary>
    event EventHandler<EpisodeInfoUpdatedEventArgs> EpisodeUpdated;

    /// <summary>
    /// Dispatched when episode metadata from any provider is removed.
    /// </summary>
    event EventHandler<EpisodeInfoUpdatedEventArgs> EpisodeRemoved;

    /// <summary>
    /// Looks up all episodes from a given metadata source as an enumerable list.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <returns>A collection of episodes if found, otherwise an empty collection.</returns>
    IEnumerable<IEpisode> GetAllEpisodesForSource(MetadataSource source);

    /// <summary>
    /// Looks up all shoko episodes as an enumerable list.
    /// </summary>
    /// <returns>A collection of episodes if found, otherwise an empty collection.</returns>
    IEnumerable<IShokoEpisode> GetAllShokoEpisodes();

    /// <summary>
    /// Looks up a shoko episode by its ID.
    /// </summary>
    /// <param name="episodeID">The ID of the episode.</param>
    /// <returns>The episode if found, otherwise <c>null</c>.</returns>
    IShokoEpisode? GetShokoEpisodeByID(int episodeID);

    /// <summary>
    /// Looks up a shoko episode by its AniDB ID.
    /// </summary>
    /// <param name="anidbEpisodeID">The AniDB ID of the episode.</param>
    /// <returns>The episode if found, otherwise <c>null</c>.</returns>
    IShokoEpisode? GetShokoEpisodeByAnidbID(int anidbEpisodeID);

    /// <summary>
    ///   Gets the Shoko episodes missing a file: aired regular episodes, not
    ///   hidden, with no file linked, and released by at least one of the
    ///   anime's AniDB release groups when AniDB lists any. A part another
    ///   layout of a movie or OVA covers is left out, as in the series'
    ///   missing episode counts.
    /// </summary>
    /// <param name="collecting">
    ///   <c>true</c> to keep only the episodes released by an AniDB release
    ///   group the collection has files of the same anime from.
    /// </param>
    /// <param name="series">
    ///   The series to look in, or <c>null</c> for every series.
    /// </param>
    /// <returns>
    ///   The missing episodes, ordered by anime, episode type and number.
    /// </returns>
    IReadOnlyList<IShokoEpisode> GetMissingShokoEpisodes(bool collecting = false, IShokoSeries? series = null);

    #endregion

    #region Season

    /// <summary>
    /// Dispatched when season metadata from any provider is added.
    /// </summary>
    event EventHandler<SeasonInfoUpdatedEventArgs> SeasonAdded;

    /// <summary>
    /// Dispatched when season metadata from any provider is updated.
    /// </summary>
    event EventHandler<SeasonInfoUpdatedEventArgs> SeasonUpdated;

    /// <summary>
    /// Dispatched when season metadata from any provider is removed.
    /// </summary>
    event EventHandler<SeasonInfoUpdatedEventArgs> SeasonRemoved;

    /// <summary>
    /// Looks up all seasons from a given metadata source as an enumerable list.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <param name="includeAlternativeSeasons">Determines if alternative seasons should be included.</param>
    /// <returns>A collection of seasons if found, otherwise an empty collection.</returns>
    IEnumerable<ISeason> GetAllSeasonsForSource(MetadataSource source, bool includeAlternativeSeasons = false);

    #endregion

    #region Series

    /// <summary>
    /// Dispatched when series metadata from any provider is added.
    /// </summary>
    event EventHandler<SeriesInfoUpdatedEventArgs> SeriesAdded;

    /// <summary>
    /// Dispatched when series metadata from any provider is updated.
    /// </summary>
    event EventHandler<SeriesInfoUpdatedEventArgs> SeriesUpdated;

    /// <summary>
    /// Dispatched when series metadata from any provider is removed.
    /// </summary>
    event EventHandler<SeriesInfoUpdatedEventArgs> SeriesRemoved;

    /// <summary>
    /// Looks up all series from a given metadata source as an enumerable list.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <returns>A collection of series if found, otherwise an empty collection.</returns>
    IEnumerable<ISeries> GetAllSeriesForSource(MetadataSource source);

    /// <summary>
    /// Looks up all shoko series as an enumerable list.
    /// </summary>
    /// <returns>A collection of series if found, otherwise an empty collection.</returns>
    IEnumerable<IShokoSeries> GetAllShokoSeries();

    /// <summary>
    /// Looks up a shoko series by its ID.
    /// </summary>
    /// <param name="seriesID">The ID of the series.</param>
    /// <returns>The series if found, otherwise <c>null</c>.</returns>
    IShokoSeries? GetShokoSeriesByID(int seriesID);

    /// <summary>
    /// Looks up a shoko series by its AniDB ID.
    /// </summary>
    /// <param name="anidbSeriesID">The AniDB ID of the series.</param>
    /// <returns>The series if found, otherwise <c>null</c>.</returns>
    IShokoSeries? GetShokoSeriesByAnidbID(int anidbSeriesID);

    /// <summary>
    ///   Deletes a series with its episodes, the records of its files and its
    ///   links to every source, and updates or removes its group.
    /// </summary>
    /// <param name="series">The series to delete.</param>
    /// <param name="deleteFiles">
    ///   If <c>true</c>, the series' files are deleted from disk too; their
    ///   records go either way.
    /// </param>
    /// <param name="purgeAnidbAnime">
    ///   If <c>true</c>, the cached AniDB anime is purged as well.
    /// </param>
    /// <param name="removeFromMylist">
    ///   If <c>true</c>, purging the AniDB anime takes its releases off the
    ///   AniDB MyList. Only used with <paramref name="purgeAnidbAnime"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="series"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="series"/> is not an <c>AnimeSeries</c> instance.</exception>
    Task DeleteShokoSeries(IShokoSeries series, bool deleteFiles = false, bool purgeAnidbAnime = false, bool removeFromMylist = true);

    #region Series | Custom Tags

    /// <summary>
    ///   Dispatched when a custom tag is created.
    /// </summary>
    event EventHandler<CustomTagChangedEventArgs>? CustomTagAdded;

    /// <summary>
    ///   Dispatched when a custom tag's name or overview changes.
    /// </summary>
    event EventHandler<CustomTagChangedEventArgs>? CustomTagUpdated;

    /// <summary>
    ///   Dispatched when a custom tag is deleted. Its links to series go with
    ///   it, without a <see cref="SeriesCustomTagsChanged"/> per series.
    /// </summary>
    event EventHandler<CustomTagChangedEventArgs>? CustomTagRemoved;

    /// <summary>
    ///   Dispatched when custom tags are added to or removed from a series.
    /// </summary>
    event EventHandler<SeriesCustomTagsChangedEventArgs>? SeriesCustomTagsChanged;

    /// <summary>
    /// Looks up all custom tags as an enumerable list.
    /// </summary>
    /// <returns>A collection of custom tags if found, otherwise an empty collection.</returns>
    IEnumerable<IShokoTag> GetAllCustomTags();

    /// <summary>
    /// Looks up a custom tag by its ID.
    /// </summary>
    /// <param name="tagID">The ID of the custom tag.</param>
    /// <returns>The custom tag if found, otherwise <c>null</c>.</returns>
    IShokoTag? GetCustomTagByID(int tagID);

    /// <summary>
    /// Creates a custom tag with the given name and optional overview.
    /// </summary>
    /// <param name="data">The custom tag data.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="data"/> is <c>null</c> or <see cref="CustomTagData.Name"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <see cref="CustomTagData.Name"/> is empty.</exception>
    /// <exception cref="DuplicateNameException">Thrown when a tag with the same name already exists.</exception>
    /// <returns>The created custom tag.</returns>
    IShokoTag CreateCustomTag(CustomTagData data);

    /// <summary>
    /// Updates a custom tag with the given name and optional overview.
    /// </summary>
    /// <param name="tag">The custom tag to update.</param>
    /// <param name="data">The custom tag update data.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="data"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="tag"/> is not a stored custom tag.</exception>
    /// <exception cref="DuplicateNameException">Thrown when another tag already has the new name.</exception>
    /// <returns>The updated custom tag.</returns>
    IShokoTag UpdateCustomTag(IShokoTag tag, CustomTagUpdateData data);

    /// <summary>
    /// Deletes a custom tag, and removes it from all series.
    /// </summary>
    /// <param name="tag">The custom tag to delete.</param>
    void DeleteCustomTag(IShokoTag tag);

    /// <summary>
    /// Adds custom tags to a series.
    /// </summary>
    /// <param name="series">The series to add the custom tags to.</param>
    /// <param name="tags">The custom tags to add.</param>
    /// <returns><c>true</c> if any custom tags were added, otherwise <c>false</c>.</returns>
    bool AddCustomTagsToSeries(IShokoSeries series, IEnumerable<IShokoTag> tags);

    /// <summary>
    /// Removes custom tags from a series.
    /// </summary>
    /// <param name="series">The series to remove the custom tags from.</param>
    /// <param name="tags">The custom tags to remove.</param>
    /// <returns><c>true</c> if any custom tags were removed, otherwise <c>false</c>.</returns>
    bool RemoveCustomTagsFromSeries(IShokoSeries series, IEnumerable<IShokoTag> tags);

    /// <summary>
    /// Clears all custom tags for a series.
    /// </summary>
    /// <param name="series">The series to clear the custom tags for.</param>
    /// <returns><c>true</c> if any custom tags were cleared, otherwise <c>false</c>.</returns>
    bool ClearCustomTagsForSeries(IShokoSeries series);

    #endregion

    #endregion

    #region Genres & Studios

    /// <summary>
    ///   The options <see cref="GetMergedGenres"/> and
    ///   <see cref="GetMergedStudios"/> use when a call gives none. Setting
    ///   them saves them.
    /// </summary>
    MetadataMergeOptions MergeOptions { get; set; }

    /// <summary>
    ///   Gets an AniDB anime's genres, merged with those of the series and
    ///   movies of other sources it is linked to.
    /// </summary>
    /// <remarks>
    ///   AniDB's genres are its verified genre tags that are neither spoilers nor
    ///   plot tags, heaviest first; another source's are its genre tags that are
    ///   neither spoilers nor restricted. Names are matched ignoring case,
    ///   spacing, punctuation and diacritics, and the highest ranked source's
    ///   spelling is kept. Genres are ranked by how many sources list them, then
    ///   by source rank, then by the order a source lists them in.
    /// </remarks>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="options">The options to merge by, or <c>null</c> for <see cref="MergeOptions"/>.</param>
    /// <returns>The genres, each from the highest ranked source listing it, the ones most sources agree on first, at most the options' limit.</returns>
    IReadOnlyList<ITag> GetMergedGenres(int anidbAnimeID, MetadataMergeOptions? options = null);

    /// <summary>
    ///   Gets an AniDB anime's animation studios, merged with those of the
    ///   series and movies of other sources it is linked to.
    /// </summary>
    /// <remarks>
    ///   The animation studios of each source by rank, a name a higher ranked
    ///   source gave not repeated, matched as genre names are; when no source
    ///   names an animation studio, the untyped studios of the highest ranked
    ///   source with any fill in.
    /// </remarks>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="options">The options to merge by, or <c>null</c> for <see cref="MergeOptions"/>.</param>
    /// <returns>The studios, by source rank.</returns>
    IReadOnlyList<IStudio> GetMergedStudios(int anidbAnimeID, MetadataMergeOptions? options = null);

    #endregion

    #region Cross-References

    /// <summary>
    ///   Looks up the series-level cross-references for an anime.
    /// </summary>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="source">Limit the result to one source, or every source when omitted.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    IReadOnlyList<IMetadataSeriesCrossReference> GetSeriesCrossReferences(int anidbAnimeID, MetadataSource? source = null);

    /// <summary>
    ///   Looks up the film-level cross-references for an episode.
    /// </summary>
    /// <param name="anidbEpisodeID">The AniDB episode ID.</param>
    /// <param name="source">Limit the result to one source, or every source when omitted.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    IReadOnlyList<IMetadataMovieCrossReference> GetMovieCrossReferences(int anidbEpisodeID, MetadataSource? source = null);

    /// <summary>
    ///   Looks up the film-level cross-references across a whole anime.
    /// </summary>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="source">Limit the result to one source, or every source when omitted.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    IReadOnlyList<IMetadataMovieCrossReference> GetMovieCrossReferencesForSeries(int anidbAnimeID, MetadataSource? source = null);

    /// <summary>
    ///   Looks up the season-level cross-references for an anime.
    /// </summary>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="source">Limit the result to one source, or every source when omitted.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    IReadOnlyList<IMetadataSeasonCrossReference> GetSeasonCrossReferences(int anidbAnimeID, MetadataSource? source = null);

    /// <summary>
    ///   Looks up the episode-level cross-references for an episode.
    /// </summary>
    /// <param name="anidbEpisodeID">The AniDB episode ID.</param>
    /// <param name="source">Limit the result to one source, or every source when omitted.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    IReadOnlyList<IMetadataEpisodeCrossReference> GetEpisodeCrossReferences(int anidbEpisodeID, MetadataSource? source = null);

    /// <summary>
    ///   Looks up the episode-level cross-references across a whole anime.
    /// </summary>
    /// <param name="anidbAnimeID">The AniDB anime ID.</param>
    /// <param name="source">Limit the result to one source, or every source when omitted.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    IReadOnlyList<IMetadataEpisodeCrossReference> GetEpisodeCrossReferencesForSeries(int anidbAnimeID, MetadataSource? source = null);

    /// <summary>
    ///   Looks up every cross-reference pointing at one provider entry.
    /// </summary>
    /// <remarks>
    ///   The reverse direction of the others: it answers which Shoko entries
    ///   claim a provider entry, without having to load that entry first.
    /// </remarks>
    /// <param name="entry">The provider entry, as the cross-references name it.</param>
    /// <returns>The cross-references, or an empty collection if there are none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <c>null</c>.</exception>
    IReadOnlyList<IMetadataCrossReference> GetCrossReferencesForProviderEntry(MetadataGuid entry);

    #endregion

    #region Collection

    /// <summary>
    ///   Dispatched when a source's collection is added to the collection
    ///   store, or a Shoko group is created.
    /// </summary>
    event EventHandler<CollectionInfoUpdatedEventArgs>? CollectionAdded;

    /// <summary>
    ///   Dispatched when a stored collection's members, texts or images
    ///   change, or a Shoko group is updated.
    /// </summary>
    event EventHandler<CollectionInfoUpdatedEventArgs>? CollectionUpdated;

    /// <summary>
    ///   Dispatched when a collection is removed from the collection store,
    ///   or a Shoko group is deleted.
    /// </summary>
    event EventHandler<CollectionInfoUpdatedEventArgs>? CollectionRemoved;

    /// <summary>
    ///   Looks up all collections from a given metadata source as an enumerable list.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <returns>A collection of collections if found, otherwise an empty collection.</returns>
    IEnumerable<ICollection> GetAllCollectionsForSource(MetadataSource source);

    /// <summary>
    /// Looks up all shoko groups as an enumerable list.
    /// </summary>
    /// <returns>A collection of groups if found, otherwise an empty collection.</returns>
    IEnumerable<IShokoGroup> GetAllShokoGroups();

    /// <summary>
    /// Looks up a shoko group by its ID.
    /// </summary>
    /// <param name="groupID">The ID of the group.</param>
    /// <returns>The group if found, otherwise <c>null</c>.</returns>
    IShokoGroup? GetShokoGroupByID(int groupID);

    #endregion

    #region People

    /// <summary>
    ///   Looks up all creators from a given metadata source.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <returns>The creators, stubs included, or an empty collection.</returns>
    IEnumerable<ICreator> GetAllCreatorsForSource(MetadataSource source);

    /// <summary>
    ///   Looks up all characters from a given metadata source.
    /// </summary>
    /// <param name="source">The metadata source to look up.</param>
    /// <returns>The characters, stubs included, or an empty collection.</returns>
    IEnumerable<ICharacter> GetAllCharactersForSource(MetadataSource source);

    #endregion

}
