using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Shoko.Abstractions.Core;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Web;
using Shoko.Server.Telemetry;

namespace Shoko.Server.Services;

/// <summary>
///   Reads the release manifests of the server and the Shoko Web UI, keeping
///   a copy of each in the data folder for an hour.
/// </summary>
public class ReleaseManifestReader(ILogger<ReleaseManifestReader> logger, IHttpClientFactory httpClientFactory, IApplicationPaths applicationPaths)
{
    private static readonly TimeSpan _cacheTTL = TimeSpan.FromHours(1);

    private readonly SemverVersionComparer _versionComparer = SemverVersionComparer.Default;

    #region Models

    /// <summary>
    ///   A release manifest.
    /// </summary>
    internal class ManifestModel
    {
        [JsonProperty("Stable")]
        public List<ManifestEntry> Stable { get; set; } = [];

        [JsonProperty("Dev")]
        public List<ManifestEntry> Dev { get; set; } = [];
    }

    /// <summary>
    ///   A release in a manifest.
    /// </summary>
    public class ManifestEntry
    {
        [JsonProperty("version")]
        public string Version { get; set; } = string.Empty;

        [JsonProperty("minServerVersion")]
        public string? MinServerVersion { get; set; }

        [JsonProperty("maxServerVersion")]
        public string? MaxServerVersion { get; set; }

        [JsonProperty("downloadUrl")]
        public string DownloadUrl { get; set; } = string.Empty;

        [JsonProperty("checksum")]
        public string? Checksum { get; set; }

        [JsonProperty("releaseNotes")]
        public string? ReleaseNotes { get; set; }

        [JsonProperty("commit")]
        public string? Commit { get; set; }

        [JsonProperty("tag")]
        public string? Tag { get; set; }

        [JsonProperty("date")]
        public DateTime? Date { get; set; }
    }

    #endregion

    #region Reading

