using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Hashing;
using Shoko.Abstractions.Video.Media;
using Shoko.Abstractions.Video.Release;
using Shoko.Server.Models.CrossReference;
using Shoko.Server.Models.Release;
using Shoko.Server.Repositories;

using MediaContainer = Shoko.Server.MediaInfo.MediaContainer;

#pragma warning disable CS0618
namespace Shoko.Server.Models.Shoko;

public class VideoLocal : IVideo
{
    #region DB columns

    public int VideoLocalID { get; set; }

    public string Hash { get; set; } = string.Empty;

    public int HashSource { get; set; }

    public long FileSize { get; set; }

    public DateTime DateTimeUpdated { get; set; }

    public DateTime DateTimeCreated { get; set; }

    public DateTime? DateTimeImported { get; set; }

    [Obsolete("Use VideoLocal_Place.RelativePath instead")]
    public string FileName { get; set; } = string.Empty;

    public bool IsIgnored { get; set; }

    public bool IsVariation { get; set; }

    public int MediaVersion { get; set; }

    /// <summary>
    /// Last time we did a successful AVDump.
    /// </summary>
    /// <value></value>
    public DateTime? LastAVDumped { get; set; }

    /// <summary>
    /// The Version of AVDump from Last time we did a successful AVDump.
    /// </summary>
    /// <value></value>
    public string? LastAVDumpVersion { get; set; }

    #endregion

    /// <summary>
    /// Playback duration in milliseconds.
    /// </summary>
    /// <remarks>
    /// MediaInfo model has it in seconds, with milliseconds after the decimal point.
    /// </remarks>
    public long Duration => (long)(MediaInfo?.GeneralStream?.Duration * 1000 ?? 0);

    /// <summary>
    /// Playback duration as a <see cref="TimeSpan"/>.
    /// </summary>
    public TimeSpan DurationTimeSpan
    {
        get
        {
            var duration = MediaInfo?.GeneralStream?.Duration ?? 0;
            var seconds = Math.Truncate(duration);
            var milliseconds = (duration - seconds) * 1000;
            return new TimeSpan(0, 0, 0, (int)seconds, (int)milliseconds);
        }
    }

    public IReadOnlySet<TitleLanguage> AudioLanguages
    {
        get
        {
            var releaseMediaInfo = ReleaseInfo?.AudioLanguages;
            var localMediaInfo = ((IMediaInfo?)MediaInfo)?.AudioStreams.Select(a => a.Language).ToArray() ?? [];
            if (releaseMediaInfo is { Count: > 0 })
                localMediaInfo = localMediaInfo.Except([TitleLanguage.Unknown]).ToArray();

            return localMediaInfo.Union(releaseMediaInfo ?? []).ToHashSet();
        }
    }

    public IReadOnlySet<TitleLanguage> SubtitleLanguages
    {
        get
        {
            var releaseMediaInfo = ReleaseInfo?.SubtitleLanguages;
            var localMediaInfo = ((IMediaInfo?)MediaInfo)?.TextStreams.Select(a => a.Language).ToArray() ?? [];
            if (releaseMediaInfo is { Count: > 0 })
                localMediaInfo = localMediaInfo.Except([TitleLanguage.Unknown]).ToArray();

            return localMediaInfo.Union(releaseMediaInfo ?? []).ToHashSet();
        }
    }

    public string VideoResolution =>
        MediaInfo?.VideoStream == null ? "0x0" : $"{MediaInfo.VideoStream.Width}x{MediaInfo.VideoStream.Height}";

    public string Info =>
        string.IsNullOrEmpty(FileName) ? string.Empty : FileName;

    public const int MEDIA_VERSION = 5;

    public MediaContainer? MediaInfo { get; set; }

    public string CRC32 =>
        Hashes?.FirstOrDefault(h => h.Type is "CRC32")?.Value ?? string.Empty;

    public string MD5 =>
        Hashes?.FirstOrDefault(h => h.Type is "MD5")?.Value ?? string.Empty;

    public string SHA1 =>
        Hashes?.FirstOrDefault(h => h.Type is "SHA1")?.Value ?? string.Empty;

    public IReadOnlyList<VideoLocal_HashDigest> Hashes
        => RepoFactory.VideoLocalHashDigest.GetByVideoLocalID(VideoLocalID);

