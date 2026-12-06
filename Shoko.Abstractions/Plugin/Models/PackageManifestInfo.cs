using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shoko.Abstractions.Plugin.Models;

/// <summary>
///   Information about a package manifest.
/// </summary>
public sealed class PackageManifestInfo
{
    /// <summary>
    ///   Unique package identifier.
    /// </summary>
    [JsonPropertyName("id")]
    [JsonProperty("id")]
    public required Guid PackageID { get; init; }

    /// <summary>
    ///   Package display name.
    /// </summary>
    [JsonPropertyName("name")]
    [JsonProperty("name")]
    public required string Name { get; init; }

    /// <summary>
    ///   Describes what the package does at a high level.
    /// </summary>
    [JsonPropertyName("overview")]
    [JsonProperty("overview")]
    public required string Overview { get; init; }

    /// <summary>
    ///   The author(s) of the package and plugin releases contained within it.
    /// </summary>
    [JsonPropertyName("authors")]
    [JsonProperty("authors")]
    public required string Authors { get; init; }

    /// <summary>
    ///   The repository URL for the package and plugin releases contained
    ///   within it, if provided.
    /// </summary>
    [JsonPropertyName("repository_url")]
    [JsonProperty("repository_url")]
    public required string? RepositoryUrl { get; init; }

    /// <summary>
    ///   The home-page URL for the package and plugin releases contained within
    ///   it, if provided.
    /// </summary>
    [JsonPropertyName("homepage_url")]
    [JsonProperty("homepage_url")]
    public required string? HomepageUrl { get; init; }

    /// <summary>
    ///   The URL of the plugin's documentation, if provided.
    /// </summary>
    [JsonPropertyName("docs_url")]
    [JsonProperty("docs_url")]
    public string? DocsUrl { get; init; }

    /// <summary>
    ///   The URL to report the plugin's issues at, if provided.
    /// </summary>
    [JsonPropertyName("issues_url")]
    [JsonProperty("issues_url")]
    public string? IssuesUrl { get; init; }

    /// <summary>
    ///   Search tags.
    /// </summary>
    [MaxLength(20)]
    [JsonPropertyName("tags")]
    [JsonProperty("tags")]
    public required IReadOnlyList<string> Tags { get; init; }

    /// <summary>
    ///   The thumbnail for the plugin, if it's available.
    /// </summary>
    [JsonPropertyName("thumbnail")]
    [JsonProperty("thumbnail")]
    public required PackageImageInfo? Thumbnail { get; init; }

    /// <summary>
    ///   The icon for the plugin, if it's available. Square, and meant for
    ///   the places the thumbnail is too wide for.
    /// </summary>
    [JsonPropertyName("icon")]
    [JsonProperty("icon")]
    public required PackageImageInfo? Icon { get; init; }

    /// <summary>
    ///   Whether the package is a meta plugin, one that only brings in its
    ///   dependencies, or <c>null</c> when the manifest does not say.
    /// </summary>
    [JsonPropertyName("is_meta")]
    [JsonProperty("is_meta")]
    public bool? IsMeta { get; init; }

    /// <summary>
    ///   Available releases from the manifest.
    /// </summary>
    [JsonPropertyName("releases")]
    [JsonProperty("releases")]
    public required IReadOnlyList<PackageReleaseInfo> Releases { get; init; }

    /// <summary>
    ///   When this manifest was last fetched.
    /// </summary>
    [JsonPropertyName("last_fetched_at")]
    [JsonProperty("last_fetched_at")]
    public DateTime LastFetchedAt { get; init; }

    /// <summary>
    ///   Free-form data about the package from its manifest's
    ///   <c>extensions</c>, for frontends and tooling. Passed through as is;
    ///   the server never reads it.
    /// </summary>
    [JsonProperty("extensions", NullValueHandling = NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore]
    public JObject? Extensions { get; init; }
}
