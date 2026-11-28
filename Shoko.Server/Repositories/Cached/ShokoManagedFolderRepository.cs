using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video.Events;
using Shoko.Server.Databases;
using Shoko.Server.Models.Shoko;

namespace Shoko.Server.Repositories.Cached;

public class ShokoManagedFolderRepository(DatabaseFactory databaseFactory, IFileSystem fileSystem) : BaseCachedRepository<ShokoManagedFolder, int>(databaseFactory)
{
    public event EventHandler<ManagedFolderChangedEventArgs>? ManagedFolderAdded;

    public event EventHandler<ManagedFolderChangedEventArgs>? ManagedFolderUpdated;

    public event EventHandler<ManagedFolderChangedEventArgs>? ManagedFolderRemoved;

    protected override int SelectKey(ShokoManagedFolder entity)
        => entity.ID;

    public ShokoManagedFolder? GetByImportLocation(string importLocation)
    {
        return Cache.GetAll().FirstOrDefault(a =>
            a.Path?.Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(
                    importLocation?.Replace('\\', Path.DirectorySeparatorChar)
                        .Replace('/', Path.DirectorySeparatorChar)
                        .TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.InvariantCultureIgnoreCase) ?? false);
    }

    public ShokoManagedFolder SaveFolder(ShokoManagedFolder folder)
    {
        var ns = (folder.ID > 0 ? GetByID(folder.ID) : new()) ??
            throw new Exception($"Could not find managed folder ID: {folder.ID}");

        if (string.IsNullOrEmpty(folder.Name))
            throw new Exception("Must specify a name for the managed folder");

        if (string.IsNullOrEmpty(folder.Path))
            throw new Exception("Must specify a location for the managed folder");

        if (!fileSystem.DirectoryExists(folder.Path))
            throw new Exception("Cannot find managed folder location");

        if (GetAll()
            .ExceptBy([folder.ID], iF => iF.ID)
            .Any(f =>
                folder.Path.StartsWith(f.Path, StringComparison.OrdinalIgnoreCase) ||
                f.Path.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase)
            )
        )
            throw new Exception("Unable to nest a managed folder within another managed folder.");

        var isNew = folder.ID <= 0;
        var isUpdated = isNew;
        if (!string.Equals(ns.Name, folder.Name, StringComparison.Ordinal))
        {
            ns.Name = folder.Name;
            isUpdated = true;
        }

        if (!string.Equals(ns.Path, folder.Path, StringComparison.Ordinal))
        {
            ns.Path = folder.Path;
            isUpdated = true;
        }

        if (ns.IsDropDestination != folder.IsDropDestination)
        {
            ns.IsDropDestination = folder.IsDropDestination;
            isUpdated = true;
        }

        if (ns.IsDropSource != folder.IsDropSource)
        {
            ns.IsDropSource = folder.IsDropSource;
            isUpdated = true;
        }

        if (ns.IsWatched != folder.IsWatched)
        {
            ns.IsWatched = folder.IsWatched;
            isUpdated = true;
        }

        if (ns.IsNetworkShare != folder.IsNetworkShare)
        {
            ns.IsNetworkShare = folder.IsNetworkShare;
            isUpdated = true;
        }

        base.Save(ns);

        // Only fire the events if something changed or if it's a new folder.
        if (isNew || isUpdated)
            Task.Run(() => DispatchEvent(ns, isNew));

        return ns;
    }

    private void DispatchEvent(ShokoManagedFolder folder, bool isNew)
    {
        if (isNew)
            ManagedFolderAdded?.Invoke(null, new() { Folder = folder });
        else
            ManagedFolderUpdated?.Invoke(null, new() { Folder = folder });
    }

    public (ShokoManagedFolder? folder, string? relativePath) GetFromAbsolutePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return default;

        path = PlatformUtility.NormalizePath(path, platformFormat: true);
        if (!Path.IsPathFullyQualified(path))
            return default;

        var folders = GetAll();
        foreach (var folder in folders)
        {
            if (!TryGetPathWithinFolder(path, folder.Path, out var pathWithinFolder))
                continue;

            var filePath = PlatformUtility.NormalizePath(pathWithinFolder, stripLeadingSlash: true);
            if (filePath is "")
                filePath = null;
            return (folder, filePath);
        }

        return default;
    }

    /// <summary>
    ///   Checks whether a path is a folder's own path or lies within it,
    ///   matching on a directory separator boundary, so <c>/mnt/tv</c> does not
    ///   claim <c>/mnt/tv shows/file.mkv</c>.
    /// </summary>
    /// <param name="path">The absolute path, in the platform's format.</param>
    /// <param name="folderPath">
    ///   The folder's absolute path, in the platform's format, with or without
    ///   a trailing separator.
    /// </param>
    /// <param name="pathWithinFolder">
    ///   The rest of <paramref name="path"/> after the folder's path, starting
    ///   with a separator, or empty when it is the folder itself.
    /// </param>
    /// <returns>Whether the path is the folder or lies within it.</returns>
    internal static bool TryGetPathWithinFolder(string path, string folderPath, out string pathWithinFolder)
    {
        pathWithinFolder = string.Empty;
        var root = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rest = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!rest.StartsWith(root, PlatformUtility.StringComparison))
            return false;

        if (rest.Length == root.Length)
            return true;

        if (rest[root.Length] != Path.DirectorySeparatorChar && rest[root.Length] != Path.AltDirectorySeparatorChar)
            return false;

        pathWithinFolder = rest[root.Length..];
        return true;
    }

    public override void Delete(ShokoManagedFolder folder)
    {
        base.Delete(folder);

        Task.Run(() => ManagedFolderRemoved?.Invoke(null, new() { Folder = folder }));
    }
}
