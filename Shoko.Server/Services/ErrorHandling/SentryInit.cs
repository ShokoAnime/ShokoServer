using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Newtonsoft.Json;
using NHibernate.Exceptions;
using Sentry;
using Sentry.AspNetCore;
using Shoko.Abstractions.Core;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Extensions;
using Shoko.Server.Plugin;
using Shoko.Server.Providers.AniDB.UDP.Exceptions;
using Shoko.Server.Server;
using Shoko.Server.Settings;

namespace Shoko.Server.Services.ErrorHandling;

public static partial class SentryInit
{
    /// <summary>
    ///   The share of errors reported to the Shoko team's Sentry.
    /// </summary>
    internal const double BuiltInSampleRate = 0.5;

    /// <summary>
    ///   The plugins whose own errors are reported, set when Sentry starts;
    ///   the first-party ones until then.
    /// </summary>
    private static IReadOnlySet<Guid>? _reportedPlugins;

    /// <summary>
    ///   Where and how the server reports its errors.
    /// </summary>
    /// <param name="Dsn">The DSN to report to.</param>
    /// <param name="SampleRate">The share of errors reported.</param>
    /// <param name="ReportedPlugins">The plugins whose own errors are reported, or every plugin's when empty.</param>
    internal sealed record SentryReporting(string Dsn, double SampleRate, IReadOnlySet<Guid> ReportedPlugins);

    public static IServiceCollection AddSentryConfig(this IServiceCollection services, ISettingsProvider settingsProvider)
    {
        if (GetReporting(settingsProvider.GetSettings().Sentry, PluginManager.GetVersionInformation()) is null)
            return services;

        services.AddSentry();

        return services;
    }

    public static IWebHostBuilder UseSentryConfig(this IWebHostBuilder webHost, ISettingsProvider settingsProvider)
    {
        // Get the release and extra info from the assembly.
        var versionInfo = PluginManager.GetVersionInformation();
        if (GetReporting(settingsProvider.GetSettings().Sentry, versionInfo) is not { } reporting)
            return webHost;

        _reportedPlugins = reporting.ReportedPlugins;
        return webHost.UseSentry(Action);

        void Action(SentryAspNetCoreOptions opts)
        {
            // Assign the DSN key and release version.
            opts.Dsn = reporting.Dsn;
            opts.Environment = versionInfo.Channel is ReleaseChannel.Stable ? "stable" : "dev";
            opts.Release = versionInfo.Version.ToSemanticVersioningString(versionInfo.Channel);

            // Conditionally assign the extra info if they're included in the assembly.
            if (versionInfo.SourceRevision is { Length: > 0 } gitCommit) opts.DefaultTags.Add("commit", gitCommit);
            if (versionInfo.ReleaseTag is { Length: > 0 } gitTag) opts.DefaultTags.Add("commit.tag", gitTag);

            opts.SampleRate = (float)reporting.SampleRate;

            opts.SetBeforeSend(BeforeSentrySend);
        }
    }

    /// <summary>
    ///   Where and how the server reports, or <c>null</c> when it reports nothing. A usable DSN the admin set is used on
    ///   any build, with the admin's sample rate and plugins, and any other non-empty value turns reporting off. With
    ///   an empty or <c>null</c> DSN, a stable or dev build reports to the built-in DSN with the built-in sample rate
    ///   and the first-party plugins, and a debug build reports nothing.
    /// </summary>
    /// <param name="settings">The Sentry settings.</param>
    /// <param name="versionInfo">The build's version information.</param>
    /// <returns>The reporting, or <c>null</c>.</returns>
    internal static SentryReporting? GetReporting(SentrySettings settings, VersionInformation versionInfo)
    {
        if (settings.Dsn?.Trim() is { Length: > 0 } dsn)
            return IsUsableDsn(dsn)
                ? new(dsn, Math.Clamp(settings.SampleRate, 0, 1), settings.ReportedPlugins.ToHashSet())
                : null;
        if (versionInfo.Channel is not ReleaseChannel.Stable and not ReleaseChannel.Dev)
            return null;
        return IsUsableDsn(Constants.SentryDsn)
            ? new(Constants.SentryDsn, BuiltInSampleRate, FirstPartyPluginIDs)
            : null;
    }

