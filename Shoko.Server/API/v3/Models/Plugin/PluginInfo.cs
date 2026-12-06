using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Shoko.Abstractions.Core;
using Shoko.Server.API.v3.Models.Configuration;
using Shoko.Server.Plugin;
using Shoko.Server.Services;

using AbstractPluginInfo = Shoko.Abstractions.Plugin.Models.LocalPluginInfo;

namespace Shoko.Server.API.v3.Models.Plugin;

/// <summary>
/// A plugin definition.
/// </summary>
public class PluginInfo(AbstractPluginInfo pluginInfo)
{
    /// <summary>
    ///   The unique identifier for the plugin.
    /// </summary>
    [Required]
    public Guid ID { get; init; } = pluginInfo.ID;

    /// <summary>
    ///   The name of the plugin.
    /// </summary>
    [Required]
    public string Name { get; init; } = pluginInfo.Name;

    /// <summary>
    ///   A short, unique name the plugin reserves for itself, which other
    ///   plugins and conventions may key off, or <c>null</c> when it claims
    ///   none.
    /// </summary>
    public string? Namespace { get; init; } = pluginInfo.Namespace;

    /// <summary>
    ///   Whether the plugin is a meta plugin, one whose only code is its
    ///   generated plugin class, so it only brings in its dependencies, or
    ///   <c>null</c> when its build did not say.
    /// </summary>
    public bool? IsMeta { get; init; } = pluginInfo.IsMeta;

    /// <summary>
    ///   The description of the plugin.
    /// </summary>
    [Required]
    public string Description { get; init; } = pluginInfo.Description;

    /// <summary>
    ///   The version of the plugin.
    /// </summary>
    [Required]
    public Version Version { get; init; } = pluginInfo.Version.Version;

    /// <summary>
    ///   The .NET runtime identifier (e.g. <c>"win-64"</c>, <c>"linux-x64"</c>, etc.) the component was built for.
    /// </summary>
    [Required]
    public string RuntimeIdentifier { get; init; } = pluginInfo.Version.RuntimeIdentifier;

    /// <summary>
    ///   The version of the plugin abstractions that the plugin was built
    ///   against.
    /// </summary>
    [Required]
    public Version AbstractionVersion { get; init; } = pluginInfo.Version.AbstractionVersion;

    /// <summary>
    ///   The source revision of the component, if available.
    /// </summary>
    public string? SourceRevision { get; init; } = pluginInfo.Version.SourceRevision;

    /// <summary>
    ///   The release tag tied to the source revision, if available.
    /// </summary>
    public string? ReleaseTag { get; init; } = pluginInfo.Version.ReleaseTag;

    /// <summary>
    /// The release channel of the component.
    /// </summary>
    [Required]
    public ReleaseChannel Channel { get; init; } = pluginInfo.Version.Channel;

    /// <summary>
    /// The date and time the component was released.
    /// </summary>
    [Required]
    public DateTime ReleasedAt { get; init; } = pluginInfo.Version.ReleasedAt;

    /// <summary>
    ///   The author(s) of the plugin.
    /// </summary>
    public string? Authors { get; set; } = pluginInfo.Authors;

    /// <summary>
    ///   The repository URL for the plugin, if provided.
    /// </summary>
    public string? RepositoryUrl { get; init; } = pluginInfo.RepositoryUrl;

    /// <summary>
    ///   The home-page URL for the plugin, if provided.
    /// </summary>
    public string? HomepageUrl { get; init; } = pluginInfo.HomepageUrl;

    /// <summary>
    ///   The URL of the plugin's documentation, if provided.
    /// </summary>
    public string? DocsUrl { get; init; } = pluginInfo.DocsUrl;

    /// <summary>
    ///   The URL to report the plugin's issues at, if provided.
    /// </summary>
    public string? IssuesUrl { get; init; } = pluginInfo.IssuesUrl;

    /// <summary>
    ///   The order in which the plugin was loaded.
    /// </summary>
    [Required]
    public int LoadOrder { get; init; } = pluginInfo.LoadOrder;

    /// <summary>
    ///   The thumbnail for the plugin, if it is available for the plugin.
    /// </summary>
    public PackageImageInfo? Thumbnail { get; init; } = pluginInfo.Thumbnail is null ? null : new PackageImageInfo(pluginInfo.Thumbnail);

    /// <summary>
    ///   The icon for the plugin, if it is available for the plugin.
    /// </summary>
    public PackageImageInfo? Icon { get; init; } = pluginInfo.Icon is null ? null : new PackageImageInfo(pluginInfo.Icon);

    /// <summary>
    /// When the plugin was installed locally.
    /// </summary>
    [Required]
    public DateTime InstalledAt { get; init; } = pluginInfo.InstalledAt;

    /// <summary>
    ///   The size of the plugin on disk, in bytes: its folder, or its DLL with
    ///   the files named after it, or for the core's built-in plugin the
    ///   server's application folder without the plugins and web UI it ships.
    /// </summary>
    [Required]
    public long InstalledSize { get; init; } = pluginInfo.InstalledSize;

    /// <summary>
    ///   Indicates the plugin is currently installed. Will only be <c>false</c>
    ///   if the plugin has be uninstalled in the current session.
    /// </summary>
    [Required]
    public bool IsInstalled { get; init; } = pluginInfo.IsInstalled;

