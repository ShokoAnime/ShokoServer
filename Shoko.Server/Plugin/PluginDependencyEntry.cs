using System;

namespace Shoko.Server.Plugin;

/// <summary>
///   One plugin dependency, as a plugin's <c>PackageDependencies</c> assembly
///   metadata carries it.
/// </summary>
internal readonly record struct PluginDependencyEntry(Guid PluginID, string VersionRange, bool IsOptional);