    /// <summary>
    ///   Whether a DSN is one to report to: it starts with <c>http://</c> or
    ///   <c>https://</c>. Any other value turns reporting off.
    /// </summary>
    /// <param name="dsn">The DSN.</param>
    /// <returns><c>true</c> for a usable DSN.</returns>
    internal static bool IsUsableDsn(string dsn)
        => UsableDsnRegex().IsMatch(dsn);

    [GeneratedRegex(@"^https?://")]
    private static partial Regex UsableDsnRegex();

    private static readonly HashSet<Type> _ignoredEvents = new() {
        typeof(FileNotFoundException),
        typeof(DirectoryNotFoundException),
        typeof(UnauthorizedAccessException),
        typeof(HttpRequestException),
        typeof(DatabaseNotReadyException),
    };

    private static readonly HashSet<Type> _includedEvents = new()
    {
        typeof(InvalidOperationException),
        typeof(NullReferenceException),
        typeof(ArgumentException),
        typeof(ArgumentNullException),
        typeof(ArgumentOutOfRangeException),
        typeof(IndexOutOfRangeException),
        typeof(GenericADOException),
        typeof(UnexpectedUDPResponseException)
    };

    /// <summary>
    ///   The plugins whose failures are reported: the ones the Shoko team
    ///   ships. Legacy Plex, TMDB, AniList, the Offline Importer and WebAOM.
    /// </summary>
    internal static readonly IReadOnlySet<Guid> FirstPartyPluginIDs = JsonConvert.DeserializeObject<List<Guid>>(FirstPartyPluginIDsJson)!.ToHashSet();

    /// <summary>
    ///   <see cref="FirstPartyPluginIDs"/> as a JSON array, the default of
    ///   <see cref="SentrySettings.ReportedPlugins"/>.
    /// </summary>
    internal const string FirstPartyPluginIDsJson =
        """["d5b194ef-6f9d-455b-beb3-b23af899bb21","85d0c34f-240f-4da3-8512-d0b45118a9f4","e73c1e23-111a-4cf0-bab8-054b738c5101","72a6ff39-2bff-534c-9216-d03cd38e7346","8c8d75f2-cd0c-5c0b-9a9e-8c2c6d3e5f1a"]""";

    /// <summary>
    ///   What <see cref="DecideFromLogger"/> answered for each logger category.
    ///   A logger's assembly is loaded before it writes, so an answer holds
    ///   once the plugins are loaded; nothing is kept before that.
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool?> _loggerDecisions = new(StringComparer.Ordinal);

    private static bool? DecideFromLoggerCached(string loggerName)
    {
        if (_loggerDecisions.TryGetValue(loggerName, out var decision))
            return decision;

        var pluginAssemblies = LoadedPluginAssemblies();
        decision = DecideFromLogger(loggerName, pluginAssemblies, _reportedPlugins ?? FirstPartyPluginIDs);
        if (pluginAssemblies.Count > 0)
            _loggerDecisions.TryAdd(loggerName, decision);
        return decision;
    }

    private static SentryEvent? BeforeSentrySend(SentryEvent arg)
    {
        // The cheap checks first, so an event dropped by its type never walks its stack.
        var ex = arg.Exception;
        if (!ExceptionAllowed(ex) && !(arg.Logger is not null && arg.Level >= SentryLevel.Fatal)) return null;

        // A logger of a plugin whose failures are not reported wrote the event's text, so it is dropped whoever threw;
        // otherwise the stack decides, then the logger.
        var loggerDecision = string.IsNullOrEmpty(arg.Logger) ? null : DecideFromLoggerCached(arg.Logger);
        if (loggerDecision is false) return null;

        var reported = (ex is null ? null : DecideFromStack(ex, _reportedPlugins ?? FirstPartyPluginIDs)) ?? loggerDecision ?? true;
        return reported ? arg : null;
    }

