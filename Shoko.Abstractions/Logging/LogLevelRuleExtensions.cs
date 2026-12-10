using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Logging.Models;
using Shoko.Abstractions.Plugin;

namespace Shoko.Abstractions.Logging;

/// <summary>
///   Registers the default log level rules and log destinations a plugin
///   brings.
/// </summary>
public static class LogLevelRuleExtensions
{
    /// <summary>
    ///   Registers a default log level rule for loggers your plugin uses, its
    ///   libraries' included. Call it from
    ///   <c>IPluginServiceRegistration.RegisterServices</c>.
    /// </summary>
    /// <remarks>
    ///   The rule applies while the plugin is active, after the core's
    ///   defaults and before the custom rules of the logging settings, which
    ///   replace it when they name the same pattern. It is listed with the
    ///   plugin's name among the rules in effect. See <see cref="LogLevelRule"/> for what
    ///   the levels do.
    /// </remarks>
    /// <typeparam name="TPlugin">The plugin the rule belongs to.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="loggerNamePattern">The pattern of the logger names, such as <c>ModelContextProtocol.*</c>.</param>
    /// <param name="minLevel">The lowest level written, below the targets' levels, or <c>null</c>.</param>
    /// <param name="maxLevel">The highest level dropped, or <c>null</c>.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The pattern is empty, <paramref name="minLevel"/> is not above <paramref name="maxLevel"/>.</exception>
    public static IServiceCollection AddLogLevelRule<TPlugin>(this IServiceCollection services, string loggerNamePattern, LogLevel? minLevel = null, LogLevel? maxLevel = null)
        where TPlugin : class, IPlugin
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(loggerNamePattern);
        if (minLevel is { } min && maxLevel is { } max && min <= max)
            throw new ArgumentException($"The minimum level ({min}) must be above the maximum level ({max}).", nameof(minLevel));

        services.AddSingleton(new LogLevelRuleRegistration(typeof(TPlugin), new() { LoggerNamePattern = loggerNamePattern, MinLevel = minLevel, MaxLevel = maxLevel }));
        return services;
    }

    /// <summary>
    ///   Registers a default log level rule for loggers your plugin uses, its
    ///   libraries' included, writing what it keeps to a log destination.
    ///   Call it from <c>IPluginServiceRegistration.RegisterServices</c>.
    /// </summary>
    /// <remarks>
    ///   As the overload without a destination. The destination is a shared
    ///   one-segment name, a two-segment name under your plugin's own
    ///   namespace, or <see cref="LogDestination.Default"/>. A two-segment name
    ///   under another namespace, or one when your plugin has none, fails the
    ///   plugin as it starts. See <see cref="LogDestination"/> for the names.
    /// </remarks>
    /// <typeparam name="TPlugin">The plugin the rule belongs to.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="loggerNamePattern">The pattern of the logger names, such as <c>ModelContextProtocol.*</c>.</param>
    /// <param name="minLevel">The lowest level written, below the targets' levels, or <c>null</c>.</param>
    /// <param name="maxLevel">The highest level dropped, or <c>null</c>.</param>
    /// <param name="destination">The destination, such as <c>myplugin.requests</c>.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    ///   The pattern is empty, <paramref name="minLevel"/> is not above
    ///   <paramref name="maxLevel"/>, or the destination is not a valid name.
    /// </exception>
    public static IServiceCollection AddLogLevelRule<TPlugin>(this IServiceCollection services, string loggerNamePattern, LogLevel? minLevel, LogLevel? maxLevel, string destination)
        where TPlugin : class, IPlugin
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(loggerNamePattern);
        if (minLevel is { } min && maxLevel is { } max && min <= max)
            throw new ArgumentException($"The minimum level ({min}) must be above the maximum level ({max}).", nameof(minLevel));
        if (destination is not LogDestination.Default && !LogDestination.IsValidName(destination))
            throw new ArgumentException($"\"{destination}\" is not a valid log destination name.", nameof(destination));

        services.AddSingleton(new LogLevelRuleRegistration(
            typeof(TPlugin),
            new() { LoggerNamePattern = loggerNamePattern, MinLevel = minLevel, MaxLevel = maxLevel, Destination = destination }
        ));
        return services;
    }

    /// <summary>
    ///   Declares a log destination your plugin's rules, or an admin's, can
    ///   send messages to, with a name for people and its own retention. Call
    ///   it from <c>IPluginServiceRegistration.RegisterServices</c>.
    /// </summary>
    /// <remarks>
    ///   The declaration applies while the plugin is active. A declaration of
    ///   the same name in the logging settings replaces it. The name is a
    ///   shared one-segment name or a two-segment name under your plugin's own
    ///   namespace; see <see cref="LogDestination"/>.
    /// </remarks>
    /// <typeparam name="TPlugin">The plugin the destination belongs to.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The destination's name, such as <c>myplugin.requests</c>.</param>
    /// <param name="displayName">The name shown to people, or <c>null</c>.</param>
    /// <param name="description">What its log holds, or <c>null</c>.</param>
    /// <param name="retentionDays">How many days its files are kept, or <c>null</c> for the main log's.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The name is not a valid destination name, or the retention is negative.</exception>
    public static IServiceCollection AddLogDestination<TPlugin>(this IServiceCollection services, string name, string? displayName = null, string? description = null, int? retentionDays = null)
        where TPlugin : class, IPlugin
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!LogDestination.IsValidName(name))
            throw new ArgumentException($"\"{name}\" is not a valid log destination name.", nameof(name));
        if (retentionDays is < 0)
            throw new ArgumentException("The retention cannot be negative.", nameof(retentionDays));

        services.AddSingleton(new LogDestinationRegistration(
            typeof(TPlugin),
            new() { Name = name, DisplayName = displayName, Description = description, RetentionDays = retentionDays }
        ));
        return services;
    }
}
