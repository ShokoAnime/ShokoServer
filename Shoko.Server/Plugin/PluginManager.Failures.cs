using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.QueueProcessor.Abstractions;

#pragma warning disable CS0618
namespace Shoko.Server.Plugin;

/// <summary>
///   Plugins that fail to start: why, what they refer to that is missing,
///   and the failures remembered for the next start.
/// </summary>
public partial class PluginManager
{
    #region Failures

    /// <summary>
    ///   The plugins that failed while the server was starting.
    /// </summary>
    /// <returns>Every plugin with a <see cref="LocalPluginInfo.FailureReason"/>, in load order.</returns>
    internal IReadOnlyList<LocalPluginInfo> GetFailedPlugins()
        => _pluginTypes.Where(pluginInfo => pluginInfo.HasFailed).ToList();

    /// <summary>
    ///   Records that a plugin failed a start-up step. A plugin that is not
    ///   loaded yet is also kept from loading, so the steps after this one
    ///   leave it out.
    /// </summary>
    /// <param name="pluginInfo">The plugin that failed.</param>
    /// <param name="doing">What the plugin was doing, for the log and the reason.</param>
    /// <param name="exception">The error it failed with.</param>
    internal void MarkFailed(LocalPluginInfo pluginInfo, string doing, Exception exception)
    {
        logger.LogError(exception, "Plugin \"{Name}\" failed while {Doing}. ({Version})", pluginInfo.Name, doing, pluginInfo.Version);
        MarkFailed(pluginInfo, DescribeFailure(doing, exception));
    }

    /// <summary>
    ///   Records that a plugin failed, for a reason already worded. A plugin
    ///   that is not loaded yet is also kept from loading.
    /// </summary>
    /// <param name="pluginInfo">The plugin that failed.</param>
    /// <param name="reason">Why, as shown to the admin.</param>
    private static void MarkFailed(LocalPluginInfo pluginInfo, string reason)
    {
        // The first failure is the one to show; what follows is usually its fallout.
        pluginInfo.FailureReason ??= reason;
        if (pluginInfo.IsActive)
            return;

        pluginInfo.CanLoad = false;
        pluginInfo.CannotLoadReason ??= pluginInfo.FailureReason;
    }

    /// <summary>
    ///   Creates the exports of every loaded plugin for a start-up step. A
    ///   plugin's export that cannot be created fails the plugin, where one
    ///   asked for later is only skipped: nothing may quietly go missing from
    ///   a start.
    /// </summary>
    /// <typeparam name="T">The contract to create the exports of.</typeparam>
    /// <returns>The exports that could be created.</returns>
    private IEnumerable<T> CreateExports<T>()
    {
        foreach (var type in GetTypes<T>().ToList())
        {
            object instance;
            try
            {
                instance = ActivatorUtilities.GetServiceOrCreateInstance(ISystemService.StaticServices, type);
            }
            catch (Exception ex)
            {
                // The core's own are not a plugin's failure to isolate.
                if (GetPluginInfo(type.Assembly) is { } pluginInfo && pluginInfo.ID != CorePlugin.StaticID)
                    MarkFailed(pluginInfo, $"creating its {typeof(T).Name} \"{type.Name}\"", ex);
                else
                    logger.LogWarning(ex, "Unable to initialize instance of type {TypeName}", type.FullName);
                continue;
            }

            yield return (T)instance;
        }
    }

    /// <summary>
    ///   Finds the plugin whose code an error was thrown from, going by the
    ///   stack traces of the error and of those inside it.
    /// </summary>
    /// <param name="exception">The error.</param>
    /// <returns>The first plugin other than the core found in a stack trace, or <c>null</c>.</returns>
    internal LocalPluginInfo? FindPluginBehind(Exception exception)
    {
        var pending = new Queue<Exception>([exception]);
        while (pending.TryDequeue(out var current))
        {
            foreach (var frame in new StackTrace(current, fNeedFileInfo: false).GetFrames())
                if (frame.GetMethod()?.DeclaringType?.Assembly is { } assembly &&
                    GetPluginInfo(assembly) is { } pluginInfo && pluginInfo.ID != CorePlugin.StaticID)
                    return pluginInfo;

            if (current is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions)
                    pending.Enqueue(inner);
            else if (current.InnerException is { } inner)
                pending.Enqueue(inner);
        }

        return null;
    }