    /// <summary>
    ///   Whether a failure was thrown by code whose failures are reported: the
    ///   server, its dependencies, or a first-party plugin, rather than a
    ///   third-party plugin. The innermost exception's throw site decides.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="reportedPlugins">The plugins whose own failures are reported, or every plugin's when empty.</param>
    /// <returns><c>false</c> when another plugin threw it.</returns>
    internal static bool ThrownByReportedCode(Exception exception, IReadOnlySet<Guid> reportedPlugins)
        => DecideFromStack(exception, reportedPlugins) ?? true;

    private static bool? DecideFromStack(Exception exception, IReadOnlySet<Guid> reportedPlugins)
    {
        var chain = new List<Exception>();
        for (var current = exception; current is not null; current = current.InnerException)
            chain.Add(current);

        // The innermost exception was thrown first, so its stack is read first.
        for (var index = chain.Count - 1; index >= 0; index--)
        {
            var frames = new StackTrace(chain[index], false).GetFrames()
                .Select(frame => frame.GetMethod()?.Module.Assembly)
                .OfType<Assembly>()
                .Select(assembly => (assembly.GetName().Name ?? string.Empty, (AssemblyLoadContext.GetLoadContext(assembly) as PluginLoadContext)?.PluginID));
            if (DecideFromFrames(frames, reportedPlugins) is { } decision)
                return decision;
        }

        return null;
    }

    /// <summary>
    ///   Decides from a logger's category whether its event is reported: a
    ///   category naming an assembly only plugins load (the name itself, or
    ///   the name followed by a dot) belongs to those plugins, the longest such
    ///   name winning, and is reported when any of them is reported, or for any
    ///   plugin when <paramref name="reportedPlugins"/> is empty.
    /// </summary>
    /// <param name="loggerName">The logger's category.</param>
    /// <param name="pluginAssemblies">The name and plugin of every assembly only plugins load.</param>
    /// <param name="reportedPlugins">The plugins whose own failures are reported, or every plugin's when empty.</param>
    /// <returns>Whether to report it, or <c>null</c> when the category names no plugin's assembly.</returns>
    internal static bool? DecideFromLogger(string? loggerName, IEnumerable<(string AssemblyName, Guid PluginID)> pluginAssemblies, IReadOnlySet<Guid> reportedPlugins)
    {
        if (string.IsNullOrEmpty(loggerName))
            return null;

        var owners = pluginAssemblies
            .Where(a => a.AssemblyName.Length > 0 && (loggerName == a.AssemblyName || loggerName.StartsWith(a.AssemblyName + '.', StringComparison.Ordinal)))
            .GroupBy(a => a.AssemblyName.Length)
            .MaxBy(group => group.Key);
        if (owners is null)
            return null;

        return reportedPlugins.Count is 0 || owners.Any(owner => reportedPlugins.Contains(owner.PluginID));
    }

    /// <summary>
    ///   The last list of <see cref="LoadedPluginAssemblies"/>, with the number
    ///   of assemblies loaded when it was made.
    /// </summary>
    private static PluginAssemblyList? _pluginAssemblies;

    /// <summary>
    ///   A list of <see cref="LoadedPluginAssemblies"/>, a reference so threads
    ///   swap it whole.
    /// </summary>
    /// <param name="LoadedCount">The number of assemblies loaded when it was made.</param>
    /// <param name="Assemblies">The assemblies.</param>
    private sealed record PluginAssemblyList(int LoadedCount, IReadOnlyList<(string AssemblyName, Guid PluginID)> Assemblies);

