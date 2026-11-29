using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Server.Plugin;

using AbstractPackageArchiveInfo = Shoko.Abstractions.Plugin.Models.PackageArchiveInfo;
using AbstractPackageReleaseInfo = Shoko.Abstractions.Plugin.Models.PackageReleaseInfo;

namespace Shoko.Server.API.v3.Models.Plugin;

/// <summary>
/// Information about a package archive file for download.
/// </summary>
public class PackageArchiveInfo(AbstractPackageReleaseInfo releaseInfo, AbstractPackageArchiveInfo archiveInfo, IReadOnlyList<LocalPluginInfo> pluginInfoList, IPluginManager pluginManager)
{
    /// <summary>
    ///   Runtime identifier for the version. Will be <c>"any"</c> for universal
    ///   packages.
    /// </summary>
    [Required]
    public string RuntimeIdentifier { get; init; } = archiveInfo.RuntimeIdentifier;

    /// <summary>
    ///   Semantic version for minimum ABI version required to run this version.
    /// </summary>
    [Required]
    public Version AbstractionVersion { get; init; } = archiveInfo.AbstractionVersion;

    /// <summary>
    ///   Indicates if the archive is ABI and runtime compatible with the current system.
    /// </summary>
    [Required]
    public bool IsCompatible { get; init; } = pluginManager.IsAbiAndRuntimeCompatible(archiveInfo.AbstractionVersion, archiveInfo.RuntimeIdentifier);

    /// <summary>
    ///   Indicates if the archive is installed on the system.
    /// </summary>
    [Required]
    public bool IsInstalled { get; init; } = (
        releaseInfo.SourceRevision is { Length: > 0 } a
        ? pluginInfoList.FirstOrDefault(p =>
            p.Version.SourceRevision is { Length: > 0 } b && string.Equals(a, b) &&
            p.Version.AbstractionVersion == archiveInfo.AbstractionVersion &&
            p.Version.RuntimeIdentifier == archiveInfo.RuntimeIdentifier
        )
        : pluginInfoList.FirstOrDefault(p =>
            PluginPackageManager.IsSameVersion(p, releaseInfo) &&
            p.Version.AbstractionVersion == archiveInfo.AbstractionVersion &&
            p.Version.RuntimeIdentifier == archiveInfo.RuntimeIdentifier
        ) ?? pluginInfoList.FirstOrDefault(p =>
            PluginPackageManager.IsSameVersion(p, releaseInfo) &&
            p.Version.AbstractionVersion == archiveInfo.AbstractionVersion &&
            p.Version.RuntimeIdentifier == IPluginManager.AnyRuntimeIdentifier
        )
    ) is not null;

    /// <summary>
    ///   Download URL for the package's archive.
    /// </summary>
    [Required]
    public string ArchiveUrl { get; init; } = archiveInfo.ArchiveUrl;

    /// <summary>
    ///   SHA256 checksum for integrity verification.
    /// </summary>
    [Required]
    public string ArchiveChecksum { get; init; } = archiveInfo.ArchiveChecksum;

    /// <summary>
    ///   The archive's packed size, the zip's own, in bytes, or <c>null</c> when its manifest does
    ///   not say.
    /// </summary>
    public long? PackedSize { get; init; } = archiveInfo.PackedSize > 0 ? archiveInfo.PackedSize : null;

    /// <summary>
    ///   The size of the archive's files once unpacked, in bytes, or
    ///   <c>null</c> when its manifest does not say.
    /// </summary>
    public long? UnpackedSize { get; init; } = archiveInfo.UnpackedSize > 0 ? archiveInfo.UnpackedSize : null;

    /// <summary>
    ///   Free-form data about the archive from its manifest, passed through as
    ///   is for frontends; the server never reads it. Left out when the
    ///   manifest has none.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public JObject? Extensions { get; init; } = archiveInfo.Extensions;
}