    private static string DescribeFailure(string doing, Exception exception)
    {
        // Reflection wraps what the plugin threw, and the wrapper says nothing.
        while (exception is TargetInvocationException { InnerException: { } inner })
            exception = inner;

        return $"The plugin failed while {doing}: {exception.GetType().Name}: {exception.Message}";
    }

    private const string HostMismatchMessage = "The plugin was built for a different version of the server and refers to what this server does not have";

    /// <summary>
    ///   The runtime's message for a type that no longer implements a member
    ///   of an interface it declares, as when the interface's member changed.
    /// </summary>
    private static readonly Regex _missingImplementation = new(
        @"^Method '(?<method>[^']+)' in type '(?<type>[^']+)' from assembly '[^']*' does not have an implementation",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    /// <summary>
    ///   Describes a type that no longer implements a member of an interface
    ///   it declares: the plugin was built against an older version of that
    ///   interface, the server's or another plugin's.
    /// </summary>
    /// <param name="message">The <see cref="TypeLoadException"/>'s message.</param>
    /// <returns>The reason, or <c>null</c> when the message says something else.</returns>
    internal static string? DescribeMissingImplementation(string message)
        => _missingImplementation.Match(message) is { Success: true } match
            ? $"The plugin was built for a different version of the server or of a plugin it depends on: {match.Groups["type"].Value} does not implement {match.Groups["method"].Value} as the interface it implements now expects."
            : null;

    private const string RememberedFailuresFile = "failed-starts.json";

    private IReadOnlyDictionary<string, PluginReferenceChecker.AssemblySurface>? _hostSurfaces;

    private IReadOnlySet<string>? _hostProvidedAssemblies;

    /// <summary>
    ///   What the server's own assemblies define, read once.
    /// </summary>
    private IReadOnlyDictionary<string, PluginReferenceChecker.AssemblySurface> GetHostSurfaces()
        => _hostSurfaces ??= ReadSurfaces(new[] { typeof(IPlugin).Assembly, typeof(IQueueScheduler).Assembly, typeof(PluginManager).Assembly }
            .Select(assembly => assembly.Location)
            .Where(location => location.Length > 0));

    /// <summary>
    ///   Why a plugin's types could not be read: built for another version of
    ///   the server when the missing type should come from the server or the
    ///   runtime, naming it, or when a type no longer implements an interface
    ///   member that changed, naming both; or else a missing dependency.
    /// </summary>
    /// <param name="exception">What reading the plugin's types threw.</param>
    /// <returns>The reason, as shown to the admin.</returns>
    private string DescribeTypeLoadFailure(Exception exception)
    {
        const string AssemblyMarker = "from assembly '";
        if (exception is TypeLoadException && DescribeMissingImplementation(exception.Message) is { } missingImplementation)
            return missingImplementation;

        if (exception is not TypeLoadException { TypeName: { Length: > 0 } typeName } typeLoad)
            return MissingDependenciesMessage;

        var start = typeLoad.Message.IndexOf(AssemblyMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : typeLoad.Message.IndexOfAny([',', '\''], start + AssemblyMarker.Length);
        return end > 0 && GetHostProvidedAssemblies().Contains(typeLoad.Message[(start + AssemblyMarker.Length)..end])
            ? $"{HostMismatchMessage}: {typeName}."
            : MissingDependenciesMessage;
    }

    /// <summary>
    ///   The names of the assemblies every plugin gets from the server or the
    ///   runtime, whichever copy a plugin ships beside itself.
    /// </summary>
    private IReadOnlySet<string> GetHostProvidedAssemblies()
    {
        if (_hostProvidedAssemblies is not null)
            return _hostProvidedAssemblies;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trusted)
            foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                names.Add(Path.GetFileNameWithoutExtension(path));
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll", SearchOption.TopDirectoryOnly))
            names.Add(Path.GetFileNameWithoutExtension(path));
        return _hostProvidedAssemblies = names;
    }

    private Dictionary<string, PluginReferenceChecker.AssemblySurface> ReadSurfaces(IEnumerable<string> dlls)
    {
        var surfaces = new Dictionary<string, PluginReferenceChecker.AssemblySurface>(StringComparer.OrdinalIgnoreCase);
        foreach (var dll in dlls)
        {
            try
            {
                if (PluginReferenceChecker.AssemblySurface.Read(dll) is { } surface)
                    surfaces.TryAdd(surface.Name, surface);
            }
            // Native libraries and unreadable files are not this check's to judge.
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogTrace(ex, "Skipping a DLL whose metadata could not be read; {DllPath}", dll);
            }
        }

        return surfaces;
    }

