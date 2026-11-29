using System.Collections.Generic;
using System.Linq;
using NHibernate;
using Shoko.Abstractions.Utilities;
using Shoko.Server.Databases;
using Shoko.Server.Exceptions;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.NHibernate;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached;

public class VideoLocal_PlaceRepository(DatabaseFactory databaseFactory) : BaseCachedRepository<VideoLocal_Place, int>(databaseFactory)
{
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
}
