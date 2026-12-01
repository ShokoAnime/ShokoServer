using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Hashing;
using Shoko.Abstractions.Video.Release;
using Shoko.Server.Providers.AniDB.Interfaces;
using Shoko.Server.Providers.AniDB.UDP.Exceptions;
using Shoko.Server.Providers.AniDB.UDP.Info;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry;

namespace Shoko.Server.Providers.AniDB.Release;

/// <summary>
///    The built-in AniDB release provider, using the AniDB UDP API through the
///    internal UDP connection handler.
/// </summary>
/// <param name="logger">The logger.</param>
/// <param name="configurationProvider">The configuration provider.</param>
/// <param name="requestFactory">The request factory.</param>
/// <param name="banStateService">The AniDB ban state service.</param>
/// <param name="fileNameHashRepository">The file name hash repository.</param>
/// <param name="videoRepository">The video repository.</param>
/// <param name="settingsProvider">The settings provider, for the AniDB credentials.</param>
public partial class AnidbReleaseProvider(
    ILogger<AnidbReleaseProvider> logger,
    ConfigurationProvider<AnidbReleaseProvider.AnidbReleaseProviderSettings> configurationProvider,
    IRequestFactory requestFactory,
    AniDbBanStateService banStateService,
    FileNameHashRepository fileNameHashRepository,
    VideoLocalRepository videoRepository,
    ISettingsProvider settingsProvider
) : IReleaseInfoProvider<AnidbReleaseProvider.AnidbReleaseProviderSettings>
{
    /// <summary>
    /// Simple memory cache to prevent looking up the same file multiple times within half an hour.
    /// </summary>
    private readonly IMemoryCache _memoryCache = new MemoryCache(new MemoryCacheOptions()
    {
        ExpirationScanFrequency = TimeSpan.FromMinutes(25),
    });

    /// <summary>
    ///    Prefix for AniDB file URLs.
    /// </summary>
    public const string ReleasePrefix = AnidbSiteUrls.BaseUrl + "/file/";

    public const string IdPrefix = "anidb://";

    private const string ReleaseCacheName = "anidb-release";

    /// <inheritdoc/>
    public string Name => "AniDB";

    /// <inheritdoc />
    public string Description => """
        The built-in AniDB release provider, using the AniDB UDP API through the
        internal UDP connection handler.
    """;

    /// <inheritdoc />
    public bool IsConfigured
        => settingsProvider.GetSettings().AniDb is { Username.Length: > 0, Password.Length: > 0 };

    /// <inheritdoc />
    public string? NotConfiguredReason
        => "No AniDB username or password is set.";

    /// <inheritdoc/>
    public Task<ReleaseInfo?> GetReleaseInfoForVideo(ReleaseInfoContext request, CancellationToken cancellationToken)
        => GetReleaseInfoById($"{IdPrefix}{request.Video.ED2K}+{request.Video.Size}", request.Video, cancellationToken);

    /// <inheritdoc/>
    public Task<ReleaseInfo?> GetReleaseInfoById(string releaseId, CancellationToken cancellationToken)
        => GetReleaseInfoById(releaseId, null, cancellationToken);

    /// <summary>
    ///    Gets the release info by ID. The ID should be a hash+size combination.
    /// </summary>
    /// <param name="releaseId">Release ID. Hash+Size.</param>
    /// <param name="video">Optional. A loaded video instance to use for some extra metadata to include in the release.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The release info, or null if not found.</returns>
    private async Task<ReleaseInfo?> GetReleaseInfoById(string releaseId, IVideo? video = null, CancellationToken cancellationToken = default)
    {
        var span = ShokoTelemetry.StartCacheLookup(ReleaseCacheName);
        var isCached = false;
        Exception? failure = null;
        try
        {
            isCached = _memoryCache.TryGetValue(releaseId, out ReleaseInfo? cached);
            if (isCached)
                return cached;
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            ShokoTelemetry.FinishCacheLookup(span, ReleaseCacheName, isCached ? ShokoTelemetry.CacheHit : ShokoTelemetry.CacheMiss, failure);
        }

        return await FetchReleaseInfoById(releaseId, video, cancellationToken);
    }

    private async Task<ReleaseInfo?> FetchReleaseInfoById(string releaseId, IVideo? video, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(releaseId) || !releaseId.StartsWith(IdPrefix))
            return null;

        releaseId = releaseId[IdPrefix.Length..];
        var (hash, fileSize) = releaseId.Split('+');
        if (string.IsNullOrEmpty(hash) || hash.Length != 32 || !long.TryParse(fileSize, out var size))
            return null;

        if (banStateService.Udp.IsBanned)
        {
            logger.LogInformation("Unable to lookup release for Hash={Hash} & Size={Size} due to being AniDB UDP banned.", hash, size);
            return null;
        }

        ResponseGetFile anidbFile;
        try
        {
            var response = await requestFactory.Create<RequestGetFile>(request => { request.Hash = hash; request.Size = size; }).SendAsync(cancellationToken);
            if (response?.Response is null)
            {
                logger.LogInformation("Unable to find a release for Hash={Hash} & Size={Size} at AniDB.", hash, size);
                return null;
            }

            anidbFile = response.Response;
        }
        catch (NotLoggedInException ex)
        {
            logger.LogError(ex, "Unable to lookup release for Hash={Hash} & Size={Size} due to not being logged in to AniDB UDP.", hash, size);
            return null;
        }
        catch (AniDBBannedException ex)
        {
            logger.LogError(ex, "Unable to lookup release for Hash={Hash} & Size={Size} due to being AniDB UDP banned.", hash, size);
            return null;
        }
        catch (AniDBUDPUnavailableException ex)
        {
            // AniDB is busy or out of service for now, not missing the file, so the search
            // is tried again later rather than ending without a release.
            throw new MetadataProviderUnavailableException(MetadataSource.AniDB, $"AniDB answered {(int)ex.ReturnCode} {ex.ReturnCode}.", ex.RetryAfter, ex);
        }

        video ??= videoRepository.GetByEd2kAndSize(hash, size);

        var settings = configurationProvider.Load();
        var creditless = (bool?)null;
        if (settings.CheckCreditless)
        {
            var regex = GeneratedCreditlessRegex();
            // Check anidb's remote file name
            if (!string.IsNullOrEmpty(anidbFile.Filename) && regex.IsMatch(anidbFile.Filename))
                creditless = true;
            // then check any locations for the video if the video is available
            else if (video?.Files is { Count: > 0 } locations && locations.Any(x => regex.IsMatch(x.FileName)))
                creditless = true;
            // and as a last ditch effort check locally known file names for the hash
            else if (fileNameHashRepository.GetByHash(hash).Where(x => x.FileSize == size).Select(x => x.FileName).ToList() is { Count: > 0 } knownFileNames && knownFileNames.Any(regex.IsMatch))
                creditless = true;
            else
                creditless = false;
        }

        var releaseInfo = new ReleaseInfo()
        {
            ID = IdPrefix + releaseId,
            ReleaseURI = $"{ReleasePrefix}{anidbFile.FileID}",
            IsPublic = true,
            Version = anidbFile.Version,
            Comment = anidbFile.Description,
            OriginalFilename = anidbFile.Filename,
            IsCensored = anidbFile.Censored,
            IsChaptered = anidbFile.Chaptered,
            IsCreditless = creditless,
            IsCorrupted = anidbFile.Quality is GetFile_Quality.Corrupted,
            IsDeprecated = anidbFile.Deprecated,
            Source = anidbFile.Source switch
            {
                GetFile_Source.TV => ReleaseSource.TV,
                GetFile_Source.DTV => ReleaseSource.TV,
                GetFile_Source.HDTV => ReleaseSource.TV,
                GetFile_Source.DVD => ReleaseSource.DVD,
                GetFile_Source.HKDVD => ReleaseSource.DVD,
                GetFile_Source.HDDVD => ReleaseSource.DVD,
                GetFile_Source.VHS => ReleaseSource.VHS,
                GetFile_Source.Camcorder => ReleaseSource.Camera,
                GetFile_Source.VCD => ReleaseSource.VCD,
                GetFile_Source.SVCD => ReleaseSource.VCD,
                GetFile_Source.LaserDisc => ReleaseSource.LaserDisc,
                GetFile_Source.BluRay => ReleaseSource.BluRay,
                GetFile_Source.Web => ReleaseSource.Web,
                GetFile_Source.Film8mm => ReleaseSource.Film,
                GetFile_Source.Film16mm => ReleaseSource.Film,
                GetFile_Source.Film35mm => ReleaseSource.Film,
                _ => ReleaseSource.Unknown,
            },
            Group = new()
            {
                ID = anidbFile.GroupID?.ToString() ?? string.Empty,
                Source = "AniDB",
                Name = string.IsNullOrEmpty(anidbFile.GroupName) ? string.Empty : anidbFile.GroupName,
                ShortName = string.IsNullOrEmpty(anidbFile.GroupShortName) ? string.Empty : anidbFile.GroupShortName,
            },
            MediaInfo = new()
            {
                AudioLanguages = anidbFile.AudioLanguages
                    .Select(a => a.GetTitleLanguage())
                    .ToList(),
                SubtitleLanguages = anidbFile.SubtitleLanguages
                    .Select(a => a.GetTitleLanguage())
                    .ToList(),
            },
            FileSize = size,
            Hashes = [
                    new() { Type = "ED2K", Value = hash },
                    ..settings.StoreHashes
                        ? video?.Hashes.Select(x => new HashDigest() { Type = x.Type, Value = x.Value, Metadata = x.Metadata }) ?? []
                        : [],
                ],
            ReleasedAt = anidbFile.ReleasedAt,
            CreatedAt = DateTime.Now,
        };

        // These percentages will probably be wrong, but we can tolerate that for now
        // until a better solution to get more accurate readings for the start/end ranges
        // is found.
        var offset = 0;
        foreach (var xref in anidbFile.EpisodeIDs)
        {
            releaseInfo.CrossReferences.Add(new()
            {
                AnidbAnimeID = anidbFile.AnimeID,
                AnidbEpisodeID = xref.EpisodeID,
                PercentageStart = xref.Percentage < 100 ? offset : 0,
                PercentageEnd = xref.Percentage < 100 ? offset + xref.Percentage : 100,
            });
            if (xref.Percentage < 100)
                offset += xref.Percentage;
        }
        foreach (var xref in anidbFile.OtherEpisodes)
        {
            releaseInfo.CrossReferences.Add(new()
            {
                AnidbEpisodeID = xref.EpisodeID,
                PercentageStart = xref.Percentage < 100 ? offset : 0,
                PercentageEnd = xref.Percentage < 100 ? offset + xref.Percentage : 100,
            });
            if (xref.Percentage < 100)
                offset += xref.Percentage;
        }

        logger.LogInformation("Found a release for Hash={Hash} & Size={Size} at AniDB!", hash, size);
        _memoryCache.Set(releaseId, releaseInfo, TimeSpan.FromMinutes(30));
        return releaseInfo;
    }

    /// <inheritdoc/>
    public TimeSpan? GetRescanDelay(IReleaseInfo existingInfo, IReleaseMatchAttempt lastAttempt)
    {
        if (existingInfo.IsPublic is false) return null;
        if (existingInfo.Source != ReleaseSource.Unknown && existingInfo.MediaInfo is not null)
            return null;
        var settings = configurationProvider.Load();
        // Attempts stored by older versions can have a count of 0; they count as the first.
        var attempt = Math.Max(lastAttempt.AttemptCount, 1);
        if (attempt > settings.RescanDelayHours.Length) return null;
        return TimeSpan.FromHours(settings.RescanDelayHours[attempt - 1]);
    }

    [GeneratedRegex(@"(?:(?<![a-z0-9])(?:nc|creditless)[\s_.]*(?:ed|op)(?![a-z]))(?:[\s_.]*(?:\d+(?!\d*p)))?", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ECMAScript)]
    private static partial Regex GeneratedCreditlessRegex();

    /// <summary>
    /// Helper to get the generated regex outside this class, since calling the
    /// method above seems to be causing problems due to the way it's compiled
    /// and this being a partial class.
    /// </summary>
    internal static Regex CreditlessRegex => GeneratedCreditlessRegex();

    /// <summary>
    /// Configure some aspects of the built-in AniDB release provider.
    /// </summary>
    [Display(Name = "Built-in AniDB Release Provider")]
    public class AnidbReleaseProviderSettings : IReleaseInfoProviderConfiguration, INewtonsoftJsonConfiguration
    {
        /// <summary>
        /// If set to true, hashes stored in the database will be included in
        /// the provided release info.
        /// </summary>
        [Display(Name = "Store existing hashes")]
        [DefaultValue(true)]
        public bool StoreHashes { get; set; } = true;

        /// <summary>
        /// If set to true, the release will be checked if it is creditless by
        /// checking all known file names, both local and remote for a 'NC' or
        /// 'creditless' tag.
        /// </summary>
        [Display(Name = "Check if release is creditless")]
        [DefaultValue(true)]
        public bool CheckCreditless { get; set; } = true;

        /// <summary>
        /// Delay in hours before each successive rescan attempt for releases
        /// with missing info (unknown source, or missing audio/subtitle
        /// languages). The number of entries also controls the maximum number
        /// of rescan attempts — once exhausted, no further rescans are
        /// scheduled. Default: 5 attempts at 6 h, 1 d, 3 d, 1 w, 3 mo.
        /// </summary>
        [Display(Name = "Rescan backoff schedule (hours per attempt)")]
        public int[] RescanDelayHours { get; set; } = [6, 24, 72, 168, 2160];
    }
}
