using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Enums;
using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Server.Plugin;

/// <summary>
///   Resolves plugin-to-plugin dependencies and provides dependency-graph
///   queries against the currently installed plugins.
/// </summary>
public class PluginDependencyResolver : IPluginDependencyResolver
{
    private readonly IPluginManager _pluginManager;

    private readonly Func<Guid, Guid, UnsharedDependency?> _findUnshared;

    public PluginDependencyResolver(IPluginManager pluginManager)
        : this(pluginManager, pluginManager is PluginManager manager ? manager.GetUnsharedDependency : (_, _) => null)
    {
    }

    /// <summary>
    ///   A resolver reading what the scan did not give each plugin from
    ///   <paramref name="findUnshared"/>.
    /// </summary>
    internal PluginDependencyResolver(IPluginManager pluginManager, Func<Guid, Guid, UnsharedDependency?> findUnshared)
    {
        _pluginManager = pluginManager;
        _findUnshared = findUnshared;
    }

    public DependencyResolutionResult ResolveDependencies(LocalPluginInfo plugin)
        => Resolve(plugin.Dependencies, plugin.ID);

    public DependencyResolutionResult ResolveDependencies(IReadOnlyList<PluginDependency> dependencies)
        => Resolve(dependencies, null);

    private DependencyResolutionResult Resolve(IReadOnlyList<PluginDependency> dependencies, Guid? dependentID)
    {
        var allPlugins = _pluginManager.GetPluginInfos();
        var resolved = new List<ResolvedDependency>(dependencies.Count);
        foreach (var dep in dependencies)
            resolved.Add(ResolveSingle(dep, allPlugins, dependentID));

        var canResolve = resolved
            .Where(r => !r.Dependency.IsOptional)
            .All(r => r.IsResolved);

        return new DependencyResolutionResult
        {
            CanResolve = canResolve,
            Dependencies = resolved,
        };
    }

    public IReadOnlyList<LocalPluginInfo> GetDependents(LocalPluginInfo plugin)
    {
        var allPlugins = _pluginManager.GetPluginInfos()
            .Where(p => p.IsActive && p.IsInstalled)
            .ToList();

        var dependents = new List<LocalPluginInfo>();
        foreach (var candidate in allPlugins)
        {
            if (candidate.ID == plugin.ID)
                continue;

            foreach (var dep in candidate.Dependencies)
            {
                if (dep.PluginID == plugin.ID)
                {
                    dependents.Add(candidate);
                    break;
                }
            }
        }

        return dependents;
    }

    public bool IsVersionSatisfied(string versionRange, Version candidate)
        => PluginVersionRange.IsSatisfied(versionRange, candidate);

    #region Lifecycle Validation

    public DependencyResolutionResult ValidateEnable(LocalPluginInfo plugin)
    {
        // Enabling applies on the next start, so a dependency counts when it will load then: an
        // installed version in range that is enabled, or enabled on demand, which this enables.
        var allPlugins = _pluginManager.GetPluginInfos();
        var resolved = new List<ResolvedDependency>(plugin.Dependencies.Count);
        foreach (var dependency in plugin.Dependencies)
        {
            var installed = allPlugins.Where(p => p.ID == dependency.PluginID && p.IsInstalled).ToList();
            var matching = installed
                .Where(p => (p.IsEnabled || p.IsEnabledOnDemand) && IsVersionSatisfied(dependency.VersionRange, p.Version.Version))
                .OrderByDescending(p => p.IsActive)
                .FirstOrDefault();
            resolved.Add(new()
            {
                Dependency = dependency,
                IsResolved = matching is not null,
                Plugin = matching,
                Message = matching is not null
                    ? null
                    : installed.FirstOrDefault() is { } other
                        ? installed.Any(p => IsVersionSatisfied(dependency.VersionRange, p.Version.Version))
                            ? $"Plugin '{other.Name}' ({other.ID}) is installed but disabled."
                            : $"Plugin '{other.Name}' ({other.ID}) is installed, but no installed version satisfies '{dependency.VersionRange}'."
                        : $"No installed plugin found matching ID '{dependency.PluginID}' with version '{dependency.VersionRange}'.",
            });
        }

        return new()
        {
            CanResolve = resolved.Where(r => !r.Dependency.IsOptional).All(r => r.IsResolved),
            Dependencies = resolved,
        };
    }

