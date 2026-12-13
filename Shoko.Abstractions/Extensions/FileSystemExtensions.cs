using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.FileSystem.Services;

namespace Shoko.Abstractions.Extensions;

/// <summary>
///   Extension methods for <see cref="IFileSystem"/>.
/// </summary>
public static class FileSystemExtensions
{
    /// <summary>
    ///   Reads what identifies an entry on disk, the same for every path that
    ///   leads to it, such as both spellings of a path on a case-insensitive
    ///   file system or both names of a hard link, without throwing when the
    ///   entry cannot be read.
    /// </summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="path">The path.</param>
    /// <param name="identity">The entry's identity.</param>
    /// <param name="followSymbolicLinks">Whether to read the entry a symbolic link leads to, rather than the link.</param>
    /// <returns><c>true</c> when the entry exists and could be read.</returns>
    public static bool TryGetIdentity(this IFileSystem fileSystem, string? path, [NotNullWhen(true)] out StatIdentity? identity, bool followSymbolicLinks = true)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        try
        {
            identity = fileSystem.GetStat(path, followSymbolicLinks)?.Identity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            identity = null;
        }

        return identity is not null;
    }
}