    /// <summary>
    ///   Fetches a manifest, or reads the cached copy while it is fresh. A
    ///   manifest that cannot be fetched falls back to the cached copy.
    /// </summary>
    /// <param name="manifestUrl">The manifest's URL.</param>
    /// <param name="localName">The name of the cached copy in the data folder.</param>
    /// <param name="force">Fetch the manifest even while the cached copy is fresh.</param>
    /// <param name="cancellationToken">A cancellation token for cancelling the fetch.</param>
    /// <returns>Every release in the manifest, newest first.</returns>
    public async Task<IReadOnlyList<(ManifestEntry Entry, ReleaseChannel Channel, Version Version)>> FetchManifestAsync(
        string manifestUrl,
        string localName,
        bool force,
        CancellationToken cancellationToken = default
    )
    {
        var cachedFilePath = Path.Join(applicationPaths.DataPath, localName);
        var manifest = force ? null : await ReadCachedManifest(manifestUrl, localName, cachedFilePath, stale: false, cancellationToken);
        if (manifest is null)
        {
            // Fetched outside the cache lookup, so a slow or failed fetch is not counted as the lookup's.
            try
            {
                using var client = httpClientFactory.CreateClient("Default");
                var response = await client.GetStringAsync(new Uri(manifestUrl), cancellationToken);
                manifest = JsonConvert.DeserializeObject<ManifestModel>(response);
                await File.WriteAllTextAsync(cachedFilePath, response, CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    logger.LogDebug("Gave up fetching the manifest from {ManifestUrl}", manifestUrl);
                else if (ex is not HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                    logger.LogWarning(ex, "Failed to fetch manifest from {ManifestUrl}", manifestUrl);

                manifest = await ReadCachedManifest(manifestUrl, localName, cachedFilePath, stale: true, CancellationToken.None);
            }
        }

        if (manifest is null)
            return [];

        var collected = new List<(ManifestEntry Entry, ReleaseChannel Channel, Version Version)>();
        foreach (var entry in manifest.Stable ?? [])
            collected.Add((entry, ReleaseChannel.Stable, ParseVersion(entry.Version)));
        foreach (var entry in manifest.Dev ?? [])
            collected.Add((entry, ReleaseChannel.Dev, ParseVersion(entry.Version)));
        return collected
            .OrderByDescending(entry => (entry.Version, entry.Channel), _versionComparer)
            .DistinctBy(entry => entry.Entry.Version)
            .ToList();
    }

    #endregion

    #region Conversion

    /// <summary>
    ///   Converts a manifest entry to release information.
    /// </summary>
    /// <param name="entry">The manifest entry.</param>
    /// <param name="channel">The channel the entry is listed under.</param>
    /// <returns>The release information.</returns>
    public static ReleaseVersionInformation ToReleaseInfo(ManifestEntry entry, ReleaseChannel channel)
        => new()
        {
            Version = ParseVersion(entry.Version),
            Description = entry.ReleaseNotes?.Trim() ?? string.Empty,
            SourceRevision = entry.Commit is { Length: > 0 } commit ? commit : string.Empty,
            ReleaseTag = entry.Tag is { Length: > 0 } tag ? tag : entry.Version,
            Channel = channel,
            ReleasedAt = entry.Date ?? DateTime.MinValue,
        };

    /// <summary>
    ///   Converts a manifest entry to web UI release information.
    /// </summary>
    /// <param name="entry">The manifest entry.</param>
    /// <param name="channel">The channel the entry is listed under.</param>
    /// <returns>The web UI release information.</returns>
    public static WebUIReleaseInformation ToWebUIReleaseInfo(ManifestEntry entry, ReleaseChannel channel)
    {
        var baseInfo = ToReleaseInfo(entry, channel);
        return new()
        {
            Version = baseInfo.Version,
            Description = baseInfo.Description,
            SourceRevision = baseInfo.SourceRevision,
            ReleaseTag = baseInfo.ReleaseTag,
            Channel = baseInfo.Channel,
            ReleasedAt = baseInfo.ReleasedAt,
            MinimumServerVersion = TryParseVersion(entry.MinServerVersion),
            MinimumServerChannel = GetImpliedChannel(entry.MinServerVersion),
            MaximumServerVersion = TryParseVersion(entry.MaxServerVersion),
            MaximumServerChannel = GetImpliedChannel(entry.MaxServerVersion),
        };
    }

    /// <summary>
    ///   Reads the cached copy of a manifest, as one cache lookup: a fresh
    ///   copy, or with <paramref name="stale"/> any copy, after a failed fetch.
    /// </summary>
    /// <param name="manifestUrl">The manifest's URL, for the log.</param>
    /// <param name="localName">The name of the cached copy in the data folder.</param>
    /// <param name="cachedFilePath">The cached copy's path.</param>
    /// <param name="stale">Take a copy older than the cache's lifetime.</param>
    /// <param name="cancellationToken">A cancellation token for cancelling the read.</param>
    /// <returns>The manifest, or <c>null</c> when there is no copy to take or it cannot be read.</returns>
    private async Task<ManifestModel?> ReadCachedManifest(string manifestUrl, string localName, string cachedFilePath, bool stale, CancellationToken cancellationToken)
    {
        var span = ShokoTelemetry.StartCacheLookup(localName);
        var result = ShokoTelemetry.CacheMiss;
        Exception? failure = null;
        try
        {
            if (!File.Exists(cachedFilePath) || !stale && File.GetLastWriteTimeUtc(cachedFilePath) <= DateTime.UtcNow.Subtract(_cacheTTL))
                return null;

            var manifest = JsonConvert.DeserializeObject<ManifestModel>(await File.ReadAllTextAsync(cachedFilePath, cancellationToken));
            if (manifest is not null)
                result = stale ? ShokoTelemetry.CacheStale : ShokoTelemetry.CacheHit;
            return manifest;
        }
        catch (Exception ex)
        {
            failure = ex;
            if (ex is not OperationCanceledException)
                logger.LogWarning(ex, "Failed to parse cached manifest from {ManifestUrl}", manifestUrl);
            return null;
        }
        finally
        {
            ShokoTelemetry.FinishCacheLookup(span, localName, result, failure);
        }
    }

    /// <summary>
    ///   Parses a release version, <c>-dev.N</c> becoming the revision.
    /// </summary>
    /// <param name="version">The version, with or without a leading <c>v</c>.</param>
    /// <returns>The version.</returns>
    internal static Version ParseVersion(string version)
        => Version.Parse(version.Replace("-dev", "").TrimStart('v').TrimStart('V'));

    /// <summary>
    ///   Parses a release version like <see cref="ParseVersion"/>, if there is
    ///   one and it is valid.
    /// </summary>
    /// <param name="version">The version, with or without a leading <c>v</c>.</param>
    /// <returns>The version, or <c>null</c>.</returns>
    internal static Version? TryParseVersion(string? version)
        => version is { Length: > 0 } && Version.TryParse(version.Replace("-dev", "").TrimStart('v').TrimStart('V'), out var parsed) ? parsed : null;

    /// <summary>
    ///   The release channel a version string implies, for comparing the
    ///   version <see cref="ParseVersion"/> reads from it:
    ///   <see cref="ReleaseChannel.Dev"/> for <c>X.Y.Z-dev.N</c>,
    ///   <see cref="ReleaseChannel.Stable"/> for fewer than four parts, and
    ///   <see cref="ReleaseChannel.Auto"/> for four parts or a version that
    ///   cannot be read. A channel the context gives, such as the list of a
    ///   manifest an entry sits in, wins over it.
    /// </summary>
    /// <param name="version">The version, with or without a leading <c>v</c>.</param>
    /// <returns>The channel.</returns>
    internal static ReleaseChannel GetImpliedChannel(string? version)
        => version is { Length: > 0 } && version.Contains("-dev") ? ReleaseChannel.Dev
            : TryParseVersion(version) is { } parsed ? parsed.Revision < 0 ? ReleaseChannel.Stable : ReleaseChannel.Auto
            : ReleaseChannel.Auto;

    /// <summary>
    ///   Writes a version the way <see cref="ParseVersion"/> and
    ///   <see cref="GetImpliedChannel"/> read it back: a prerelease as
    ///   <c>X.Y.Z-dev.N</c>, <c>-dev.0</c> included.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="channel">The channel to compare it by.</param>
    /// <returns>The version string.</returns>
    internal static string FormatVersion(Version version, ReleaseChannel channel)
        => version.ToSemanticVersioningString(channel);

    #endregion
}
