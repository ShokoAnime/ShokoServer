using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using NHibernate;
using Shoko.Abstractions.Utilities;
using Shoko.Server.Databases;
using Shoko.Server.Exceptions;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.NHibernate;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached;

public class VideoLocal_PlaceRepository(DatabaseFactory databaseFactory, ILogger<VideoLocal_PlaceRepository> logger) : BaseCachedRepository<VideoLocal_Place, int>(databaseFactory)
{
    private readonly ILogger<VideoLocal_PlaceRepository> _logger = logger;

    private PocoIndex<int, VideoLocal_Place, int>? _videoLocalIDs;

    private PocoIndex<int, VideoLocal_Place, int>? _managedFolderIDs;

    private PocoIndex<int, VideoLocal_Place, string>? _paths;

    private PocoIndex<int, VideoLocal_Place, int>? _primaryLocationIDs;

    protected override void OnBeginSave(VideoLocal_Place obj)
    {
        if (obj.VideoID == 0)
            throw new InvalidStateException("Attempting to save a VideoLocal_Place with a VideoLocalID of 0");
        if (string.IsNullOrEmpty(obj.RelativePath))
            throw new InvalidStateException("Attempting to save a VideoLocal_Place with a null or empty FilePath");
        if (obj.ID is 0 && GetByRelativePathAndManagedFolderID(obj.RelativePath, obj.ManagedFolderID) is not null)
            throw new InvalidStateException("Attempting to save a VideoLocal_Place with a FilePath and ManagedFolderID that already exists in the database");
    }

    private readonly object _newLocationLock = new();

    /// <summary>
    ///   Saves a location. A new one for a path that already has a location
    ///   in its managed folder, from the file watcher and a hashing job
    ///   finding the same file at once, takes over that location's ID, so it
    ///   updates the stored row instead of adding a second one.
    /// </summary>
    /// <param name="obj">The location.</param>
    public override void Save(VideoLocal_Place obj)
    {
        if (obj.ID is not 0)
        {
            base.Save(obj);
            return;
        }

        lock (_newLocationLock)
        {
            if (!string.IsNullOrEmpty(obj.RelativePath) && GetByRelativePathAndManagedFolderID(obj.RelativePath, obj.ManagedFolderID) is { } existing)
                obj.ID = existing.ID;
            base.Save(obj);
        }
    }

    /// <summary>
    ///   Stores a new location as the primary of its own group once it has an
    ///   ID, as it was inserted without one.
    /// </summary>
    protected override void OnSaveWithOpenTransaction(ISessionWrapper session, VideoLocal_Place obj)
    {
        if (!obj.HasPrimaryLocationID)
            obj.PrimaryLocationID = obj.ID;
    }

    /// <summary>
    ///   Hands a removed primary's group to its next location: the lowest ID
    ///   among those that are not symbolic links, or the lowest ID when all
    ///   are, from what is stored.
    /// </summary>
    protected override void OnDeleteWithOpenTransaction(ISession session, VideoLocal_Place obj)
    {
        if (obj.ID is 0)
            return;

        var others = GetByPrimaryLocationID(obj.ID).Where(other => other.ID != obj.ID).OrderBy(other => other.ID).ToList();
        if (others.Count is 0)
            return;

        var primary = (others.FirstOrDefault(other => !other.IsSymbolicLink) ?? others[0]).ID;
        foreach (var other in others)
        {
            other.PrimaryLocationID = primary;
            SaveWithOpenTransaction(session, other);
        }
    }

    protected override int SelectKey(VideoLocal_Place entity)
        => entity.ID;

    public override void PopulateIndexes()
    {
        _videoLocalIDs = Cache.CreateIndex(a => a.VideoID);
        _primaryLocationIDs = Cache.CreateIndex(a => a.PrimaryLocationID);
        _managedFolderIDs = Cache.CreateIndex(a => a.ManagedFolderID);
        _paths = Cache.CreateIndex(a => a.RelativePath);
    }

    public override void RegenerateDb()
    {
        SystemService.StartupMessage = $"Database - Validating - {nameof(VideoLocal_Place)} Removing orphaned VideoLocal_Places...";
        var entries = Cache.GetAll().Where(a => a is { VideoID: 0 } or { ManagedFolderID: 0 } or { RelativePath: null or "" }).ToList();
        var total = entries.Count;
        var current = 0;
        using var session = _databaseFactory.SessionFactory.OpenSession();
        foreach (var batch in entries.Batch(50))
        {
            using var transaction = session.BeginTransaction();
            foreach (var entry in batch)
            {
                DeleteWithOpenTransaction(session, entry);
                current++;
                SystemService.StartupMessage =
                    $"Database - Validating - {nameof(VideoLocal_Place)} Removing Orphaned VideoLocal_Places - {current}/{total}...";
            }

            transaction.Commit();
        }
    }

