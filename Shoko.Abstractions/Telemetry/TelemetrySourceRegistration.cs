using System;
using Microsoft.Extensions.DependencyInjection;

namespace Shoko.Abstractions.Telemetry;

/// <summary>
///   A trace and metric source name a plugin registered with
///   <see cref="TelemetrySourceExtensions.AddTelemetrySource{TPlugin}(IServiceCollection, string)"/>,
///   left in the service collection for the server to pick up.
/// </summary>
/// <param name="PluginType">The plugin the source belongs to.</param>
/// <param name="NamePattern">The source and meter name, or a pattern ending in <c>*</c>.</param>
internal sealed record TelemetrySourceRegistration(Type PluginType, string NamePattern);
