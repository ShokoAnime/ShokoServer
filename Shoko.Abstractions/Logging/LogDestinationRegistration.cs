using System;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Logging.Models;

namespace Shoko.Abstractions.Logging;

/// <summary>
///   A log destination a plugin declared with
///   <see cref="LogLevelRuleExtensions.AddLogDestination{TPlugin}(IServiceCollection, string, string?, string?, int?)"/>,
///   left in the service collection for the server to pick up.
/// </summary>
/// <param name="PluginType">The plugin the destination belongs to.</param>
/// <param name="Destination">The destination.</param>
internal sealed record LogDestinationRegistration(Type PluginType, LogDestination Destination);
