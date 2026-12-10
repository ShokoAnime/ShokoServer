using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Logging;
using Shoko.Abstractions.Logging.Models;
using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Server.Plugin;

/// <summary>
///   The default log level rules and log destinations each plugin brings.
/// </summary>
public partial class PluginManager
{
    #region Log Level Rules

    /// <summary>
    ///   The log level rules plugins registered through
    ///   <see cref="LogLevelRuleExtensions.AddLogLevelRule{TPlugin}(IServiceCollection, string, Microsoft.Extensions.Logging.LogLevel?, Microsoft.Extensions.Logging.LogLevel?)"/>,
    ///   with the plugin whose services registered them.
    /// </summary>
    private readonly List<(LogLevelRule Rule, LocalPluginInfo PluginInfo)> _logLevelRuleRegistrations = [];

    /// <summary>
    ///   The log destinations plugins declared through
    ///   <see cref="LogLevelRuleExtensions.AddLogDestination{TPlugin}(IServiceCollection, string, string?, string?, int?)"/>,
    ///   with the plugin whose services declared them.
    /// </summary>
    private readonly List<(LogDestination Destination, LocalPluginInfo PluginInfo)> _logDestinationRegistrations = [];

    /// <summary>
    ///   Takes the log level rules and log destinations a plugin's service
    ///   registration added out of the service collection, since only the
    ///   plugin manager reads them.
    /// </summary>
    /// <param name="pluginInfo">The plugin whose services were registered.</param>
    /// <param name="serviceCollection">The service collection.</param>
    /// <param name="before">The service descriptors before the plugin registered its services.</param>
    /// <exception cref="InvalidOperationException">
    ///   A rule or destination names another plugin, or a destination name is
    ///   under another namespace than the plugin's own.
    /// </exception>
    private void TakeLogLevelRuleRegistrations(LocalPluginInfo pluginInfo, IServiceCollection serviceCollection, IReadOnlyCollection<ServiceDescriptor> before)
    {
        var descriptors = serviceCollection
            .Except(before)
            .Where(descriptor => descriptor.ImplementationInstance is LogLevelRuleRegistration or LogDestinationRegistration)
            .ToList();
        var rules = descriptors.Select(descriptor => descriptor.ImplementationInstance).OfType<LogLevelRuleRegistration>().ToList();
        var destinations = descriptors.Select(descriptor => descriptor.ImplementationInstance).OfType<LogDestinationRegistration>().ToList();
        if (rules.FirstOrDefault(registration => registration.PluginType != pluginInfo.PluginType) is { } foreign)
            throw new InvalidOperationException($"It registered the log level rule \"{foreign.Rule.LoggerNamePattern}\" for the plugin type \"{foreign.PluginType.FullName}\", which is not its own.");
        if (destinations.FirstOrDefault(registration => registration.PluginType != pluginInfo.PluginType) is { } foreignDestination)
            throw new InvalidOperationException($"It declared the log destination \"{foreignDestination.Destination.Name}\" for the plugin type \"{foreignDestination.PluginType.FullName}\", which is not its own.");

        var names = rules.Select(registration => registration.Rule.Destination)
            .Concat(destinations.Select(registration => registration.Destination.Name))
            .OfType<string>()
            .Where(name => name is not LogDestination.Default);
        foreach (var name in names)
        {
            if (LogDestination.GetNamespace(name) is { } pluginNamespace && !string.Equals(pluginNamespace, pluginInfo.Namespace, StringComparison.Ordinal))
                throw new InvalidOperationException(pluginInfo.Namespace is null
                    ? $"It uses the log destination \"{name}\" under the namespace \"{pluginNamespace}\", but has no namespace of its own."
                    : $"It uses the log destination \"{name}\" under the namespace \"{pluginNamespace}\", not its own \"{pluginInfo.Namespace}\".");
        }

        foreach (var descriptor in descriptors)
            serviceCollection.Remove(descriptor);
        _logLevelRuleRegistrations.AddRange(rules.Select(registration => (registration.Rule, pluginInfo)));
        _logDestinationRegistrations.AddRange(destinations.Select(registration => (registration.Destination, pluginInfo)));
    }

    /// <summary>
    ///   The log level rules of the active plugins that have not failed, in
    ///   load order.
    /// </summary>
    /// <remarks>
    ///   A registration was taken before the plugin was initialized, which put
    ///   a new info in its place, so it is read through the current one.
    /// </remarks>
    private List<LogLevelRuleInfo> GetPluginLogLevelRules()
        => _logLevelRuleRegistrations
            .Select(registration => (registration.Rule, PluginInfo: _pluginTypes[registration.PluginInfo.LoadOrder]))
            .Where(registration => registration.PluginInfo is { IsActive: true, FailureReason: null })
            .OrderBy(registration => registration.PluginInfo.LoadOrder)
            .Select(registration => new LogLevelRuleInfo
            {
                Rule = registration.Rule,
                Source = LogLevelRuleSource.Plugin,
                Plugin = registration.PluginInfo,
            })
            .ToList();

    /// <summary>
    ///   The log destinations the active plugins that have not failed
    ///   declared, in load order.
    /// </summary>
    private List<LogDestinationInfo> GetPluginLogDestinations()
        => _logDestinationRegistrations
            .Select(registration => (registration.Destination, PluginInfo: _pluginTypes[registration.PluginInfo.LoadOrder]))
            .Where(registration => registration.PluginInfo is { IsActive: true, FailureReason: null })
            .OrderBy(registration => registration.PluginInfo.LoadOrder)
            .Select(registration => new LogDestinationInfo
            {
                Name = registration.Destination.Name,
                Declaration = registration.Destination,
                DeclaredBy = LogLevelRuleSource.Plugin,
                Plugin = registration.PluginInfo,
                IsUsed = false,
                FolderPath = string.Empty,
            })
            .ToList();

    #endregion
}
