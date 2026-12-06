using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Events;
using Shoko.Abstractions.Connectivity;
using Shoko.Abstractions.Connectivity.Enums;
using Shoko.Abstractions.Connectivity.Events;
using Shoko.Abstractions.Connectivity.Services;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry;
using Shoko.Server.Utilities;

namespace Shoko.Server.Services.Connectivity;

public class ConnectivityService : IConnectivityService
{
    /// <summary>
    ///   The name of the HTTP client the probes use.
    /// </summary>
    internal const string HttpClientName = "Connectivity";

    private static readonly List<ConnectivityMonitorDefinition> _defaultDefinitions =
    [
        new() { Name = "CloudFlare", Type = ConnectivityCheckType.Head, Address = "https://1.1.1.1/" },
        new() { Name = "Mozilla", Type = ConnectivityCheckType.Head, Address = "https://detectportal.firefox.com/success.txt" },
    ];

    private readonly ILogger<ConnectivityService> _logger;

    private readonly ConfigurationProvider<ServerSettings> _settingsProvider;

    private readonly Lock _monitorDefinitionsLock = new();

    // Replaced whole, never changed in place, so a check can read it without the lock.
    private IReadOnlyList<ConnectivityMonitorDefinition> _monitorDefinitions;

    private readonly IHttpClientFactory _httpClientFactory;

    private NetworkAvailability _networkAvailability = NetworkAvailability.NoInterfaces;

    private DateTime _lastChangedAt = DateTime.UtcNow;

    // The address changes not yet checked for; one check runs while it is above zero.
    private int _pendingAddressChanges;

    /// <inheritdoc/>
    public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged;

