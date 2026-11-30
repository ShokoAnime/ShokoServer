using System.Text.Json.Serialization;
using Newtonsoft.Json.Converters;

namespace Shoko.Abstractions.Plugin.Enums;

/// <summary>
///   Whether a plugin was given one of its dependencies in the current
///   session, and if not, why not.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum DependencyState : byte
{
    /// <summary>
    ///   Not worked out, as for a dependency list resolved without the plugin
    ///   declaring it.
    /// </summary>
    Unknown = 0,

    /// <summary>
    ///   An installed version in range is loaded and given to the plugin.
    /// </summary>
    Resolved = 1,

    /// <summary>
    ///   No version of the dependency is installed.
    /// </summary>
    NotInstalled = 2,

    /// <summary>
    ///   The dependency is installed but disabled.
    /// </summary>
    Disabled = 3,

    /// <summary>
    ///   The loaded version of the dependency is outside the plugin's range.
    /// </summary>
    VersionOutOfRange = 4,

    /// <summary>
    ///   The loaded version of the dependency is in range, but does not have
    ///   types or members the plugin refers to, so an optional dependency is
    ///   not given to the plugin. See
    ///   <see cref="ResolvedDependency.MissingMembers"/>.
    /// </summary>
    MissingMembers = 5,

    /// <summary>
    ///   The dependency is enabled but not loaded, or failed while the server
    ///   was starting.
    /// </summary>
    NotLoaded = 6,
}