    /// <summary>
    ///   Indicates the plugin is currently enabled for use in the current
    ///   session or for the next session.
    /// </summary>
    [Required]
    public bool IsEnabled { get; init; } = pluginInfo.IsEnabled;

    /// <summary>
    ///   Indicates the current version of the plugin is pinned.
    /// </summary>
    [Required]
    public bool IsPinned { get; set; } = pluginInfo.IsPinned;

    /// <summary>
    ///   Indicates a <c>.keep</c> file protects this version of the plugin
    ///   from the purge of inactive plugin versions.
    /// </summary>
    [Required]
    public bool IsKept { get; set; } = pluginInfo.IsKept;

    /// <summary>
    ///   Indicates a <c>.dependency</c> file marks this version as installed
    ///   as a dependency of another plugin.
    /// </summary>
    [Required]
    public bool IsDependency { get; set; } = pluginInfo.IsDependency;

    /// <summary>
    ///   Indicates the plugin has no enabled state of its own: it is installed
    ///   as a dependency and enabled while an enabled plugin depends on it.
    /// </summary>
    [Required]
    public bool IsEnabledOnDemand { get; init; } = pluginInfo.IsEnabledOnDemand;

    /// <summary>
    ///   Indicates the plugin is currently loaded in the current session.
    /// </summary>
    [Required]
    public bool IsActive { get; init; } = pluginInfo.IsActive;

    /// <summary>
    ///   Indicates a restart would change whether the plugin is loaded: it is
    ///   enabled, not loaded and can load, or it is loaded but disabled or no
    ///   longer able to load, such as when a plugin it requires was disabled.
    ///   An enabled plugin that is not loaded and cannot load is not waiting
    ///   on a restart; see <see cref="CanLoad"/> and
    ///   <see cref="CannotLoadReason"/> instead.
    /// </summary>
    [Required]
    public bool RestartPending { get; init; } = pluginInfo.RestartPending;

    /// <summary>
    ///   Indicates the plugin can be loaded by the current runtime. Missing
    ///   assemblies, incompatible ABI versions or unsatisfied plugin
    ///   dependencies will prevent loading. Follows the dependencies as they
    ///   are enabled, disabled, installed and uninstalled, so a loaded plugin
    ///   can show it will not load after a restart.
    /// </summary>
    [Required]
    public bool CanLoad { get; init; } = pluginInfo.CanLoad;

    /// <summary>
    ///   Why the plugin cannot be loaded, when <see cref="CanLoad"/> is
    ///   <c>false</c> and the reason is known. Otherwise <c>null</c>.
    /// </summary>
    public string? CannotLoadReason { get; init; } = pluginInfo.CannotLoadReason;

    /// <summary>
    ///   Indicates the plugin failed while the server was starting: while it
    ///   was loaded, registered, initialized, set up or made ready. The
    ///   server does not finish starting until the plugin is disabled,
    ///   replaced or uninstalled and the server restarted.
    /// </summary>
    [Required]
    public bool HasFailed { get; init; } = pluginInfo.HasFailed;

    /// <summary>
    ///   What the plugin was doing when it failed and the error it failed
    ///   with, when <see cref="HasFailed"/> is <c>true</c>. Otherwise
    ///   <c>null</c>.
    /// </summary>
    public string? FailureReason { get; init; } = pluginInfo.FailureReason;

    /// <summary>
    ///   Indicates if the plugin can be uninstalled by the user.
    /// </summary>
    [Required]
    public bool CanUninstall { get; init; } = pluginInfo.CanUninstall;

    /// <summary>
    ///   The plugin's dependencies on other plugins.
    /// </summary>
    [Required]
    public IReadOnlyList<PluginDependency> Dependencies { get; init; } = pluginInfo.Dependencies?.Select(d => new PluginDependency(d)).ToArray() ?? [];

    /// <summary>
    ///   Information about the plugin's main configuration, if it declares one,
    ///   without its <c>Plugin</c>.
    /// </summary>
    public ConfigurationInfo? Configuration { get; init; } = pluginInfo.ConfigurationInfo is null ? null : new(pluginInfo.ConfigurationInfo, withPlugin: false);

    /// <summary>
    ///   Indicates if the plugin can be enabled or disabled by the user.
    /// </summary>
    [Required]
    public bool CanEnableOrDisable { get; init; } = pluginInfo.ID != CorePlugin.StaticID && pluginInfo.IsInstalled;

    /// <summary>
    ///   The directory containing the plugin DLLs, if the plugin is not placed
    ///   in the root of the plugins directory.
    /// </summary>
    public string? ContainingDirectory { get; init; } = !string.IsNullOrEmpty(pluginInfo.ContainingDirectory)
        ? pluginInfo.ContainingDirectory.Replace(ApplicationPaths.Instance.PluginsPath, "%PluginsPath%").Replace(ApplicationPaths.Instance.ApplicationPath, "%ApplicationPath%")
        : null;

    /// <summary>
    ///   All DLLs for the plugin. The first path will always be the main DLL
    ///   which contains the plugin implementation.
    /// </summary>
    [Required]
    public IReadOnlyList<string> DLLs { get; init; } = pluginInfo.DLLs
        .Select(path => path.Replace(ApplicationPaths.Instance.PluginsPath, "%PluginsPath%").Replace(ApplicationPaths.Instance.ApplicationPath, "%ApplicationPath%"))
        .ToArray();
}