    /// <inheritdoc/>
    public NetworkAvailability NetworkAvailability
    {
        get => _networkAvailability;
        private set
        {
            var hasChanged = _networkAvailability != value;
            if (hasChanged)
            {
                _lastChangedAt = DateTime.UtcNow;
                _networkAvailability = value;
                Task.Run(() => NetworkAvailabilityChanged?.Invoke(null, new(value, _lastChangedAt))).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public DateTime LastChangedAt =>
        _lastChangedAt;

    /// <inheritdoc/>
    public bool IsWanConnectivityCheckEnabled
    {
        get => _settingsProvider.Load().Connectivity.IsWanConnectivityCheckEnabled;
        set
        {
            var settings = _settingsProvider.Load();
            if (settings.Connectivity.IsWanConnectivityCheckEnabled == value)
                return;

            settings.Connectivity.IsWanConnectivityCheckEnabled = value;
            _settingsProvider.Save(settings);
        }
    }

    public ConnectivityService(ILogger<ConnectivityService> logger, IHttpClientFactory httpClientFactory, ConfigurationProvider<ServerSettings> settingsProvider)
    {
        _logger = logger;
        _settingsProvider = settingsProvider;
        _httpClientFactory = httpClientFactory;

        _monitorDefinitions = ReadMonitorDefinitions(_settingsProvider.Load().Connectivity);
        _settingsProvider.Saved += OnSettingsSaved;
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NetworkInformationException)
        {
            _logger.LogWarning(ex, "Cannot watch for network address changes; the network availability is only checked on schedule");
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs eventArgs)
    {
        if (Interlocked.Increment(ref _pendingAddressChanges) != 1)
            return;

        using var __ = DetachedFlow.Suppress();
        _ = Task.Run(CheckAfterAddressChanges);
    }

    private async Task CheckAfterAddressChanges()
    {
        do
        {
            // Let a burst of changes settle, so it makes one check.
            await Task.Delay(TimeSpan.FromSeconds(2));
            Interlocked.Exchange(ref _pendingAddressChanges, 1);
            _logger.LogDebug("The network addresses changed, checking the network availability again");
            await CheckAvailability();
        } while (Interlocked.Decrement(ref _pendingAddressChanges) != 0);
    }

    private static List<ConnectivityMonitorDefinition> ReadMonitorDefinitions(ConnectivitySettings settings)
        => settings.MonitorDefinitions is not null
            ? [.. settings.MonitorDefinitions]
            : [.. _defaultDefinitions];

    private void OnSettingsSaved(object? sender, ConfigurationSavedEventArgs<ServerSettings> eventArgs)
    {
        const string DefinitionsPath = $"{nameof(ServerSettings.Connectivity)}.{nameof(ConnectivitySettings.MonitorDefinitions)}";
        const string SwitchPath = $"{nameof(ServerSettings.Connectivity)}.{nameof(ConnectivitySettings.IsWanConnectivityCheckEnabled)}";
        var definitionsChanged = eventArgs.ChangedPaths.Any(path => IsPathUnder(path, DefinitionsPath));
        var switchChanged = eventArgs.ChangedPaths.Any(path => IsPathUnder(path, SwitchPath));
        if (definitionsChanged)
        {
            lock (_monitorDefinitionsLock)
                _monitorDefinitions = ReadMonitorDefinitions(_settingsProvider.Load().Connectivity);
        }

        // New monitors only matter while they are used.
        if (switchChanged || (definitionsChanged && IsWanConnectivityCheckEnabled))
            _ = Task.Run(CheckAvailability);
    }

    private static bool IsPathUnder(string path, string prefix)
        => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            (path.Length == prefix.Length || path[prefix.Length] is '.' or '[');

    /// <inheritdoc/>
    public IReadOnlyList<IConnectivityMonitor> GetMonitorDefinitions() => _monitorDefinitions;

    /// <inheritdoc/>
    public IConnectivityMonitor AddMonitorDefinition(MonitorDefinitionData data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(data.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(data.Address);

        if (!Uri.TryCreate(data.Address, UriKind.Absolute, out _))
            throw new ArgumentException($"The address '{data.Address}' is not a valid absolute URI.", nameof(data));

        lock (_monitorDefinitionsLock)
        {
            if (_monitorDefinitions.Any(d => string.Equals(d.Name, data.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"A monitor definition with the name '{data.Name}' already exists.", nameof(data));

            var definition = new ConnectivityMonitorDefinition
            {
                Name = data.Name,
                Type = data.Type,
                Address = data.Address,
            };
            SaveDefinitions([.. _monitorDefinitions, definition]);

            return definition;
        }
    }

    /// <inheritdoc/>
    public bool RemoveMonitorDefinition(string name)
    {
        lock (_monitorDefinitionsLock)
        {
            var definitions = _monitorDefinitions.ToList();
            var index = definitions.FindIndex(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return false;

            if (definitions.Count == 1 && IsWanConnectivityCheckEnabled)
                throw new InvalidOperationException("The last connectivity monitor cannot be removed while the WAN connectivity check is on. Turn the check off first.");

            definitions.RemoveAt(index);
            SaveDefinitions(definitions);

            return true;
        }
    }

    /// <inheritdoc/>
    public async Task<NetworkAvailability> CheckAvailability()
    {
        // One span around the probes, so they make one trace rather than one each.
        var span = ShokoTelemetry.StartSpan("connectivity.check");
        Exception? failure = null;
        try
        {
            var localNetwork = GetLANConnectivity();
            if (localNetwork is NetworkAvailability.NoInterfaces)
                return NetworkAvailability = localNetwork;

            var wideNetwork = await GetWANConnectivity();
            return NetworkAvailability = wideNetwork ?? localNetwork;
        }
        catch (Exception ex)
        {
            failure = ex;
            _logger.LogError(ex, "Failed to check network availability");
            return NetworkAvailability;
        }
        finally
        {
            ShokoTelemetry.FinishConnectivityCheck(span, NetworkAvailability.ToString(), failure);
        }
    }

    // Called under the lock. The save event reads them back, and checks the availability again while they are used.
    private void SaveDefinitions(List<ConnectivityMonitorDefinition> definitions)
    {
        _monitorDefinitions = definitions;
        var settings = _settingsProvider.Load();
        settings.Connectivity.MonitorDefinitions = [.. definitions];
        _settingsProvider.Save(settings);
    }

    private NetworkAvailability GetLANConnectivity()
    {
        _logger.LogInformation("Checking LAN Connectivity…");
        // Get all active network interfaces
        var networkInterfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n is { OperationalStatus: OperationalStatus.Up, NetworkInterfaceType: not NetworkInterfaceType.Loopback })
            .ToList();

        if (!networkInterfaces.Any())
            return NetworkAvailability.NoInterfaces;

        foreach (var netInterface in networkInterfaces)
        {
            var properties = netInterface.GetIPProperties();
            var defaultGateway = properties.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault();
            if (defaultGateway == null)
                continue;

            _logger.LogInformation("Found a local gateway to use");
            return NetworkAvailability.LocalOnly;
        }

        _logger.LogInformation("No local gateway was found");
        return NetworkAvailability.NoGateways;
    }

    private async Task<NetworkAvailability?> GetWANConnectivity()
    {
        // Unchecked, a gateway passes the queue's gate without claiming every monitor answered.
        if (!IsWanConnectivityCheckEnabled)
        {
            _logger.LogInformation("Skipped checking WAN Connectivity");
            return NetworkAvailability.PartialInternet;
        }

        IReadOnlyList<ConnectivityMonitorDefinition> definitions = _monitorDefinitions;
        if (definitions.Count == 0)
        {
            _logger.LogWarning("No connectivity monitors are set, so the built-in ones are used. Turn the WAN connectivity check off to skip it");
            definitions = _defaultDefinitions;
        }

        _logger.LogInformation("Checking WAN Connectivity…");

        using var httpClient = _httpClientFactory.CreateClient(HttpClientName);
        var results = new bool[definitions.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, definitions.Count),
            async (i, token) =>
            {
                results[i] = await CheckEndpointAsync(httpClient, definitions[i], token);
            });

        var connectedCount = results.Count(r => r);
        _logger.LogInformation("Successfully connected to {Count}/{Total} internet service endpoints", connectedCount, definitions.Count);

        return connectedCount > 0
            ? connectedCount == definitions.Count
                ? NetworkAvailability.Internet
                : NetworkAvailability.PartialInternet
            : null;
    }

    private async Task<bool> CheckEndpointAsync(HttpClient httpClient, IConnectivityMonitor monitor, CancellationToken token)
    {
        var method = monitor.Type switch
        {
            ConnectivityCheckType.Get => HttpMethod.Get,
            ConnectivityCheckType.Head => HttpMethod.Head,
            _ => HttpMethod.Head,
        };

        _logger.LogTrace("Trying to connect to {Service} ({Address})", monitor.Name, monitor.Address);
        using var request = new HttpRequestMessage(method, new Uri(monitor.Address));
        var sw = Stopwatch.StartNew();
        try
        {
            using var result = await httpClient.SendAsync(request, token);
            sw.Stop();
            if (result.IsSuccessStatusCode)
            {
                _logger.LogTrace("Successfully connected to {Service} in {Time}ms", monitor.Name, sw.ElapsedMilliseconds);
                return true;
            }

            _logger.LogTrace("Received a failed status code from {Service} in {Time}ms: {Code}", monitor.Name, sw.ElapsedMilliseconds, (int)result.StatusCode);
            return false;
        }
        catch
        {
            sw.Stop();
            _logger.LogTrace("Failed to connect to {Service} after {Time}ms", monitor.Name, sw.ElapsedMilliseconds);
            return false;
        }
    }
}
