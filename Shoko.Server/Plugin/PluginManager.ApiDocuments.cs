using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.Web.OpenApi;

namespace Shoko.Server.Plugin;

/// <summary>
///   The API documents each plugin writes itself.
/// </summary>
public partial class PluginManager
{
    #region API Documents

    /// <summary>
    ///   The API documents and document sources plugins registered through
    ///   <see cref="ApiDocumentExtensions"/>, with the plugin whose services
    ///   registered them.
    /// </summary>
    private readonly List<(ApiDocumentRegistration Registration, LocalPluginInfo PluginInfo)> _apiDocumentRegistrations = [];

    /// <summary>
    ///   Takes the API documents and document sources a plugin's service
    ///   registration added out of the service collection, since only the
    ///   server reads them.
    /// </summary>
    /// <param name="pluginInfo">The plugin whose services were registered.</param>
    /// <param name="serviceCollection">The service collection.</param>
    /// <param name="before">The service descriptors before the plugin registered its services.</param>
    /// <exception cref="InvalidOperationException">A registration names another plugin, or a document name is registered twice.</exception>
    private void TakeApiDocumentRegistrations(LocalPluginInfo pluginInfo, IServiceCollection serviceCollection, IReadOnlyCollection<ServiceDescriptor> before)
    {
        var descriptors = serviceCollection
            .Except(before)
            .Where(descriptor => descriptor.ImplementationInstance is ApiDocumentRegistration)
            .ToList();
        var registrations = descriptors.ConvertAll(descriptor => (ApiDocumentRegistration)descriptor.ImplementationInstance!);
        if (registrations.FirstOrDefault(registration => registration.PluginType != pluginInfo.PluginType) is { } foreign)
            throw new InvalidOperationException($"It registered the API document type \"{foreign.ImplementationType.FullName}\" for the plugin type \"{foreign.PluginType.FullName}\", which is not its own.");
        if (registrations.Where(registration => registration.Document is not null).GroupBy(registration => registration.Document!.Name).FirstOrDefault(group => group.Count() > 1) is { } twice)
            throw new InvalidOperationException($"It registered the API document \"{twice.Key}\" more than once.");

        foreach (var descriptor in descriptors)
            serviceCollection.Remove(descriptor);
        _apiDocumentRegistrations.AddRange(registrations.Select(registration => (registration, pluginInfo)));
    }

    /// <summary>
    ///   The API documents and document sources of the active plugins that
    ///   have not failed, in load order.
    /// </summary>
    /// <remarks>
    ///   A registration was taken before the plugin was initialized, which put
    ///   a new info in its place, so it is read through the current one.
    /// </remarks>
    /// <returns>The registrations, with their plugins.</returns>
    internal IReadOnlyList<(ApiDocumentRegistration Registration, LocalPluginInfo PluginInfo)> GetPluginApiDocuments()
        => _apiDocumentRegistrations
            .Select(registration => (registration.Registration, PluginInfo: _pluginTypes[registration.PluginInfo.LoadOrder]))
            .Where(registration => registration.PluginInfo is { IsActive: true, FailureReason: null })
            .OrderBy(registration => registration.PluginInfo.LoadOrder)
            .ToList();

    #endregion
}
