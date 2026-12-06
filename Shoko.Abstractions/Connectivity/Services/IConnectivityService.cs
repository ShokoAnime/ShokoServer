using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Shoko.Abstractions.Connectivity.Enums;
using Shoko.Abstractions.Connectivity.Events;

namespace Shoko.Abstractions.Connectivity.Services;

/// <summary>
/// A service used to check or monitor the current network availability.
/// </summary>
public interface IConnectivityService
{
    /// <summary>
    /// Dispatched when the network availability has changed.
    /// </summary>
    event EventHandler<NetworkAvailabilityChangedEventArgs> NetworkAvailabilityChanged;

    /// <summary>
    /// Current network availability.
    /// </summary>
    NetworkAvailability NetworkAvailability { get; }

    /// <summary>
    /// When the last network change was detected.
    /// </summary>
    DateTime LastChangedAt { get; }

    /// <summary>
    /// Whether the WAN availability is checked against the connectivity
    /// monitors. When off, no request is made and a local gateway is reported
    /// as <see cref="NetworkAvailability.PartialInternet"/>, unchecked.
    /// Setting it saves the setting and checks the availability again.
    /// </summary>
    bool IsWanConnectivityCheckEnabled { get; set; }

    /// <summary>
    /// Check for network availability now.
    /// </summary>
    /// <returns>The updated network availability status.</returns>
    Task<NetworkAvailability> CheckAvailability();

    /// <summary>
    /// The current list of connectivity monitors used for WAN checks.
    /// </summary>
    IReadOnlyList<IConnectivityMonitor> GetMonitorDefinitions();

    /// <summary>
    /// Add a new connectivity monitor definition.
    /// </summary>
    /// <param name="data">The monitor definition data.</param>
    /// <returns>The created monitor.</returns>
    IConnectivityMonitor AddMonitorDefinition(MonitorDefinitionData data);

    /// <summary>
    /// Remove a connectivity monitor definition by name.
    /// </summary>
    /// <param name="name">The name of the monitor definition to remove.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when it is the last definition and <see cref="IsWanConnectivityCheckEnabled"/> is on.
    /// </exception>
    /// <returns><c>true</c> if a definition with the given name was found and removed; otherwise <c>false</c>.</returns>
    bool RemoveMonitorDefinition(string name);
}