    /// <summary>
    ///   The assemblies plugins load that the server does not, each with its
    ///   plugin. Plugin load contexts are never unloaded, but they and the
    ///   server keep loading assemblies on first use, so the list is made again
    ///   whenever the number of loaded assemblies has changed.
    /// </summary>
    private static IReadOnlyList<(string AssemblyName, Guid PluginID)> LoadedPluginAssemblies()
    {
        var pluginContexts = AssemblyLoadContext.All.OfType<PluginLoadContext>().ToList();
        if (pluginContexts.Count is 0)
            return [];

        var defaultAssemblies = AssemblyLoadContext.Default.Assemblies.ToList();
        var pluginAssemblies = pluginContexts.Select(context => (context.PluginID, Assemblies: context.Assemblies.ToList())).ToList();
        var loadedCount = defaultAssemblies.Count + pluginAssemblies.Sum(context => context.Assemblies.Count);
        if (_pluginAssemblies is { } cached && cached.LoadedCount == loadedCount)
            return cached.Assemblies;

        var serverAssemblies = defaultAssemblies
            .Select(assembly => assembly.GetName().Name)
            .OfType<string>()
            .ToHashSet();
        var assemblies = pluginAssemblies
            .SelectMany(context => context.Assemblies.Select(assembly => (AssemblyName: assembly.GetName().Name ?? string.Empty, context.PluginID)))
            .Where(assembly => !serverAssemblies.Contains(assembly.AssemblyName))
            .ToList();
        _pluginAssemblies = new(loadedCount, assemblies);
        return assemblies;
    }

    /// <summary>
    ///   Decides from the assemblies of a stack's frames, the throw site first,
    ///   whether its failure is reported. The runtime's own frames are skipped.
    ///   The first frame of the server or of a plugin decides: the server's are
    ///   reported, a plugin's only for a plugin in <paramref name="reportedPlugins"/>,
    ///   or for any plugin when it is empty. A stack that only runs through the
    ///   server's dependencies is reported.
    /// </summary>
    /// <param name="frames">Each frame's assembly name, and its plugin's ID when a plugin loaded it.</param>
    /// <param name="reportedPlugins">The plugins whose own failures are reported, or every plugin's when empty.</param>
    /// <returns>Whether to report it, or <c>null</c> when no frame decides.</returns>
    internal static bool? DecideFromFrames(IEnumerable<(string AssemblyName, Guid? PluginID)> frames, IReadOnlySet<Guid> reportedPlugins)
    {
        var seenDependency = false;
        foreach (var (assemblyName, pluginID) in frames)
        {
            if (pluginID is { } id)
                return reportedPlugins.Count is 0 || reportedPlugins.Contains(id);
            if (IsRuntimeAssembly(assemblyName))
                continue;
            if (assemblyName.StartsWith("Shoko.", StringComparison.Ordinal))
                return true;
            seenDependency = true;
        }

        return seenDependency ? true : null;
    }

    private static bool IsRuntimeAssembly(string assemblyName)
        => assemblyName is "mscorlib" or "netstandard" ||
            assemblyName.StartsWith("System.", StringComparison.Ordinal) || assemblyName == "System" ||
            assemblyName.StartsWith("Microsoft.", StringComparison.Ordinal);

    internal static bool ExceptionAllowed(Exception? ex)
    {
        while (true)
        {
            if (ex is null) return false;

            var type = ex.GetType();
            var innerType = ex.InnerException?.GetType();
            if (_ignoredEvents.Contains(type) || (innerType is not null && _ignoredEvents.Contains(innerType))) return false;

            if (type.GetCustomAttribute<SentryIgnoreAttribute>() is not null) return false;

            if (ex is GenericADOException)
            {
                // Error codes: https://www.sqlite.org/rescode.html
                if (ex.InnerException is SqliteException
                    {
                        SqliteErrorCode:
                            4 /* aborted by app */ or
                            8 /* readonly db */ or
                            10 /* disk I/O error */ or
                            11 /* corrupt db */ or
                            13 /* db or fs is full */ or
                            14 /* cannot open file */ or
                            22 /* no LFS support */ or
                            26 /* file is not a database */
                    }) return false;
                if (ex.InnerException is MySqlException { Number: (int)MySqlErrorCode.UnableToConnectToHost }) return false;
            }

            if (_includedEvents.Contains(type)) return true;
            if (type.GetCustomAttribute<SentryIncludeAttribute>() is not null) return true;

            if (ex is WebException webEx)
            {
                if (webEx.Response is HttpWebResponse { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden }) return false;
                if (webEx.Status == WebExceptionStatus.ConnectFailure) return false;
            }

            if (ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden }) return false;

            // JobExecutionException no longer exists — unwrap any remaining exception and continue
            if (ex?.InnerException != null) ex = ex.InnerException;
            else return false;
        }
    }
}