    /// <summary>
    /// Gets the <see cref="VideoLocal_Place"/> associated with the given file path, but only if it is unique across all managed folders.
    /// </summary>
    /// <param name="relativePath">The file path to search for.</param>
    /// <returns>The associated <see cref="VideoLocal_Place"/>, or null if not found.</returns>
    /// <exception cref="InvalidStateException">When the given file path is null or empty.</exception>
    public VideoLocal_Place? GetByRelativePath(string relativePath)
        => !string.IsNullOrEmpty(relativePath)
            ? Ready(_paths).GetMultiple(PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true)) is { Count: 1 } list ? list[0] : null
            : null;

    public IReadOnlyList<VideoLocal_Place> GetByManagedFolderID(int managedFolderID)
        => Ready(_managedFolderIDs).GetMultiple(managedFolderID);

    /// <summary>
    /// Gets the <see cref="VideoLocal_Place"/> associated with the given file path and managed folder ID.
    /// </summary>
    /// <param name="relativePath">The file path to search for.</param>
    /// <param name="managedFolderID">The managed folder ID to search within.</param>
    /// <returns>The associated <see cref="VideoLocal_Place"/>, or null if not found.</returns>
    /// <exception cref="InvalidStateException">When the given file path is null or empty, or the given managed folder ID is 0.</exception>
    public VideoLocal_Place? GetByRelativePathAndManagedFolderID(string relativePath, int managedFolderID)
        => !string.IsNullOrEmpty(relativePath) && managedFolderID > 0
            ? Ready(_paths).GetMultiple(PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true)).FirstOrDefault(a => a.ManagedFolderID == managedFolderID)
            : null;

    public virtual IReadOnlyList<VideoLocal_Place> GetByVideoLocal(int videoLocalID)
        => Ready(_videoLocalIDs).GetMultiple(videoLocalID);

    /// <summary>
    ///   Gets the locations of one file group, its primary included.
    /// </summary>
    /// <param name="primaryLocationID">The group's primary location ID.</param>
    /// <returns>The locations.</returns>
    public IReadOnlyList<VideoLocal_Place> GetByPrimaryLocationID(int primaryLocationID)
        => Ready(_primaryLocationIDs).GetMultiple(primaryLocationID);

    /// <summary>
    ///   Gets the locations of a managed folder stored under the path in
    ///   another case, those with a video first, then by ID.
    /// </summary>
    /// <param name="managedFolderID">The managed folder.</param>
    /// <param name="relativePath">The path, relative to the managed folder.</param>
    /// <returns>The locations.</returns>
    public IReadOnlyList<VideoLocal_Place> GetByRelativePathIgnoringCase(int managedFolderID, string relativePath)
    {
        var path = PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true);
        return [.. GetByManagedFolderID(managedFolderID)
            .Where(location => string.Equals(location.RelativePath, path, StringComparison.OrdinalIgnoreCase) && !string.Equals(location.RelativePath, path, StringComparison.Ordinal))
            .OrderBy(location => location.VideoLocal is null)
            .ThenBy(location => location.ID)];
    }

    /// <summary>
    ///   Spells a location's stored path the way the disk does, when it was
    ///   stored in another case: every folder of the path spelled another way
    ///   is spelled anew for each location below it, then the location's own
    ///   path, merging the locations that become one.
    /// </summary>
    /// <param name="location">The location.</param>
    /// <param name="relativePath">The path, relative to the managed folder, as spelled on disk.</param>
    /// <returns>The location now stored under the path, or <c>null</c> when none is.</returns>
    public VideoLocal_Place? RespellLocation(VideoLocal_Place location, string relativePath)
    {
        var path = PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true);
        var segments = path.Split('/');
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var storedSegments = location.RelativePath.Split('/');
            if (storedSegments.Length == segments.Length && !string.Equals(storedSegments[index], segments[index], StringComparison.Ordinal))
                RespellFolder(location.ManagedFolderID, string.Join('/', segments[..(index + 1)]));
        }

        if (!string.Equals(location.RelativePath, path, StringComparison.Ordinal))
        {
            location.RelativePath = path;
            Save(location);
            MergeLocationsSharingAPath(location.ManagedFolderID, [location]);
        }

        return GetByRelativePathAndManagedFolderID(path, location.ManagedFolderID);
    }

    /// <summary>
    ///   Spells a folder of a managed folder in the stored paths of every
    ///   location below it the way it is spelled on disk now, after a rename
    ///   of the folder or when it was found stored in another case, and merges
    ///   the locations that become one.
    /// </summary>
    /// <param name="managedFolderID">The managed folder.</param>
    /// <param name="relativeFolderPath">The folder, relative to the managed folder, as it is spelled on disk.</param>
    /// <param name="previousRelativeFolderPath">
    ///   The folder's previous spelling, when only paths stored under exactly
    ///   it are to follow: on a case-sensitive file system, where another
    ///   spelling is another folder. Leave it out when every spelling names
    ///   the one folder, as on a case-insensitive file system.
    /// </param>
    /// <returns>The locations whose stored path changed.</returns>
    public IReadOnlyList<VideoLocal_Place> RespellFolder(int managedFolderID, string relativeFolderPath, string? previousRelativeFolderPath = null)
    {
        var folder = PlatformUtility.NormalizePath(relativeFolderPath, stripLeadingSlash: true).TrimEnd('/');
        if (folder.Length is 0)
            return [];

        var prefix = folder + '/';
        var previousPrefix = previousRelativeFolderPath is null
            ? null
            : PlatformUtility.NormalizePath(previousRelativeFolderPath, stripLeadingSlash: true).TrimEnd('/') + '/';
        var changed = new List<VideoLocal_Place>();
        foreach (var location in GetByManagedFolderID(managedFolderID))
        {
            var path = location.RelativePath;
            if (path.Length <= prefix.Length || path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            if (previousPrefix is null ? !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) : !path.StartsWith(previousPrefix, StringComparison.Ordinal))
                continue;

            location.RelativePath = prefix + path[(previousPrefix ?? prefix).Length..];
            changed.Add(location);
        }

        if (changed.Count is 0)
            return [];

        _logger.LogInformation("Respelling the stored paths of {Count} locations below {Folder}. (ManagedFolder={ManagedFolderID})", changed.Count, folder, managedFolderID);
        Save(changed);
        MergeLocationsSharingAPath(managedFolderID, changed);
        return changed;
    }

    /// <summary>
    ///   Merges the locations of a managed folder stored under the same path
    ///   as one of the given ones, which are one file: one stored under each
    ///   spelling of a case-insensitive path before. A location without its
    ///   video goes, then of those sharing a video the lowest ID stays. Rows
    ///   of different videos are left as they are, for a scan to sort out.
    /// </summary>
    /// <param name="managedFolderID">The managed folder.</param>
    /// <param name="changed">The locations whose stored path changed.</param>
    public void MergeLocationsSharingAPath(int managedFolderID, IReadOnlyCollection<VideoLocal_Place> changed)
    {
        var paths = changed.Select(location => location.RelativePath).ToHashSet(StringComparer.Ordinal);
        var groups = GetByManagedFolderID(managedFolderID)
            .Where(location => paths.Contains(location.RelativePath))
            .GroupBy(location => location.RelativePath, StringComparer.Ordinal)
            .Select(group => group.OrderBy(location => location.ID).ToList())
            .Where(group => group.Count > 1)
            .ToList();
        foreach (var group in groups)
        {
            var withVideo = group.Where(location => location.VideoLocal is not null).ToList();
            var toRemove = withVideo.Count is 0 ? group.Skip(1).ToList() : group.Where(location => location.VideoLocal is null).ToList();
            if (withVideo.Select(location => location.VideoID).Distinct().Count() > 1)
            {
                _logger.LogWarning("Locations of different videos are stored under the same path {Path}; leaving them for a scan. (ManagedFolder={ManagedFolderID}, Locations={LocationIDs})", group[0].RelativePath, managedFolderID, string.Join(",", withVideo.Select(location => location.ID)));
            }
            else if (withVideo.Count > 1)
            {
                var kept = withVideo[0];
                var duplicates = withVideo.Skip(1).ToList();
                if (!kept.IsKept && duplicates.Any(location => location.IsKept))
                {
                    kept.IsKept = true;
                    Save(kept);
                }

                toRemove.AddRange(duplicates);
            }

            foreach (var location in toRemove)
            {
                _logger.LogInformation("Removing a second stored location for {Path}. (Video={VideoID}, Location={LocationID}, ManagedFolder={ManagedFolderID})", location.RelativePath, location.VideoID, location.ID, managedFolderID);
                Delete(location);
            }
        }
    }
}