    public IReadOnlyList<VideoLocal_Place> Places =>
        VideoLocalID is 0 ? [] : RepoFactory.VideoLocalPlace.GetByVideoLocal(VideoLocalID);

    public StoredReleaseInfo? ReleaseInfo =>
        string.IsNullOrEmpty(Hash) ? null : RepoFactory.StoredReleaseInfo.GetByEd2kAndFileSize(Hash, FileSize);

    internal IReleaseGroup? ReleaseGroup =>
        ((IReleaseInfo?)ReleaseInfo)?.Group;

    public IReadOnlyList<AnimeEpisode> AnimeEpisodes
        => RepoFactory.AnimeEpisode.GetByHash(Hash);

    public IReadOnlyList<CrossRef_File_Episode> EpisodeCrossReferences =>
        string.IsNullOrEmpty(Hash) ? [] : RepoFactory.CrossRef_File_Episode.GetByEd2k(Hash);

    /// <inheritdoc cref="IVideo.IsRecognized"/>
    public bool IsRecognized
        => EpisodeCrossReferences.Count > 0 || ReleaseInfo is not null;

    /// <inheritdoc cref="IVideo.IsManuallyLinked"/>
    public bool IsManuallyLinked
        => ReleaseInfo?.HasProviderName("User") is true;

    /// <inheritdoc cref="IVideo.IsInImportLimbo"/>
    public bool IsInImportLimbo
        => IsInImportLimboFor(EpisodeCrossReferences, ReleaseInfo?.CrossReferences ?? [], MetadataEntryResolver.Resolve);

    /// <summary>
    ///   Whether a video with these links is in import limbo: an AniDB link
    ///   whose anime or episode row, or Shoko episode, is missing, an AniDB
    ///   cross-reference without its link row, or a cross-reference of
    ///   another source whose main entry, or the series of the same source
    ///   the cross-reference names, does not resolve. AniDB
    ///   cross-references are otherwise left to their AniDB link rows.
    /// </summary>
    /// <param name="anidbLinks">The video's AniDB link rows.</param>
    /// <param name="crossReferences">The cross-references of its stored release.</param>
    /// <param name="resolve">Resolves an entry, or gives <c>null</c>.</param>
    /// <returns><c>true</c> when the video is in import limbo.</returns>
    internal static bool IsInImportLimboFor(
        IEnumerable<CrossRef_File_Episode> anidbLinks,
        IEnumerable<IReleaseVideoCrossReference> crossReferences,
        Func<MetadataGuid, IMetadata?> resolve
    )
    {
        var links = anidbLinks as IReadOnlyCollection<CrossRef_File_Episode> ?? anidbLinks.ToList();
        if (links.Any(xref => xref.AniDBAnime is null || xref.AniDBEpisode is null || xref.AnimeEpisode is null))
            return true;

        var crossReferenceList = crossReferences as IReadOnlyCollection<IReleaseVideoCrossReference> ?? crossReferences.ToList();
        if (LacksLinkRows(links, crossReferenceList))
            return true;

        foreach (var crossReference in crossReferenceList)
        {
            if (crossReference.MainID is not { } main || main.Source == MetadataSource.AniDB)
                continue;

            if (resolve(main) is null)
                return true;

            // The series of the main entry's source the cross-reference names, such as the show of an episode.
            if (crossReference.IDs.Any(id => id != main && id.Source == main.Source && id.EntityType == MetadataEntityType.Series && resolve(id) is null))
                return true;
        }

        return false;
    }

    /// <summary>
    ///   Whether an AniDB cross-reference of a release has no link row for
    ///   its episode, which leaves the video recognized but linked to nothing.
    /// </summary>
    /// <param name="anidbLinks">The video's AniDB link rows.</param>
    /// <param name="crossReferences">The cross-references of its stored release.</param>
    /// <returns><c>true</c> when a link row is missing.</returns>
    internal static bool LacksLinkRows(IEnumerable<CrossRef_File_Episode> anidbLinks, IEnumerable<IReleaseVideoCrossReference> crossReferences)
    {
        var episodeIDs = anidbLinks.Select(link => link.EpisodeID).ToHashSet();
        return crossReferences.Any(xref => xref.AnidbEpisodeID > 0 && !episodeIDs.Contains(xref.AnidbEpisodeID));
    }

    public VideoLocal_Place? FirstValidPlace
        => Places.FirstOrDefault(p => !string.IsNullOrEmpty(p?.Path));