    public IReadOnlyList<LocalPluginInfo> ValidateDisable(LocalPluginInfo plugin)
        => GetDependents(plugin)
            .Where(dependent => dependent.Dependencies.Any(dependency => dependency.PluginID == plugin.ID && !dependency.IsOptional))
            .ToList();

    public IReadOnlyList<LocalPluginInfo> GetUninstallCascade(LocalPluginInfo plugin)
    {
        var allPlugins = _pluginManager.GetPluginInfos()
            .Where(p => p.IsActive && p.IsInstalled && p.ID != plugin.ID)
            .ToList();

        var cascade = new List<LocalPluginInfo>();
        var visited = new HashSet<Guid>();
        CollectDependents(plugin.ID, allPlugins, cascade, visited);
        return cascade;
    }

    private void CollectDependents(
        Guid pluginId,
        IReadOnlyList<LocalPluginInfo> allPlugins,
        List<LocalPluginInfo> cascade,
        HashSet<Guid> visited)
    {
        foreach (var candidate in allPlugins)
        {
            if (visited.Contains(candidate.ID))
                continue;

            // A plugin that only optionally depends on it goes on without it.
            if (candidate.Dependencies.Any(d => d.PluginID == pluginId && !d.IsOptional))
            {
                visited.Add(candidate.ID);
                cascade.Add(candidate);
                // Recurse: dependents of this dependent may also be affected
                CollectDependents(candidate.ID, allPlugins, cascade, visited);
            }
        }
    }

    #endregion

    /// <summary>
    ///   Resolves one dependency against the plugins of the current session.
    ///   For the plugin declaring it, an optional dependency the scan did not
    ///   give it is not resolved, and says why.
    /// </summary>
    private ResolvedDependency ResolveSingle(PluginDependency dep, IReadOnlyList<LocalPluginInfo> allPlugins, Guid? dependentID)
    {
        var versionRange = dep.VersionRange;
        var installed = allPlugins.Where(p => p.ID == dep.PluginID && p.IsInstalled).ToList();
        if (installed.Count is 0)
            return Unresolved(DependencyState.NotInstalled, $"No installed plugin found matching ID '{dep.PluginID}' with version '{versionRange}'.");

        if (installed.FirstOrDefault(p => p.IsActive) is not { } active)
            return installed.Any(p => p.IsEnabled || p.IsEnabledOnDemand)
                ? Unresolved(DependencyState.NotLoaded, installed[0].CannotLoadReason is { } cannotLoad
                    ? $"Plugin '{installed[0].Name}' ({installed[0].ID}) is enabled but not loaded: {cannotLoad}"
                    : $"Plugin '{installed[0].Name}' ({installed[0].ID}) is enabled but not loaded.")
                : Unresolved(DependencyState.Disabled, $"Plugin '{installed[0].Name}' ({installed[0].ID}) is installed but is disabled.");

        // The scan's verdict comes first: it is what the plugin was given.
        if (dependentID is { } id && _findUnshared(id, dep.PluginID) is { } unshared)
            return Unresolved(unshared.State, unshared.Reason, unshared.MissingMembers);

        if (!PluginVersionRange.IsSatisfied(versionRange, active.Version.ComparableVersion))
            return Unresolved(
                DependencyState.VersionOutOfRange,
                $"Plugin '{active.Name}' ({active.ID}) is installed but version {active.Version.Version} does not satisfy '{versionRange}'."
            );

        if (active.HasFailed)
            return Unresolved(DependencyState.NotLoaded, $"Plugin '{active.Name}' ({active.ID}) failed: {active.FailureReason}");

        return new()
        {
            Dependency = dep,
            IsResolved = true,
            Plugin = active,
            State = DependencyState.Resolved,
        };

        ResolvedDependency Unresolved(DependencyState state, string message, IReadOnlyList<string>? missingMembers = null)
            => new()
            {
                Dependency = dep,
                IsResolved = false,
                Message = message,
                State = state,
                MissingMembers = missingMembers ?? [],
            };
    }
}
