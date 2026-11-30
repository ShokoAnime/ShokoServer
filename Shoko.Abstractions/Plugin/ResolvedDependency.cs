using System.Collections.Generic;
using Shoko.Abstractions.Plugin.Enums;
using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Abstractions.Plugin;

/// <summary>
///   Result of resolving a single plugin dependency against installed plugins.
/// </summary>
public sealed class ResolvedDependency
{
    /// <summary>
    ///   The dependency declaration from the plugin manifest or metadata.
    /// </summary>
    public required PluginDependency Dependency { get; init; }

    /// <summary>
    ///   Whether a compatible installed plugin was found, and, when the
    ///   dependencies are resolved for the plugin declaring them, given to
    ///   it; see <see cref="State"/>.
    /// </summary>
    public required bool IsResolved { get; init; }

    /// <summary>
    ///   The installed plugin that satisfies the dependency, if resolved.
    /// </summary>
    public LocalPluginInfo? Plugin { get; init; }

    /// <summary>
    ///   A human-readable message describing the resolution result (e.g. the
    ///   reason resolution failed).
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    ///   Whether the plugin was given the dependency in the current session,
    ///   and if not, why not. <see cref="DependencyState.Unknown"/> when the
    ///   dependencies were resolved without the plugin declaring them.
    /// </summary>
    public DependencyState State { get; init; }

    /// <summary>
    ///   The types and members the plugin refers to that the dependency does
    ///   not have, when <see cref="State"/> is
    ///   <see cref="DependencyState.MissingMembers"/>. Otherwise empty.
    /// </summary>
    public IReadOnlyList<string> MissingMembers { get; init; } = [];
}
