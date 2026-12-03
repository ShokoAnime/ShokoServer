using System;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Plugin;

namespace Shoko.Abstractions.Telemetry;

/// <summary>
///   Registers the trace and metric sources a plugin wants exported.
/// </summary>
public static class TelemetrySourceExtensions
{
    /// <summary>
    ///   Registers the <c>ActivitySource</c> and <c>Meter</c> names your
    ///   plugin's traces and metrics come from, beyond those named after its
    ///   own assembly, such as those of the libraries it ships. Call it from
    ///   <c>IPluginServiceRegistration.RegisterServices</c>.
    /// </summary>
    /// <remarks>
    ///   Sources and meters named after the plugin's assembly (<c>MyPlugin</c>
    ///   and <c>MyPlugin.*</c>) are exported without registering. A registered
    ///   name is exported while the plugin is active, when the server exports
    ///   traces or metrics at all. A name may end in <c>*</c> to take every
    ///   name it begins, such as <c>MyPlugin.Core.*</c>. Names of the core's
    ///   own sources are ignored.
    /// </remarks>
    /// <typeparam name="TPlugin">The plugin the sources belong to.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="namePattern">The source and meter name, or a pattern ending in <c>*</c>, such as <c>MyPlugin.Core.*</c>.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The pattern is empty, is <c>*</c> alone, or holds a <c>*</c> before its end.</exception>
    public static IServiceCollection AddTelemetrySource<TPlugin>(this IServiceCollection services, string namePattern)
        where TPlugin : class, IPlugin
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(namePattern);
        namePattern = namePattern.Trim();
        if (namePattern is "*" || namePattern.IndexOf('*') is var star && star >= 0 && star != namePattern.Length - 1)
            throw new ArgumentException($"\"{namePattern}\" is not a source name or a pattern ending in '*' after a name.", nameof(namePattern));

        services.AddSingleton(new TelemetrySourceRegistration(typeof(TPlugin), namePattern));
        return services;
    }
}
