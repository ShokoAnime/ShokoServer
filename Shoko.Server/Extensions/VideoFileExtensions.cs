using Shoko.Abstractions.Video;
using Shoko.Server.Models.Shoko;

namespace Shoko.Server.Extensions;

internal static class VideoFileExtensions
{
    /// <summary>
    ///   Gets the absolute path of the location without throwing, unlike
    ///   <see cref="IVideoFile.Path"/>.
    /// </summary>
    /// <param name="file">The location.</param>
    /// <returns>
    ///   The absolute path, or <c>null</c> when the location's managed folder
    ///   is gone or its relative path is empty.
    /// </returns>
    internal static string? TryGetPath(this IVideoFile file)
        => file is VideoLocal_Place place ? place.Path : file.Path;

    /// <summary>
    ///   Gets the managed folder of the location without throwing, unlike
    ///   <see cref="IVideoFile.ManagedFolder"/>.
    /// </summary>
    /// <param name="file">The location.</param>
    /// <returns>
    ///   The managed folder, or <c>null</c> when it is gone.
    /// </returns>
    internal static IManagedFolder? TryGetManagedFolder(this IVideoFile file)
        => file is VideoLocal_Place place ? place.ManagedFolder : file.ManagedFolder;
}
