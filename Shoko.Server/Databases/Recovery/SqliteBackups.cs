using System;
using System.IO;
using System.Linq;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   Finds the SQLite database backups the server took before its schema
///   upgrades.
/// </summary>
public static class SqliteBackups
{
    /// <summary>
    ///   The newest SQLite backup in a folder written before a time, so a
    ///   backup taken during this start, of a file that may already have been
    ///   corrupt, is passed over.
    /// </summary>
    /// <param name="backupDirectory">The backup folder.</param>
    /// <param name="writtenBefore">The time, in UTC, a backup must be older than.</param>
    /// <returns>The backup's path and when it was written, in UTC, or <c>null</c> when there is none.</returns>
    public static (string Path, DateTime WrittenAt)? FindNewest(string backupDirectory, DateTime writtenBefore)
    {
        try
        {
            if (!Directory.Exists(backupDirectory))
                return null;

            return new DirectoryInfo(backupDirectory)
                .EnumerateFiles("*.db3", SearchOption.TopDirectoryOnly)
                .Where(file => file.Length > 0 && file.LastWriteTimeUtc < writtenBefore)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => ((string Path, DateTime WrittenAt)?)(file.FullName, file.LastWriteTimeUtc))
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