    public VideoLocal_Place? FirstResolvedPlace
        => Places.FirstOrDefault(place => place.IsAvailable);

    public override string ToString()
        => $"{FileName} --- {Hash}";

    public string ToStringDetailed()
    {
        var sb = new StringBuilder("");
        sb.Append(Environment.NewLine);
        sb.Append("VideoLocalID: " + VideoLocalID);

        sb.Append(Environment.NewLine);
        sb.Append("FileName: " + FileName);
        sb.Append(Environment.NewLine);
        sb.Append("Hash: " + Hash);
        sb.Append(Environment.NewLine);
        sb.Append("FileSize: " + FileSize);
        sb.Append(Environment.NewLine);
        return sb.ToString();
    }

    // is the video local empty. This isn't complete, but without one or more of these the record is useless
    public bool IsEmpty()
    {
        if (!string.IsNullOrEmpty(Hash)) return false;
        if (!string.IsNullOrEmpty(FileName)) return false;
        if (FileSize > 0) return false;
        return true;
    }

    #region IMetadata Implementation

    MetadataGuid IMetadata.ID => new(MetadataSource.Shoko, MetadataEntityType.Video, $"{Hash}+{FileSize}");

    #endregion

    #region IWithCreationDate Implementation

    DateTime IWithCreationDate.CreatedAt => DateTimeCreated.ToUniversalTime();

    #endregion

    #region IWithUpdateDate Implementation

    DateTime IWithUpdateDate.LastUpdatedAt => DateTimeUpdated.ToUniversalTime();

    #endregion

    #region IVideo Implementation

    int IVideo.LocalID => VideoLocalID;

    string? IVideo.EarliestKnownName => RepoFactory.FileNameHash.GetByHash(Hash).MinBy(a => a.FileNameHashID)?.FileName;

    long IVideo.Size => FileSize;

    string IVideo.ED2K => Hash;

    DateTime? IVideo.ImportedAt => DateTimeImported?.ToUniversalTime();

    IReadOnlyList<IVideoFile> IVideo.Files => Places;

    IReleaseInfo? IVideo.ReleaseInfo => ReleaseInfo;

    IReadOnlyList<IHashDigest> IVideo.Hashes => Hashes;

    IMediaInfo? IVideo.MediaInfo => MediaInfo;

    IReadOnlyList<IVideoCrossReference> IVideo.CrossReferences => EpisodeCrossReferences;

    IReadOnlyList<IShokoEpisode> IVideo.Episodes =>
        EpisodeCrossReferences
            .Select(x => x.AnimeEpisode)
            .WhereNotNull()
            .ToArray();

    IReadOnlyList<IShokoSeries> IVideo.Series =>
        EpisodeCrossReferences
            .DistinctBy(x => x.AnimeID)
            .Select(x => x.AnimeSeries)
            .WhereNotNull()
            .OrderBy(a => a.Title)
            .ToArray();

    IReadOnlyList<IShokoGroup> IVideo.Groups =>
        EpisodeCrossReferences
            .DistinctBy(x => x.AnimeID)
            .Select(x => x.AnimeSeries)
            .WhereNotNull()
            .DistinctBy(a => a.AnimeGroupID)
            .Select(a => a.AnimeGroup)
            .WhereNotNull()
            .OrderBy(g => g.GroupName)
            .ToArray();

    Stream? IVideo.GetStream()
    {
        if (FirstResolvedPlace is not { } fileLocation)
            return null;

        return ((IVideoFile)fileLocation).GetStream();
    }

    IVideoUserData? IVideo.GetUserData(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is 0 || RepoFactory.ShokoUser.GetByID(user.LocalID) is null)
            throw new ArgumentException("User is not stored in the database!", nameof(user));
        return RepoFactory.VideoLocalUser.GetByUserAndVideoLocalID(user.LocalID, VideoLocalID);
    }

    #endregion
}

// This is a comparer used to sort the completeness of a video local, more complete first.
// Because this is only used for comparing completeness of hashes, it does NOT follow the strict equality rules
public class VideoLocalComparer : IComparer<VideoLocal>
{
    public int Compare(VideoLocal? x, VideoLocal? y)
    {
        if (x == null) return 1;
        if (y == null) return -1;
        if (string.IsNullOrEmpty(x.Hash)) return 1;
        if (string.IsNullOrEmpty(y.Hash)) return -1;
        return x.HashSource.CompareTo(y.HashSource);
    }
}