    /// <summary>
    ///   Checks the plugin's DLLs for references to types and members the
    ///   given assemblies do not have.
    /// </summary>
    /// <param name="dlls">The plugin's DLLs.</param>
    /// <param name="targets">The assemblies to check against, by simple name.</param>
    /// <param name="message">What the mismatch is, to lead the reason with.</param>
    /// <returns>Why the plugin does not fit and what is missing, or <c>null</c> when nothing is missing.</returns>
    private (string Reason, IReadOnlyList<string> MissingMembers)? FindContractMismatch(IReadOnlyList<string> dlls, IReadOnlyDictionary<string, PluginReferenceChecker.AssemblySurface> targets, string message)
    {
        if (targets.Count is 0)
            return null;

        var missing = new List<string>();
        foreach (var dll in dlls)
        {
            if (targets.ContainsKey(Path.GetFileNameWithoutExtension(dll)))
                continue;

            try
            {
                missing.AddRange(PluginReferenceChecker.FindMissingReferences(dll, targets));
            }
            // Native libraries and unreadable files are not this check's to judge.
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogTrace(ex, "Skipping the contract check of a DLL that could not be read; {DllPath}", dll);
            }
        }

        if (missing.Count is 0)
            return null;

        const int Shown = 5;
        var distinct = missing.Distinct().ToList();
        var listed = string.Join(", ", distinct.Take(Shown));
        var rest = distinct.Count > Shown ? $" and {distinct.Count - Shown} more" : string.Empty;
        return ($"{message}: {listed}{rest}. Update the plugin, or disable or uninstall it.", distinct);
    }

    /// <summary>
    ///   Fails every enabled plugin that refers to types or members a plugin
    ///   it requires does not have, the way a plugin built for another server
    ///   is failed. An optional dependency that does not fit was already left
    ///   out of the plugin's load context (<see cref="FindUnsharedDependencies"/>).
    /// </summary>
    private void FailPluginsNotFittingTheirDependencies()
    {
        var enabled = _pluginTypes.Where(pluginInfo => pluginInfo.IsEnabled).ToList();
        foreach (var pluginInfo in enabled)
        {
            if (!pluginInfo.CanLoad || pluginInfo.ID == CorePlugin.StaticID)
                continue;

            foreach (var dependency in pluginInfo.Dependencies)
            {
                if (FindRequiredDependencyMismatch(pluginInfo, dependency, enabled) is not { } reason)
                    continue;

                logger.LogError("Not starting plugin \"{Name}\". {Reason} ({Version})", pluginInfo.Name, reason, pluginInfo.Version);
                MarkFailed(pluginInfo, reason);
                break;
            }
        }
    }

    /// <summary>
    ///   Checks a plugin against one of its required dependencies, if that
    ///   dependency is an enabled, loadable plugin other than the core.
    /// </summary>
    /// <returns>Why the plugin does not fit, or <c>null</c> when nothing is missing or the dependency is not checked.</returns>
    private string? FindRequiredDependencyMismatch(LocalPluginInfo pluginInfo, PluginDependency dependency, List<LocalPluginInfo> enabled)
    {
        if (dependency.IsOptional)
            return null;

        if (enabled.FirstOrDefault(other => other.ID == dependency.PluginID) is not { CanLoad: true } target || target.ID == CorePlugin.StaticID)
            return null;

        var byId = enabled.Where(other => other.CanLoad).ToDictionary(other => other.ID);
        var closure = DependencyClosure(pluginInfo.ID, pluginInfo.Dependencies, id => byId.TryGetValue(id, out var other) ? other.Dependencies : null);
        return FindDependencyMismatch(pluginInfo.DLLs, target.Name, target.Version.Version, target.DLLs, closure.Select(id => (id == target.ID, byId[id].DLLs)))?.Reason;
    }

    /// <summary>
    ///   Checks a plugin's DLLs for references to types and members a plugin
    ///   it depends on does not have. Only the assemblies the plugin gets from
    ///   the dependency are looked at: the ones the dependency exports, which
    ///   it shares even when the plugin ships its own copy, and the others it
    ///   ships that neither the plugin, the server nor the runtime has, and
    ///   that the plugin's load context does not take from another dependency
    ///   first: one exporting it, or one before it in the order the context
    ///   looks through them shipping it. A dependency's own copy of a third
    ///   plugin's contracts is never handed on when that plugin is one of the
    ///   dependent's too, and comes first.
    /// </summary>
    /// <param name="plugin">The plugin.</param>
    /// <param name="dependency">The dependency.</param>
    /// <param name="toLoad">The plugin versions about to load, to find the plugin's other dependencies in.</param>
    /// <returns>Why the plugin does not fit and what is missing, or <c>null</c> when nothing is missing.</returns>
    private (string Reason, IReadOnlyList<string> MissingMembers)? FindDependencyMismatch(InternalPluginInfo plugin, InternalPluginInfo dependency, IReadOnlyList<InternalPluginInfo> toLoad)
    {
        var byId = toLoad.ToDictionary(info => info.ID);
        var closure = DependencyClosure(plugin.ID, plugin.Dependencies, id => byId.TryGetValue(id, out var other) ? other.Dependencies : null);
        return FindDependencyMismatch(plugin.DLLs, dependency.Name, dependency.Version.Version, dependency.DLLs, closure.Select(id => (id == dependency.ID, (IReadOnlyList<string>)byId[id].DLLs)));
    }

    /// <summary>
    ///   The plugins a plugin depends on, directly or through another, as its
    ///   load context finds them, the core left out.
    /// </summary>
    /// <param name="pluginId">The plugin.</param>
    /// <param name="dependencies">Its dependencies.</param>
    /// <param name="findDependencies">The dependencies of a plugin about to load, or <c>null</c> when it is not.</param>
    /// <returns>The IDs of those about to load.</returns>
    internal static List<Guid> DependencyClosure(Guid pluginId, IEnumerable<PluginDependency> dependencies, Func<Guid, IEnumerable<PluginDependency>?> findDependencies)
    {
        var found = new List<Guid>();
        var seen = new HashSet<Guid> { pluginId, CorePlugin.StaticID };
        var queue = new Queue<Guid>(dependencies.Select(dependency => dependency.PluginID));
        while (queue.TryDequeue(out var id))
        {
            if (!seen.Add(id) || findDependencies(id) is not { } next)
                continue;

            found.Add(id);
            foreach (var dependency in next)
                queue.Enqueue(dependency.PluginID);
        }

        return found;
    }

    /// <summary>
    ///   Checks a plugin's DLLs against a dependency's, by the rules of
    ///   <see cref="FindDependencyMismatch(InternalPluginInfo, InternalPluginInfo, IReadOnlyList{InternalPluginInfo})"/>,
    ///   for the scan before the plugins are known and the check after it.
    /// </summary>
    /// <param name="dlls">The plugin's DLLs.</param>
    /// <param name="dependencyName">The dependency's name, for the reason.</param>
    /// <param name="dependencyVersion">The dependency's version, for the reason.</param>
    /// <param name="dependencyDlls">The dependency's DLLs, its main DLL first.</param>
    /// <param name="dependencyOrder">
    ///   The plugin's dependencies in the order its load context looks
    ///   through them, the one checked marked, each with its DLLs, main DLL
    ///   first.
    /// </param>
    /// <returns>Why the plugin does not fit and what is missing, or <c>null</c> when nothing is missing.</returns>
    private (string Reason, IReadOnlyList<string> MissingMembers)? FindDependencyMismatch(
        IReadOnlyList<string> dlls,
        string dependencyName,
        Version dependencyVersion,
        IReadOnlyList<string> dependencyDlls,
        IEnumerable<(bool IsChecked, IReadOnlyList<string> Dlls)> dependencyOrder
    )
    {
        if (dependencyDlls is not [var mainDllPath, ..])
            return null;

        var own = dlls.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exported = ReadExports(mainDllPath);
        // What another dependency hands out instead: whatever it exports, and what it ships when it comes first.
        var takenElsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var before = true;
        foreach (var (isChecked, otherDlls) in dependencyOrder)
        {
            if (isChecked)
            {
                before = false;
                continue;
            }

            if (otherDlls is not [var otherMainDll, ..])
                continue;

            takenElsewhere.UnionWith(ReadExports(otherMainDll));
            if (before)
                takenElsewhere.UnionWith(otherDlls.Select(Path.GetFileNameWithoutExtension).OfType<string>());
        }

        var surfaces = ReadSurfaces(dependencyDlls.Where(dll =>
            Path.GetFileNameWithoutExtension(dll) is var name && !GetHostProvidedAssemblies().Contains(name)
            && (exported.Contains(name) || !own.Contains(name) && !takenElsewhere.Contains(name))));
        return FindContractMismatch(
            dlls,
            surfaces,
            $"The plugin was built for a different version of plugin \"{dependencyName}\" ({dependencyVersion}) and refers to what it does not have"
        );
    }

    private static HashSet<string> ReadExports(string mainDllPath)
        => PluginLoadContext.ReadExportedAssemblies(mainDllPath, Path.ChangeExtension(mainDllPath, ".deps.json"));

    /// <summary>
    ///   Checks the namespace stamped into a plugin against
    ///   <see cref="PluginNamespaceRules"/>.
    /// </summary>
    /// <param name="stamped">The stamped namespace, if any.</param>
    /// <returns>
    ///   The namespace when the plugin claims a valid one, and why the plugin
    ///   fails when it claims one that is not.
    /// </returns>
    internal static (string? Namespace, string? FailureReason) CheckNamespace(string? stamped)
    {
        if (string.IsNullOrEmpty(stamped))
            return (null, null);

        return PluginNamespaceRules.Validate(stamped) is { } error
            ? (null, $"The plugin claims the namespace \"{stamped}\", which is not valid: {error}. Update the plugin, or disable or uninstall it.")
            : (stamped, null);
    }

    /// <summary>
    ///   Fails every plugin the scan picked to load that claims the namespace
    ///   of another one, naming the others, so the admin keeps one of them.
    /// </summary>
    internal void FailPluginsClaimingTheSameNamespace()
    {
        var claims = _pluginTypes
            .Where(pluginInfo => pluginInfo is { IsEnabled: true, Namespace: not null } && pluginInfo.ID != CorePlugin.StaticID)
            .GroupBy(pluginInfo => pluginInfo.Namespace!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1);
        foreach (var group in claims)
        {
            foreach (var pluginInfo in group)
            {
                var others = group.Where(other => other != pluginInfo).Select(other => $"\"{other.Name}\" ({other.ID})").ToList();
                var named = others.Count is 1
                    ? $"plugin {others[0]} also claims"
                    : $"plugins {string.Join(", ", others.Take(others.Count - 1))} and {others[^1]} also claim";
                var reason = $"The plugin claims the namespace \"{group.Key}\", which {named}. Disable, replace or uninstall all but one of them.";
                logger.LogError("Not starting plugin \"{Name}\". {Reason} ({Version})", pluginInfo.Name, reason, pluginInfo.Version);
                MarkFailed(pluginInfo, reason);
            }
        }
    }

    /// <summary>
    ///   Writes down that a plugin took the start down in a way that leaves
    ///   no web server to say so, so the next start leaves it out and says
    ///   why. Nothing is thrown: this runs while the start is already failing.
    /// </summary>
    /// <param name="pluginInfo">The plugin the failure was traced to.</param>
    /// <param name="doing">What the server was doing.</param>
    /// <param name="exception">The error.</param>
    internal void RememberFailureForNextStart(LocalPluginInfo pluginInfo, string doing, Exception exception)
    {
        try
        {
            while (exception is TargetInvocationException { InnerException: { } inner })
                exception = inner;

            var path = Path.Join(applicationPaths.PluginsPath, RememberedFailuresFile);
            var remembered = new Dictionary<string, string>
            {
                [GetRememberedFailureKey(pluginInfo.ID, pluginInfo.Version.Version)] =
                    $"The plugin stopped the server from starting the last time, while {doing}: {exception.GetType().Name}: {exception.Message.TrimEnd('.')}. It was left out of this start, and the next start tries it again.",
            };
            Directory.CreateDirectory(applicationPaths.PluginsPath);
            File.WriteAllText(path, JsonConvert.SerializeObject(remembered));
            logger.LogError(
                exception,
                "Plugin \"{Name}\" stopped the server from starting while {Doing}. The next start leaves it out and says so. ({Version})",
                pluginInfo.Name, doing, pluginInfo.Version
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write down the plugin that stopped the start");
        }
    }

    /// <summary>
    ///   Reads the plugins written down by <see cref="RememberFailureForNextStart"/>
    ///   and forgets them, so each is left out of one start only.
    /// </summary>
    /// <returns>The reason by plugin and version; empty when none was written down.</returns>
    private Dictionary<string, string> TakeRememberedFailures()
    {
        var path = Path.Join(applicationPaths.PluginsPath, RememberedFailuresFile);
        try
        {
            if (!File.Exists(path))
                return [];

            var remembered = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
            File.Delete(path);
            return remembered;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read the plugins that stopped the last start; {Path}", path);
            return [];
        }
    }

    private static string GetRememberedFailureKey(Guid pluginID, Version version)
        => $"{pluginID}@{version}";

    #endregion
}
