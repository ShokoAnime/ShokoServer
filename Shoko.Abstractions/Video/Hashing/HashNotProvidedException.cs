using System;
using System.IO;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.Video.Services;

namespace Shoko.Abstractions.Video.Hashing;

/// <summary>
///   Thrown by <see cref="IVideoHashingService"/> when a plugin's hash
///   provider, enabled for a hash type a video can not do without, gave no
///   hash of that type for a file, such as for a file it does not read. The
///   server logs it as a warning rather than an error.
/// </summary>
/// <param name="hashType">The hash type.</param>
/// <param name="provider">The provider enabled for it.</param>
/// <param name="managedFolder">The managed folder holding the file.</param>
/// <param name="relativePath">The file's path in the managed folder.</param>
/// <param name="file">The file handed to the provider, a symbolic link's target when the file is one.</param>
public sealed class HashNotProvidedException(string hashType, HashProviderInfo provider, IManagedFolder managedFolder, string relativePath, FileSystemEntry file)
    : InvalidOperationException($"The hash provider \"{provider.Name}\", enabled for {hashType}, gave no {hashType} hash for {Path.Join(managedFolder.Path, relativePath)}")
{
    /// <summary>
    ///   The hash type.
    /// </summary>
    public string HashType { get; } = hashType;

    /// <summary>
    ///   The provider enabled for the hash type.
    /// </summary>
    public HashProviderInfo Provider { get; } = provider;

    /// <summary>
    ///   The managed folder holding the file.
    /// </summary>
    public IManagedFolder ManagedFolder { get; } = managedFolder;

    /// <summary>
    ///   The file's path in the managed folder.
    /// </summary>
    public string RelativePath { get; } = relativePath;

    /// <summary>
    ///   The file handed to the provider, a symbolic link's target when the
    ///   file is one.
    /// </summary>
    public FileSystemEntry File { get; } = file;
}
