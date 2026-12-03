using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.Telemetry;

namespace Shoko.Server.Plugin;

/// <summary>
///   The trace and metric sources each plugin wants exported.
/// </summary>
public partial class PluginManager
{
    #region Telemetry Sources

    /// <summary>
    ///   The source names plugins registered through
    ///   <see cref="TelemetrySourceExtensions.AddTelemetrySource{TPlugin}(IServiceCollection, string)"/>,
    ///   with the plugin whose services registered them.
    /// </summary>
    private readonly List<(string NamePattern, LocalPluginInfo PluginInfo)> _telemetrySourceRegistrations = [];

    /// <summary>
    ///   Takes the source names a plugin's service registration added out of
    ///   the service collection, since only the server reads them.
    /// </summary>
    /// <param name="pluginInfo">The plugin whose services were registered.</param>
    /// <param name="serviceCollection">The service collection.</param>
    /// <param name="before">The service descriptors before the plugin registered its services.</param>
    /// <exception cref="InvalidOperationException">A source names another plugin.</exception>
    private void TakeTelemetrySourceRegistrations(LocalPluginInfo pluginInfo, IServiceCollection serviceCollection, IReadOnlyCollection<ServiceDescriptor> before)
    {
        var descriptors = serviceCollection
            .Except(before)
            .Where(descriptor => descriptor.ImplementationInstance is TelemetrySourceRegistration)
            .ToList();
        var registrations = descriptors.ConvertAll(descriptor => (TelemetrySourceRegistration)descriptor.ImplementationInstance!);
        if (registrations.FirstOrDefault(registration => registration.PluginType != pluginInfo.PluginType) is { } foreign)
            throw new InvalidOperationException($"It registered the telemetry source \"{foreign.NamePattern}\" for the plugin type \"{foreign.PluginType.FullName}\", which is not its own.");

        foreach (var descriptor in descriptors)
            serviceCollection.Remove(descriptor);
        _telemetrySourceRegistrations.AddRange(registrations.Select(registration => (registration.NamePattern, pluginInfo)));
    }

    /// <summary>
    ///   The source names the active plugins that have not failed registered,
    ///   in load order.
    /// </summary>
    /// <remarks>
    ///   A registration was taken before the plugin was initialized, which put
    ///   a new info in its place, so it is read through the current one.
    /// </remarks>
    /// <returns>The source names and patterns.</returns>
    internal IReadOnlyList<string> GetPluginTelemetrySources()
        => _telemetrySourceRegistrations
            .Select(registration => (registration.NamePattern, PluginInfo: _pluginTypes[registration.PluginInfo.LoadOrder]))
            .Where(registration => registration.PluginInfo is { IsActive: true, FailureReason: null })
            .OrderBy(registration => registration.PluginInfo.LoadOrder)
            .Select(registration => registration.NamePattern)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    #endregion
}
