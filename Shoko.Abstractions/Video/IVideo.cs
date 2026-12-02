using System;
using System.Collections.Generic;
using System.IO;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.Video.Hashing;
using Shoko.Abstractions.Video.Media;
using Shoko.Abstractions.Video.Release;

namespace Shoko.Abstractions.Video;

/// <summary>
///   Video. Its <see cref="IMetadata.ID"/> is
///   <c>shoko://video/&lt;ED2K&gt;+&lt;file size&gt;</c>. A video is only
///   stored once it is hashed, so it always has one.
/// </summary>
public interface IVideo : IMetadata, IWithBackdropImage, IWithCreationDate, IWithUpdateDate
{
    /// <summary>
    ///   The Shoko video ID. <see cref="IMetadata.ID"/> names the video by its
    ///   ED2K hash and file size instead, which outlive this number.
    /// </summary>
    int LocalID { get; }

    /// <summary>
    /// The earliest known local file name of the video.
    /// </summary>
    string? EarliestKnownName { get; }

    /// <summary>
    /// The ED2K hash for the file.
    /// </summary>
    string ED2K { get; }

    /// <summary>
    /// The file size, in bytes.
    /// </summary>
    long Size { get; }

    /// <summary>
    /// Indicates this file is marked as a variation in Shoko.
    /// </summary>
    bool IsVariation { get; }

    /// <summary>
    /// Indicates this file is marked as ignored in Shoko.
    /// </summary>
    bool IsIgnored { get; }

    /// <summary>
    /// Whether the video is recognised: linked to an AniDB episode, or with a
    /// stored release of any source, provisional or not.
    /// </summary>
    bool IsRecognized { get; }

    /// <summary>
    /// Whether the video's stored release was made by hand, by the
    /// <c>User</c> provider. Implies <see cref="IsRecognized"/>.
    /// </summary>
    bool IsManuallyLinked { get; }

    /// <summary>
    /// Whether the video is recognised but some entry it is linked to cannot
    /// be read yet: for an AniDB link, its anime, episode or Shoko episode,
    /// or the link itself when the release names it but it is not stored;
    /// for another source, the main entry of one of its
    /// <see cref="MetadataCrossReferences"/>, or a parent of it the same
    /// cross-reference names.
    /// Implies <see cref="IsRecognized"/>.
    /// </summary>
    bool IsInImportLimbo { get; }

    /// <summary>
    /// Gets the audio languages associated with the video, either from the
    /// release info's media info, or from our local media info. If the video
    /// has multiple audio streams with the same language, then it will still
    /// only show up once in the set.
    /// </summary>
    IReadOnlySet<TitleLanguage> AudioLanguages { get; }

    /// <summary>
    /// Gets the subtitle languages associated with the video, either from the
    /// release info's media info, or from our local media info. If the video
    /// has multiple subtitle streams with the same language, then it will still
    /// only show up once in the set.
    /// </summary>
    IReadOnlySet<TitleLanguage> SubtitleLanguages { get; }

    /// <summary>
    /// When the video was last imported by shoko. Usually a video is only
    /// imported once, but there may be exceptions, e.g. if it's unlinked and
    /// then linked again.
    /// </summary>
    DateTime? ImportedAt { get; }

    /// <summary>
    /// All video files for the video.
    /// </summary>
    IReadOnlyList<IVideoFile> Files { get; }

    /// <summary>
    /// The current release information for the video, if the video has an
    /// existing release associated with it. All recognized videos have a
    /// release associated with them.
    /// </summary>
    IReleaseInfo? ReleaseInfo { get; }

    /// <summary>
    /// All stored hashes for the video, including the ED2K which is mandatory
    /// and has a dedicated field/member above.
    /// </summary>
    IReadOnlyList<IHashDigest> Hashes { get; }

    /// <summary>
    /// The MediaInfo data for the file. This can be null, but it shouldn't be.
    /// </summary>
    IMediaInfo? MediaInfo { get; }

    /// <summary>
    /// All cross-references linked to the video.
    /// </summary>
    IReadOnlyList<IVideoCrossReference> CrossReferences { get; }

    /// <summary>
    /// The entries of any source the video is linked to directly, one per
    /// cross-reference of its stored release, to its main entry, AniDB's
    /// included.
    /// </summary>
    IReadOnlyList<IMetadataVideoCrossReference> MetadataCrossReferences { get => MetadataVideoLinks.Of(this); }

    /// <summary>
    /// All episodes linked to the video.
    /// </summary>
    IReadOnlyList<IShokoEpisode> Episodes { get; }

    /// <summary>
    /// All shows linked to the show.
    /// </summary>
    IReadOnlyList<IShokoSeries> Series { get; }

    /// <summary>
    /// Information about the group
    /// </summary>
    IReadOnlyList<IShokoGroup> Groups { get; }

    /// <summary>
    /// Get the stream for the video, if any files are still available.
    /// </summary>
    Stream? GetStream();

    /// <summary>
    ///   Gets the user-specific data for the video and user if the user have
    ///   any stored data for the video.
    /// </summary>
    /// <param name="user">
    ///   The user to get the data for.
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///   Thrown when the <paramref name="user"/> is <c>null</c>.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///   Thrown when the <paramref name="user"/> is not stored in the database.
    /// </exception>
    /// <returns>
    ///   The user-specific data for the video and user.
    /// </returns>
    IVideoUserData? GetUserData(IUser user);
}
