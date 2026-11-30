using System;
using System.Collections.Generic;
using Shoko.Abstractions.Plugin.Enums;

namespace Shoko.Server.Plugin;

/// <summary>
///   An optional dependency the scan did not give a plugin, and why.
/// </summary>
/// <param name="DependencyID">The dependency's plugin ID.</param>
/// <param name="State">
///   <see cref="DependencyState.VersionOutOfRange"/> or
///   <see cref="DependencyState.MissingMembers"/>.
/// </param>
/// <param name="Reason">Why, as logged.</param>
/// <param name="MissingMembers">What the plugin refers to that the dependency does not have.</param>
internal sealed record UnsharedDependency(Guid DependencyID, DependencyState State, string Reason, IReadOnlyList<string> MissingMembers);
