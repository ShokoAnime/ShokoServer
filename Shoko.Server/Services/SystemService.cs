using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;
using NLog.Web;
using Shoko.Abstractions.Actions.Services;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Connectivity.Services;
using Shoko.Abstractions.Connectivity.Suspensions;
using Shoko.Abstractions.Core;
using Shoko.Abstractions.Core.Events;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Filtering.Services;
using Shoko.Abstractions.Logging.Services;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Storage;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video.Services;
using Shoko.Abstractions.Web.Services;
using Shoko.QueueProcessor;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Scheduling;
using Shoko.Server.API;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.Authentication;
using Shoko.Server.API.FileProviders;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.Databases;
using Shoko.Server.Databases.Health;
using Shoko.Server.Databases.Recovery;
using Shoko.Server.Extensions;
using Shoko.Server.Filters;
using Shoko.Server.Hashing;
using Shoko.Server.MediaInfo;
using Shoko.Server.Models;
using Shoko.Server.Plugin;
using Shoko.Server.Plugin.Databases;
using Shoko.Server.Providers.AniDB;
using Shoko.Server.Providers.AniDB.UDP;
using Shoko.Server.Repositories;
using Shoko.Server.Scheduling;
using Shoko.Server.Scheduling.Acquisition.Filters;
using Shoko.Server.Scheduling.Concurrency;
using Shoko.Server.Server;
using Shoko.Server.Services.Airing;
using Shoko.Server.Services.Configuration;
using Shoko.Server.Services.Connectivity;
using Shoko.Server.Services.ErrorHandling;
using Shoko.Server.Services.Mylist;
using Shoko.Server.Settings;
using Shoko.Server.Tasks;
using Shoko.Server.Telemetry;
using Shoko.Server.Utilities;
using Trinet.Core.IO.Ntfs;

using ISettingsProvider = Shoko.Server.Settings.ISettingsProvider;

namespace Shoko.Server.Services;

public class SystemService : ISystemService
{
    private readonly ILogger<SystemService> _logger;

    private readonly PluginManager _pluginManager;

    private readonly PluginPackageManager _packageManager;

    private readonly LogService _logService;

    private readonly ConfigurationService _configurationService;

    private readonly SettingsProvider _settingsProvider;

    private readonly RestartReasonTracker _restartReasons;

    private readonly ILogger<TelemetryRuntime> _telemetryLogger;

    private TelemetryRuntime? _telemetry;

    private IHost? _webHost;

    public SystemService()
    {
        var now = DateTime.UtcNow;
        var args = Environment.GetCommandLineArgs();

        ApplicationPaths.SetHome(args);

        LogService.InitLogger(ApplicationPaths.Instance);
        var loggerFactory = LoggerFactory.Create(o => o.AddNLog());

        // Source numbers must be known before any plugin registers a source.
        MetadataNumberRegistry.Load(ApplicationPaths.Instance.DataPath);

        var unknownLangLogger = loggerFactory.CreateLogger("LanguageExtensions");
        LanguageExtensions.OnUnknownLanguage += lang =>
            unknownLangLogger.LogError("Unrecognized language string '{Language}' from {Caller}; add a mapping to LanguageExtensions.GetTitleLanguage().", lang, DescribeLanguageCaller());

        var regexLogger = loggerFactory.CreateLogger("BoundedRegex");
        BoundedRegex.Tripped += (pattern, input) => regexLogger.LogWarning(
            "The regular expression {Pattern} ran past {Timeout} on {Input}; it matches nothing from now on, until it is set again.",
            pattern,
            RegexUtility.MatchTimeout,
            input.Length > 200 ? input[..200] + "…" : input
        );

        Version = PluginManager.GetVersionInformation();

        _logger = loggerFactory.CreateLogger<SystemService>();
        _telemetryLogger = loggerFactory.CreateLogger<TelemetryRuntime>();
        _pluginManager = new(loggerFactory.CreateLogger<PluginManager>(), this, ApplicationPaths.Instance);
        _configurationService = new(loggerFactory, ApplicationPaths.Instance, _pluginManager);
        _settingsProvider = new(loggerFactory.CreateLogger<SettingsProvider>(), this, _configurationService.CreateProvider<ServerSettings>());
        _packageManager = new(
            _configurationService.CreateProvider<ServerSettings>(),
            loggerFactory.CreateLogger<PluginPackageManager>(),
            CoreHttpClientFactory.Instance,
            _pluginManager,
            ApplicationPaths.Instance,
            () => _webHost?.Services.GetRequiredService<IQueueScheduler>()
                ?? throw new InvalidOperationException("The queue scheduler is not available before the web host is built.")
        );
        _restartReasons = new(loggerFactory.CreateLogger<RestartReasonTracker>(), _configurationService, _pluginManager) { Sender = this };
        _pluginManager.StateChanged += (_, _) => _restartReasons.RefreshPluginState();
        _logService = new(loggerFactory.CreateLogger<LogService>(), ApplicationPaths.Instance, _settingsProvider);
        _databaseBlockingTasks.Add(_startupTaskSource.Task);

        CanShutdown = args.Contains("--shutdown-enabled");
        CanRestart = args.Contains("--restart-enabled");
        BootstrappedAt = now;

        // Set the singleton instance for the settings provider.
        ISettingsProvider.Instance = _settingsProvider;
    }

    #region General

    /// <inheritdoc/>
    public DateTime BootstrappedAt { get; private set; }

    /// <inheritdoc/>
    public TimeSpan Uptime => DateTime.UtcNow - BootstrappedAt;

    /// <inheritdoc/>
    public TimeSpan? StartupTime => StartedAt.HasValue ? StartedAt.Value - BootstrappedAt : null;

    /// <inheritdoc/>
    public VersionInformation Version { get; }

    /// <inheritdoc/>
    public string? MediaInfoVersion { get; private set; }

    /// <inheritdoc/>
    public string? RHashVersion { get; private set; }

    #endregion

    #region Startup

    /// <summary>
    ///   Completes once the server has started, or faults with the
    ///   <see cref="StartupFailedException"/>. Kept after it completes, so
    ///   <see cref="WaitForStartupAsync"/> tells a later caller how it ended.
    /// </summary>
    private readonly TaskCompletionSource _startupTaskSource = new();

    public event EventHandler<StartupFailedEventArgs>? StartupFailed;

    public event EventHandler<StartupMessageChangedEventArgs>? StartupMessageChanged;

    public event EventHandler<ServerAboutToStartEventArgs>? AboutToStart;

    public event EventHandler? Started;

    /// <inheritdoc/>
    public bool IsStarted { get => StartedAt.HasValue; }

    /// <inheritdoc/>
    public DateTime? StartedAt { get; private set; }

    private readonly List<StartupMessageEntry> _startupMessages = [];

    /// <inheritdoc/>
    public IReadOnlyList<StartupMessageEntry> StartupMessages
    {
        get
        {
            lock (_startupMessages)
                return [.. _startupMessages];
        }
    }

    /// <summary>
    ///   How long the startup messages are kept after the server has
    ///   started, so one who connected late still gets the last of them.
    /// </summary>
    internal static readonly TimeSpan StartupMessagesKeptFor = TimeSpan.FromSeconds(10);

    /// <summary>
    ///   Clears the startup messages once <see cref="StartupMessagesKeptFor"/>
    ///   has passed.
    /// </summary>
    private void ClearStartupMessagesLater()
    {
        using (DetachedFlow.Suppress())
        {
            _ = Task.Delay(StartupMessagesKeptFor, _shutdownTokenSource.Token).ContinueWith(_ =>
            {
                lock (_startupMessages)
                    _startupMessages.Clear();
            }, TaskScheduler.Default);
        }
    }

    /// <inheritdoc/>
    public string? StartupMessage
    {
        get;
        internal set
        {
            // We only allow setting it during startup.
            if (field is null && StartedAt.HasValue)
                return;

            var changed = !string.Equals(field, value);
            field = value;
            if (value is { Length: > 0 } && changed)
            {
                // Kept in order here, as the event below may reach its handlers out of order.
                var entry = new StartupMessageEntry { Message = value, Time = DateTime.UtcNow };
                lock (_startupMessages)
                    _startupMessages.Add(entry);

                _logger.LogInformation("Starting Server: {Message}", value);
                Task.Run(() => StartupMessageChanged?.Invoke(this, new()
                {
                    Entry = entry
                }), CancellationToken.None);
            }
        }
    } = string.Empty;

    /// <inheritdoc/>
    public StartupFailedException? StartupFailedException
    {
        get;
        private set
        {
            if (value is null || field is not null) return;
            lock (_logger)
            {
                if (field is not null) return;
                field = value;
                InSetupMode = false;
                // Always allow shutdown if we failed to start.
                CanShutdown = true;
            }

            Task.Run(() => StartupFailed?.Invoke(this, new(value)), CancellationToken.None);

            _logger.LogError(value, "Failed to Start Server: {Message}", value.Message);
            if (SetupToken.IsRequired)
                _logger.LogInformation("Failure mode requires the setup token as the API key.");
            _startupTaskSource.TrySetException(value);

            // The queue's hosted services are already up by the time most startup failures happen, and
            // nothing in this process will ever be able to serve a job now, so stop dispatching for good.
            try
            {
                _webHost?.Services.GetService<IQueueScheduler>()?.Halt("the server failed to start").GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to halt the queue after the failed startup");
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IHost?> StartAsync()
    {
        Activity? startupSpan = null;
        try
        {
            var settings = _settingsProvider.GetSettings();

            LogService.ApplyLoggingSettings(settings.Logging);

            // Set the setup mode flag before proceeding.
            InSetupMode = settings.FirstRun;
            SetupToken = new(settings.Web.SetupToken);
            if (InSetupMode && SetupToken.IsRequired)
                _logger.LogInformation("Setup mode requires the setup token as the API key.");

            // Set default culture.
            var culture = CultureInfo.GetCultureInfo(settings.Culture);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;

            // Files extracted from a downloaded zip carry Windows' "blocked" mark, which makes Explorer ask before starting
            // the server's executables. .NET loads marked libraries all the same.
            UnblockFiles();

            // Start the OpenTelemetry runtime, if it is turned on.
            _telemetry = TelemetryRuntime.Start(settings.Telemetry, Version.Version.ToSemanticVersioningString(Version.Channel), _telemetryLogger, _pluginManager);
            LogService.ConnectOtlpExport(_telemetry?.LoggerFactory);
            startupSpan = ShokoTelemetry.Source.StartActivity("shoko.server.startup");

            // Raise the thread pool's minimum thread count so bursts of concurrent
            // work don't stall behind the runtime's gradual hill-climbing thread
            // injection. 0 leaves the runtime default untouched; negative values
            // are a multiplier against the CPU count, offset by one (e.g. -1 =>
            // CPU count x 2, -2 => CPU count x 3).
            if (settings.ThreadPoolMinThreads is not 0)
            {
                var minThreads = settings.ThreadPoolMinThreads > 0
                    ? settings.ThreadPoolMinThreads
                    : Environment.ProcessorCount * (Math.Abs(settings.ThreadPoolMinThreads) + 1);
                if (ThreadPool.SetMinThreads(minThreads, minThreads))
                    _logger.LogInformation("Thread pool minimum threads set to {MinThreads}.", minThreads);
                else
                    _logger.LogWarning("Failed to set thread pool minimum threads to {MinThreads}; leaving runtime default in place.", minThreads);
            }

            // Set default options for MessagePack.
            MessagePackSerializer.DefaultOptions = MessagePackSerializer.DefaultOptions.WithAllowAssemblyVersionMismatch(true)
                .WithCompression(MessagePackCompression.Lz4BlockArray);
            MessagePackSerializer.Typeless.DefaultOptions = MessagePackSerializer.Typeless.DefaultOptions.WithAllowAssemblyVersionMismatch(true)
                .WithCompression(MessagePackCompression.Lz4BlockArray);

            MediaInfoVersion = MediaInfoUtility.GetVersion();
            RHashVersion = CoreHashProvider.GetRhashVersion();

            // Log some basic information about the server before we start.
            _logger.LogInformation("Shoko Server: {Version}", Version);
            _logger.LogInformation("Operating System: {OSInfo}", RuntimeInformation.OSDescription);
            _logger.LogInformation("MediaInfo: {Version}", MediaInfoVersion ?? "Program NOT found");
            _logger.LogInformation("RHash: {Version}", RHashVersion ?? "Library NOT found");

            StartupMessage = "Starting Log Service.";

            _logService.StartMaintenance();

            StartupMessage = "Log Service initialized.";

            // Upgrade the plugins before the scan, so the upgrades load in this start. Seeding only adds
            // the default repositories never added before, and never reaches for the network.
            try
            {
                _packageManager.SeedDefaultPackageRepositories();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to add the default plugin repositories");
            }

            await _packageManager.UpgradePluginsBeforeStart(message => StartupMessage = message, PluginPackageManager.StartupUpgradeBudget);

            StartupMessage = "Scanning for Plugins...";

            _pluginManager.ScanForPlugins();

            StartupMessage = "Scan for plugins completed.";

            StartupMessage = "Initializing Web Host & Services.";

            _webHost = InitWebHost(settings);

            // The host is stopped on a thread of its own once it is told to stop; see StopHost.
            _webHost.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
                .Register(() => RunOnOwnThread("Shoko host stop", StopHost));

            // The pools and job types held by hand stay held across restarts.
            var queueScheduler = _webHost.Services.GetRequiredService<IQueueScheduler>();
            _webHost.Services.GetRequiredService<QueueHolds>().Set(settings.Queue.HeldPools, settings.Queue.HeldJobTypes);
            queueScheduler.HoldsChanged += (_, _) =>
            {
                var saved = _settingsProvider.GetSettings(copy: true);
                // The pools held while the database is read-only are not the admin's.
                var heldForDatabase = _webHost.Services.GetRequiredService<DatabaseHealthMonitor>().HeldPools;
                saved.Queue.HeldPools = [.. queueScheduler.HeldPools.Where(pool => !heldForDatabase.Contains(pool)).Order(StringComparer.OrdinalIgnoreCase)];
                saved.Queue.HeldJobTypes = [.. queueScheduler.HeldJobTypes.Order(StringComparer.Ordinal)];
                _settingsProvider.SaveSettings(saved);
            };

#pragma warning disable CS0618 // Type or member is obsolete
            ISystemService.StaticServices = _webHost.Services;
#pragma warning restore CS0618 // Type or member is obsolete

            StartupMessage = "Web Host & Services initialized.";

            StartupMessage = "Initializing Plugins.";

            // Init. plugins before starting the IHostedService services. A failure here or in the steps
            // below is recorded, not thrown: throwing would skip the web host and restart-loop a container
            // silently, where the Web UI can say which plugin failed and disable, replace or uninstall it.
            try
            {
                _pluginManager.InitPlugins();
            }
            catch (Exception ex)
            {
                (StartupMessage, StartupFailedException) = DescribePluginStartupFailure(ex);
                _logger.LogError(ex, "The plugins failed to initialize; the server will not continue starting");
            }

            // Only now is a plugin active, so only now can a plugin's state differ from what loads next.
            _restartReasons.StartTrackingPluginState();

            // The web UIs are known now, and no route is built until the web host starts.
            try
            {
                SettleServedApis();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not settle the core APIs to serve; serving them as saved.");
                ServedApis.Instance.Settle(ServedApis.FromSettings(_settingsProvider.GetSettings().Web));
            }

            // The plugins that failed while being loaded, registered or initialized.
            RecordFailedPlugins();

            if (StartupFailedException is null)
                StartupMessage = "Plugins initialized.";

            // Before the database, so plugins set up first. The plugins that did not fail are still set
            // up, as their hosted services and middleware start with the web host either way.
            try
            {
                _pluginManager.StartPlugins(_webHost.Services, message =>
                {
                    if (StartupFailedException is null)
                        StartupMessage = message;
                });
            }
            catch (Exception ex)
            {
                if (StartupFailedException is null)
                    (StartupMessage, StartupFailedException) = _pluginManager.GetFailedPlugins() is { Count: > 0 } failedPlugins
                        ? DescribeFailedPlugins(failedPlugins)
                        : DescribePluginStartupFailure(ex);
                _logger.LogError(ex, "The plugins failed to start; the server will not continue starting");
            }

            // A failed start keeps its message, so the Web UI can show what stopped it.
            if (StartupFailedException is null)
                StartupMessage = "Starting Web Hosts.";

            // The startup span stays open but stops being the current one, or what the hosted services
            // start here, and the requests they go on to serve, would count as part of the startup.
            Activity.Current = null;

            // Start the web server and all IHostedService services.
            await _webHost.StartAsync(CancellationToken.None);

            // The plugins that failed while the web host took their middleware.
            RecordFailedPlugins();

            if (StartupFailedException is null)
                StartupMessage = "Web Host started.";

            if (settings.DumpSettingsOnStart)
                _settingsProvider.DebugSettingsToLog();

            // From an empty context, as the loop runs for the life of the server.
            using (DetachedFlow.Suppress())
                _ = Task.Factory.StartNew(DatabaseUnblockLoop, TaskCreationOptions.LongRunning);

            if (StartupFailedException is not null)
            {
                _logger.LogError("The server is reachable but will not finish starting. {Message}", StartupFailedException.Message);
                return _webHost;
            }

            // Checked once now, as the scheduled check only starts with the server and until
            // then network jobs wait and the first-run AniDB login test fails.
            _ = Task.Run(_webHost.Services.GetRequiredService<IConnectivityService>().CheckAvailability, CancellationToken.None);

            if (InSetupMode)
            {
                _logger.LogWarning("The server is in Setup Mode and is NOT STARTED. It needs to be configured via the Web UI or the server-settings.json before use!");

                _ = Task.Run(() => SetupRequired?.Invoke(this, EventArgs.Empty), CancellationToken.None);
            }
            else
            {
                using (DetachedFlow.Suppress())
                    _ = Task.Factory.StartNew(LateStart, TaskCreationOptions.LongRunning);
            }

            return _webHost;
        }
        catch (Exception ex)
        {
            // No web server is left to say which plugin did this, so a plugin it can be traced to
            // is written down: the next start leaves it out and comes up saying why.
            if (_pluginManager.FindPluginBehind(ex) is { } pluginInfo)
                _pluginManager.RememberFailureForNextStart(pluginInfo, "starting the web host", ex);

            StartupMessage = "Failed to start. Check your logs for more information.";
            StartupFailedException = new(innerException: ex);
            return null;
        }
        finally
        {
            startupSpan?.Dispose();

            // Every way out closes registration, including those that never reach the plugin setup.
            PluginManager.CloseMetadataRegistration(_logger);
        }
    }

    public Task WaitForStartupAsync()
         => _startupTaskSource.Task;

    /// <summary>
    ///   Removes the "downloaded from the internet" mark (the
    ///   <c>Zone.Identifier</c> stream) from the server's executables on
    ///   Windows, so starting them from Explorer, a shortcut or the tray app's
    ///   autostart does not ask first. The runtime loads marked libraries
    ///   anyway, so those are left alone, and the executables it cannot
    ///   unblock, such as an install under Program Files without write access,
    ///   are only logged.
    /// </summary>
    private void UnblockFiles()
    {
        if (!PlatformUtility.IsWindows)
            return;

        var stillBlocked = 0;
        Exception? firstFailure = null;
        string? firstFile = null;
        foreach (var file in Directory.EnumerateFiles(ApplicationPaths.Instance.ApplicationPath, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (!FileSystem.AlternateDataStreamExists(file, "Zone.Identifier"))
                    continue;

                FileSystem.DeleteAlternateDataStream(file, "Zone.Identifier");
                if (!FileSystem.AlternateDataStreamExists(file, "Zone.Identifier"))
                    continue;
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }

            firstFile ??= file;
            stillBlocked++;
        }

        if (stillBlocked is 0)
            return;

        _logger.LogDebug(
            firstFailure,
            "{Count} executables in {Path} are marked as downloaded from the internet and could not be unblocked, e.g. {File}. The server runs anyway; to clear the mark, run this in a PowerShell started as administrator: Get-ChildItem -LiteralPath '{CommandPath}' -Recurse | Unblock-File",
            stillBlocked,
            ApplicationPaths.Instance.ApplicationPath,
            firstFile,
            ApplicationPaths.Instance.ApplicationPath
        );
    }

    /// <summary>
    ///   Fails the start for the plugins that failed so far, unless it already failed.
    /// </summary>
    private void RecordFailedPlugins()
    {
        if (_pluginManager.GetFailedPlugins() is not { Count: > 0 } failedPlugins)
            return;

        if (StartupFailedException is not null)
            return;

        (StartupMessage, StartupFailedException) = DescribeFailedPlugins(failedPlugins);
    }

    /// <summary>
    ///   Words a failed start for the plugins that failed, naming each. The
    ///   reasons are left to the log and to each plugin's own
    ///   <see cref="LocalPluginInfo.FailureReason"/>.
    /// </summary>
    /// <param name="failedPlugins">The plugins that failed. At least one.</param>
    /// <returns>The start-up message and the exception to fail the start with.</returns>
    internal static (string Message, StartupFailedException Exception) DescribeFailedPlugins(IReadOnlyList<LocalPluginInfo> failedPlugins)
    {
        var names = string.Join(", ", failedPlugins.Select(pluginInfo => $"\"{pluginInfo.Name}\" ({pluginInfo.Version.Version})"));
        var message = failedPlugins.Count is 1
            ? $"Failed to start because plugin {names} failed. See the plugin for the reason."
            : $"Failed to start because {failedPlugins.Count} plugins failed: {names}. See each plugin for the reason.";
        return (message, new(message));
    }

    /// <summary>
    /// What to tell the user when the plugins fail to start or their databases fail to migrate: a
    /// failed plugin database migration says which plugin, context and migration failed and how to
    /// recover, anything else points at the logs.
    /// </summary>
    /// <param name="exception">What the plugins threw.</param>
    /// <returns>The start-up message and the exception to record.</returns>
    internal static (string Message, StartupFailedException Exception) DescribePluginStartupFailure(Exception exception)
        => exception is PluginDatabaseMigrationException migrationException
            ? ($"Failed to start. {migrationException.Message}", new(migrationException.Message, migrationException))
            : ("Failed to start. Check your logs for more information.", new(innerException: exception));

    #region Startup | Services

    private IHost InitWebHost(IServerSettings settings)
        => new HostBuilder()
            .ConfigureWebHost(webHostBuilder =>
                webHostBuilder
                    .UseKestrel(options => options.ListenAnyIP(settings.Web.Port))
                    .ConfigureApp()
                    .ConfigureServiceProvider()
                    .UseStartup(_ => new Startup(this, _logService, _configurationService, _settingsProvider, _pluginManager, _packageManager))
                    .ConfigureLogging(logging =>
                    {
                        logging.ClearProviders();
                        logging.SetMinimumLevel(LogLevel.Trace);
                    })
                    .UseNLog()
                    .UseSentryConfig(_settingsProvider)
            )
            .Build();

    private class Startup(
        SystemService systemService,
        ILogService logService,
        IConfigurationService configurationService,
        ISettingsProvider settingsProvider,
        IPluginManager pluginManager,
        PluginPackageManager packageManager
    )
    {
        public void ConfigureServices(IServiceCollection services)
        {
            // A background service that throws, a plugin's waiting on a start that failed among them,
            // is logged and leaves the server running, so failure mode keeps its web host up.
            services.Configure<HostOptions>(options => options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
            services.AddSingleton(systemService);
            services.AddSingleton<ISystemService>(systemService);
            services.AddSingleton(logService);
            services.AddSingleton(configurationService);
            services.AddSingleton(settingsProvider);
            services.AddSingleton(pluginManager);
            services.AddSingleton(ApplicationPaths.Instance);
            services.AddSingleton(typeof(PluginPaths<>));
            // Concrete and forwarded, so the reporters and the service share one instance.
            services.AddSingleton<SuspensionService>();
            services.AddSingleton<ISuspensionService>(provider => provider.GetRequiredService<SuspensionService>());
            services.AddSingleton(typeof(ISuspensionReporter<>), typeof(SuspensionReporter<>));
            services.AddSingleton<PluginDatabaseServer>();
            services.AddSingleton<PluginDatabaseGate>();
            services.AddSingleton<PluginDatabaseMigrator>();

            services.AddSingleton(packageManager);
            services.AddSingleton<IPluginPackageManager>(packageManager);
            services.AddSingleton<IPluginDependencyResolver, PluginDependencyResolver>();
            services.AddSingleton<FileSystemService>();
            services.AddSingleton<IFileSystem>(sp => sp.GetRequiredService<FileSystemService>());
            services.AddSingleton<FileWatcherService>();
            services.AddSingleton<IFilteringEngine, FilteringEngine>();
            services.AddSingleton<IMetadataFilteringService, MetadataFilteringService>();
            services.AddSingleton<IFilterPresetManager, FilterPresetManager>();
            services.AddSingleton<IFuzzySearchService, FuzzySearchService>();
            services.AddSingleton<ActionUiDefinitionBuilder>();
            services.AddSingleton<ActionService>();
            services.AddSingleton<IActionService>(sp => sp.GetRequiredService<ActionService>());
            // Every recurring job of the core runs as a scheduled action, whose
            // triggers the admin sets.
            services.AddSingleton<ScheduledActionRegistry>();
            services.AddSingleton<IScheduledActionSource>(sp => sp.GetRequiredService<ScheduledActionRegistry>());
            services.AddSingleton<ScheduledActionService>();
            services.AddSingleton<IScheduledActionService>(sp => sp.GetRequiredService<ScheduledActionService>());
            services.AddSingleton<IScheduledActionRunReporter>(sp => sp.GetRequiredService<ScheduledActionService>());
            services.AddHostedService(sp => sp.GetRequiredService<ScheduledActionService>());
            services.AddSingleton<AnimeSeriesService>();
            services.AddSingleton<AnimeGroupService>();
            services.AddSingleton<ShokoGroupManager>();
            services.AddSingleton<IShokoGroupManager>(sp => sp.GetRequiredService<ShokoGroupManager>());
            services.AddSingleton<IWebThemeService, WebThemeService>();
            services.AddSingleton<ISystemUpdateService, SystemUpdateService>();
            services.AddSingleton<ReleaseManifestReader>();
            services.AddSingleton<CoreWebUIProvider>();
            services.AddSingleton<WebUIService>();
            services.AddSingleton<IWebUIService>(sp => sp.GetRequiredService<WebUIService>());
            services.AddSingleton<IThirdPartyNoticeService, ThirdPartyNoticeService>();
            services.AddSingleton<MetadataProviderManager>();
            services.AddSingleton<IMetadataProviderManager>(sp => sp.GetRequiredService<MetadataProviderManager>());
            services.AddSingleton<MetadataProviderScheduler>();
            services.AddSingleton<MetadataEntityRefreshScheduler>();
            services.AddSingleton<MetadataCollectionRefreshScheduler>();
            services.AddSingleton<MetadataImageContributorManager>();
            services.AddSingleton<IMetadataImageContributorManager>(sp => sp.GetRequiredService<MetadataImageContributorManager>());
            services.AddSingleton<MetadataImageContributorScheduler>();
            services.AddHostedService<VideoImageContributorListener>();
            services.AddSingleton<IMetadataRefreshService, MetadataRefreshService>();
            services.AddSingleton<MetadataPurgeService>();
            services.AddSingleton<IMetadataPurgeService>(provider => provider.GetRequiredService<MetadataPurgeService>());
            services.AddSingleton<IMetadataCrossReferenceTransferService, MetadataCrossReferenceTransferService>();
            services.AddSingleton<MetadataImageReconciler>();
            services.AddSingleton<IMetadataRefreshState, MetadataRefreshState>();
            services.AddSingleton<MetadataEntryLocks>();
            services.AddSingleton<IMetadataService, MetadataService>();
            services.AddSingleton<MetadataLinkChangeTracker>();
            services.AddSingleton<MetadataUpdateBatch>();
            services.AddSingleton<MetadataCrossReferenceStore>();
            services.AddSingleton<IMetadataCrossReferenceStore>(provider => provider.GetRequiredService<MetadataCrossReferenceStore>());
            services.AddSingleton<MetadataTextStore>();
            services.AddSingleton<AnidbTitleSearch>();
            services.AddSingleton<IMetadataTextManager>(provider =>
            {
                // The models and repositories reach the manager through
                // TextAccess, so it is put there as soon as it is built.
                var manager = ActivatorUtilities.CreateInstance<MetadataTextManager>(provider);
                TextAccess.Use(manager);
                return manager;
            });
            services.AddSingleton<MetadataPeopleStore>();
            services.AddSingleton<IMetadataPeopleStore>(provider => provider.GetRequiredService<MetadataPeopleStore>());
            services.AddSingleton<MetadataTagStore>();
            services.AddSingleton<IMetadataTagStore>(provider => provider.GetRequiredService<MetadataTagStore>());
            services.AddSingleton<MetadataStudioStore>();
            services.AddSingleton<IMetadataStudioStore>(provider => provider.GetRequiredService<MetadataStudioStore>());
            services.AddSingleton<IMetadataRelationStore, MetadataRelationStore>();
            services.AddSingleton<IMetadataSuggestionStore, MetadataSuggestionStore>();
            services.AddSingleton<MetadataEntityCleanup>();
            services.AddSingleton<MetadataSeriesStore>();
            services.AddSingleton<IMetadataSeriesStore>(provider => provider.GetRequiredService<MetadataSeriesStore>());
            services.AddSingleton<MetadataMovieStore>();
            services.AddSingleton<IMetadataMovieStore>(provider => provider.GetRequiredService<MetadataMovieStore>());
            services.AddSingleton<MetadataCollectionStore>();
            services.AddSingleton<IMetadataCollectionStore>(provider => provider.GetRequiredService<MetadataCollectionStore>());
            services.AddSingleton<MetadataLinkingService>();
            services.AddSingleton<IMetadataLinkingService>(provider => provider.GetRequiredService<MetadataLinkingService>());
            services.AddSingleton<IOrderingRowState, OrderingRowState>();
            services.AddSingleton<MetadataOrderingService>();
            services.AddSingleton<IMetadataOrderingService>(provider => provider.GetRequiredService<MetadataOrderingService>());
            services.AddSingleton<IMetadataOrderingTransferService, MetadataOrderingTransferService>();
            services.AddSingleton<IMetadataMatchingEngine, MetadataMatchingEngine>();
            services.AddSingleton<IVideoService, VideoService>();
            services.AddSingleton<IVideoReleaseService, VideoReleaseService>();
            services.AddSingleton<ReleaseCrossReferenceValidators>();
            services.AddSingleton<IVideoStreamPipelineService, VideoStreamPipelineService>();
            services.AddSingleton<VideoStreamSessionManager>();
            // Sweeps idle sessions on its own clock, so a paused or busy queue never leaves them open.
            services.AddHostedService<VideoStreamSessionSweeper>();
            services.AddSingleton<VideoReleaseGroupingService>();
            services.AddSingleton<ReleaseComparisonService>();
            services.AddSingleton<ReleaseAutoManagementService>();
            services.AddSingleton<IReleaseManagementService, ReleaseManagementService>();
            services.AddSingleton<IVideoHashingService, VideoHashingService>();
            services.AddSingleton<VideoRelocationService>();
            services.AddSingleton<IVideoRelocationService>(sp => sp.GetRequiredService<VideoRelocationService>());
            services.AddSingleton<IRelocationPresetManager>(sp => sp.GetRequiredService<VideoRelocationService>());
            services.AddTransient<RelocationPresetMigrationService>();
            services.AddSingleton(typeof(ConfigurationProvider<>));
            services.AddSingleton<AuthenticationThrottleService>();
            services.AddSingleton<IAuthenticationThrottleService>(sp => sp.GetRequiredService<AuthenticationThrottleService>());
            services.AddSingleton<IUserService, UserService>();
            // Who the current request, hub call or queued job runs for.
            services.AddSingleton<ActorContext>();
            services.AddSingleton<IActorContext>(sp => sp.GetRequiredService<ActorContext>());
            // lets a service in a dependency cycle take a Lazy<T> rather than
            // injecting IServiceProvider and resolving by hand on first use
            services.AddTransient(typeof(Lazy<>), typeof(LazyResolver<>));
            services.AddSingleton<IUserDataService, UserDataService>();
            // Registered concretely and forwarded, so the image manager and its
            // file store resolve to one instance.
            services.AddSingleton<ImageManager>();
            services.AddSingleton<IImageManager>(provider => provider.GetRequiredService<ImageManager>());
            services.AddSingleton<IImageFileStore>(provider => provider.GetRequiredService<ImageManager>());
            // Registered concretely as well, and forwarded, so the two resolve to one
            // instance. The sweep watchdog threshold needs the concrete type for the
            // internal GetSweepBudget(), and a cast off the interface would only fail
            // at runtime.
            services.AddSingleton<AiringScheduleService>();
            services.AddSingleton<IAiringScheduleService>(provider => provider.GetRequiredService<AiringScheduleService>());
            services.AddHostedService(provider => provider.GetRequiredService<AiringScheduleService>());
            // Minute-level precision, so it runs on its own clock rather than
            // through the queue, where it would wait behind every other job.
            services.AddHostedService<EpisodeAiringNotificationService>();
            services.AddSingleton<IConnectivityService, ConnectivityService>();
            services.AddScoped<AnimeGroupCreator>();

            services.AddRepositories();
            services.AddSingleton(DatabaseHealth.Instance);
            services.AddSingleton<DatabaseHealthMonitor>();
            services.AddHostedService(provider => provider.GetRequiredService<DatabaseHealthMonitor>());
            services.AddSentryConfig(settingsProvider);
            // Wire the new queue processor
            var queueSettings = ISettingsProvider.Instance.GetSettings().Queue;
            services.AddQueueProcessor(opts =>
            {
                opts.Provider = queueSettings.Provider;
                opts.ConnectionString = GetQueueConnectionString(queueSettings);
                opts.MaxTotalWorkers = queueSettings.GetEffectiveMaxTotalWorkers();
                opts.DefaultPoolMaxWorkers = queueSettings.GetEffectiveDefaultPoolMaxWorkers();
                opts.FlushIntervalMs = queueSettings.FlushIntervalMs;
                opts.MaxFlushBatch = queueSettings.MaxFlushBatch;
                opts.LimitedConcurrencyOverrides = queueSettings.LimitedConcurrencyOverrides;
            }, typeof(SystemService).Assembly);

            // Carries the actor across the queue, by user and device.
            services.AddSingleton<IJobActorAccessor, JobActorAccessor>();

            // Register acquisition filters
            services.AddSingleton<IAcquisitionFilter, AniDBUdpRateLimitedAcquisitionFilter>();
            services.AddSingleton<IAcquisitionFilter, AniDBHttpRateLimitedAcquisitionFilter>();
            services.AddSingleton<IAcquisitionFilter, AniDBMylistExportAcquisitionFilter>();
            services.AddSingleton<IAcquisitionFilter, DatabaseRequiredAcquisitionFilter>();
            services.AddSingleton<IAcquisitionFilter, NetworkRequiredAcquisitionFilter>();
            services.AddSingleton<IAcquisitionFilter, SuspensionAcquisitionFilter>();

            // Each provider's job types follow the limit it declared.
            services.AddSingleton<IJobConcurrencyProvider, MetadataProviderJobConcurrency>();
            services.AddSingleton<IJobConcurrencyProvider, MetadataImageContributorJobConcurrency>();
            services.AddSingleton<IJobConcurrencyProvider, ReleaseProviderJobConcurrency>();
            services.AddSingleton<IJobConcurrencyProvider, AiringScheduleProviderJobConcurrency>();

            // Names the clients whose expired handlers are still referenced and so never disposed.
            services.AddHostedService<ExpiredHttpHandlerMonitor>();
            services.AddHttpClient(CoreHttpClientFactory.DefaultClientName, CoreHttpClientFactory.ConfigureDefaultClient)
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                .UseSocketsHttpHandler((handler, _) => CoreHttpClientFactory.ConfigureDefaultHandler(handler));
            services.AddHttpClient(ConnectivityService.HttpClientName, client =>
                {
                    CoreHttpClientFactory.ConfigureDefaultClient(client);
                    client.Timeout = TimeSpan.FromSeconds(5);
                })
                .UseSocketsHttpHandler((handler, _) => CoreHttpClientFactory.ConfigureDefaultHandler(handler));
            services.AddAniDB();
            services.AddSingleton<AnidbService>();
            services.AddSingleton<AnidbAnimeCatalog>();
            services.AddSingleton<AnidbStartSeasonOverrides>();
            services.AddSingleton<SeasonAnimeBuilder>();
            services.AddSingleton<MetadataMerger>();
            services.AddSingleton<IAiringCalendarService, AiringCalendarService>();
            services.AddSingleton<IAnidbService>(sp => sp.GetRequiredService<AnidbService>());
            services.AddSingleton<IAnidbAvdumpService>(sp => sp.GetRequiredService<AnidbService>());
            services.AddSingleton<AnidbNotifyService>();
            services.AddSingleton<IAnidbNotifyService>(sp => sp.GetRequiredService<AnidbNotifyService>());
            services.AddSingleton<MylistCache>();
            services.AddSingleton<MylistGenericsCache>();
            services.AddSingleton<IMylistService, MylistService>();
            services.AddSingleton<SupplementaryMetadataScheduler>();
            services.AddSingleton<AnimeMetadataOrchestrator>();

            services.AddUserConfiguration<CorePlugin>(UserConfigurationService.WebUIConfigurationID, options => options.Name = "Web UI");
            services.AddSingleton<UserConfigurationService>();
            services.AddSingleton<IUserConfigurationService>(provider => provider.GetRequiredService<UserConfigurationService>());
            services.AddHostedService(provider => provider.GetRequiredService<UserConfigurationService>());

            // Registering the plugins' services is a host step and not on the interface, so it is
            // reached through the implementation that does it.
            if (pluginManager is PluginManager manager)
                manager.RegisterPlugins(services);

            services.AddAPI(pluginManager);
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseAPI(pluginManager);
            var lifetime = app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Register(systemService.OnShutdown);
        }

        private static string GetQueueConnectionString(QueueProcessorSettings q)
        {
            if (q.Provider != DatabaseProvider.SQLite)
                return q.ConnectionString;

            if (string.IsNullOrEmpty(q.SQLiteFilePath) && string.IsNullOrEmpty(q.ConnectionString))
                throw new ArgumentException("SQLiteFilePath or ConnectionString must be set when using SQLite.");

            var connectionString = string.Empty;
            if (!string.IsNullOrEmpty(q.SQLiteFilePath))
            {
                var filePath = Path.IsPathRooted(q.SQLiteFilePath)
                    ? q.SQLiteFilePath
                    : Path.GetFullPath(Path.Combine(ApplicationPaths.StaticDataPath, q.SQLiteFilePath));
                connectionString = $"Data Source={filePath};Mode=ReadWriteCreate;Pooling=True";
            }

            if (!string.IsNullOrEmpty(q.ConnectionString))
                connectionString += $";{q.ConnectionString}";

            return connectionString.TrimStart(';');
        }
    }

    #endregion

    #region Startup | Setup

    /// <inheritdoc/>
    public event EventHandler? SetupRequired;

    /// <inheritdoc/>
    public event EventHandler? SetupCompleted;

    public bool InSetupMode { get; private set; }

    /// <summary>
    ///   The setup token setup mode and failure mode require as the API key
    ///   while one is set, as read when the server started.
    /// </summary>
    internal SetupToken SetupToken { get; private set; } = new(null);

    /// <inheritdoc/>
    public bool HasSetupToken => SetupToken.IsRequired;

    /// <inheritdoc/>
    public bool SetSetupToken(string? token)
    {
        if (Environment.GetEnvironmentVariable("SHOKO_SETUP_TOKEN") is not null)
            return false;

        if (string.IsNullOrEmpty(token))
            token = null;

        var settings = _settingsProvider.GetSettings();
        settings.Web.SetupToken = token;
        _settingsProvider.SaveSettings(settings);
        SetupToken = new(token);
        _logger.LogInformation(token is null ? "The setup token was cleared." : "The setup token was set.");
        return true;
    }

    /// <inheritdoc/>
    public CoreApis RunningApis
        => ServedApis.Instance.Running;

    /// <inheritdoc/>
    public CoreApis ApisNeededByWebUIs
        => _webHost?.Services.GetService<WebUIService>()?.RequiredApisInUse ?? CoreApis.None;

    /// <inheritdoc/>
    public CoreApis ApisSetByEnvironment
        => ServedApis.SetByEnvironment();

    /// <inheritdoc/>
    public void SetApiEnabled(CoreApis apis, bool enabled)
    {
        if (apis is CoreApis.None || (apis & ~(CoreApis.V2 | CoreApis.V3)) is not CoreApis.None)
            throw new ArgumentException($"Name APIv2, APIv3 or both, not {apis}.", nameof(apis));

        var settings = _settingsProvider.GetSettings(copy: true);
        var changing = enabled ? apis & ~ServedApis.FromSettings(settings.Web) : apis & ServedApis.FromSettings(settings.Web);
        if (changing is CoreApis.None)
            return;

        if (!enabled && _webHost?.Services.GetService<WebUIService>() is { } webUIService && webUIService.GetWebUIsNeeding(changing) is { Count: > 0 } webUIs)
            throw new CoreApiChangeRefusedException(
                $"{ServedApis.Describe(changing)} cannot be turned off while a web UI in use needs it: {string.Join("; ", webUIService.DescribeWebUIsNeeding(changing))}. Pick another web UI first.",
                webUIs.Aggregate(CoreApis.None, (needed, webUI) => needed | webUI.RequiredApis) & changing,
                CoreApiChangeRefusal.NeededByWebUI,
                webUIs
            );

        if (changing.HasFlag(CoreApis.V2))
            settings.Web.EnableAPIv2 = enabled;
        if (changing.HasFlag(CoreApis.V3))
            settings.Web.EnableAPIv3 = enabled;
        // The save's own event applies it too, but on another thread a moment later.
        _settingsProvider.SaveSettings(settings);
        _logger.LogInformation("Turned {State} {Apis}.", enabled ? "on" : "off", ServedApis.Describe(changing));
        ServeSavedApis();
    }

    /// <summary>
    ///   Settles the core APIs this start serves, once the web UIs are known
    ///   and before the routes are built: an API a web UI in use needs is
    ///   turned on, unless an environment variable keeps it off, which only
    ///   warns that the web UI will not work.
    /// </summary>
    private void SettleServedApis()
    {
        var webUIService = _webHost?.Services.GetService<WebUIService>();
        var settings = _settingsProvider.GetSettings(copy: true);
        var required = webUIService?.RequiredApisInUse ?? CoreApis.None;
        var missing = required & ~ServedApis.FromSettings(settings.Web);
        var keptOff = missing & ServedApis.SetByEnvironment();
        if (keptOff is not CoreApis.None)
            _logger.LogWarning(
                "{Apis} is kept off by an environment variable, but a web UI in use needs it and will not work: {WebUIs}.",
                ServedApis.Describe(keptOff),
                string.Join("; ", webUIService!.DescribeWebUIsNeeding(keptOff))
            );

        var turnOn = missing & ~keptOff;
        if (turnOn is not CoreApis.None)
        {
            if (turnOn.HasFlag(CoreApis.V2))
                settings.Web.EnableAPIv2 = true;
            if (turnOn.HasFlag(CoreApis.V3))
                settings.Web.EnableAPIv3 = true;

            _settingsProvider.SaveSettings(settings);
            _logger.LogInformation(
                "Turned on {Apis}, which a web UI in use needs: {WebUIs}.",
                ServedApis.Describe(turnOn),
                string.Join("; ", webUIService!.DescribeWebUIsNeeding(turnOn))
            );
        }

        if (!ServedApis.Instance.Settle(ServedApis.FromSettings(settings.Web)))
            _logger.LogWarning("The core APIs were settled already; serving {Apis}.", ServedApis.Describe(ServedApis.Instance.Running));

        // From now on a saved change to the APIs applies at once.
        var serverSettingsID = _configurationService.GetConfigurationInfo<ServerSettings>().ID;
        _configurationService.Saved += (_, eventArgs) =>
        {
            if (eventArgs.ConfigurationInfo.ID == serverSettingsID)
                ServeSavedApis();
        };
    }

    /// <summary>
    ///   Serves the core APIs the settings turn on, as saved and as environment
    ///   variables set them, rebuilding the routes if they changed.
    /// </summary>
    private void ServeSavedApis()
    {
        var before = ServedApis.Instance.Running;
        var apis = ServedApis.FromSettings(_settingsProvider.GetSettings().Web);
        if (ServedApis.Instance.Change(apis))
            _logger.LogInformation("Now serving {Apis}, rather than {Before}.", apis is CoreApis.None ? "no core API" : ServedApis.Describe(apis), before is CoreApis.None ? "no core API" : ServedApis.Describe(before));
    }

    /// <inheritdoc/>
    public bool CompleteSetup()
    {
        if (!InSetupMode)
            return false;

        lock (_logger)
        {
            if (!InSetupMode)
                return false;

            InSetupMode = false;
        }

        // Started from the setup request, but it starts the server's loops, timers and watchers,
        // so it must not take the request's context along.
        using (DetachedFlow.Suppress())
            Task.Factory.StartNew(LateStart, TaskCreationOptions.LongRunning);
        return true;
    }

    /// <inheritdoc/>
    public DatabaseConnectionTestResult TestDatabaseConnection(IConfiguration? serverSettings = null)
    {
        var settings = serverSettings switch
        {
            null => _settingsProvider.GetSettings(),
            ServerSettings given => given,
            _ => throw new ArgumentException($"Expected the server settings, got {serverSettings.GetType().Name}.", nameof(serverSettings)),
        };
        var error = settings.Database.Type switch
        {
            Constants.DatabaseType.MySQL => MySQL.FindConnectionError(settings.Database),
            Constants.DatabaseType.SQLServer => SQLServer.FindConnectionError(settings.Database),
            Constants.DatabaseType.SQLite => null,
            _ => $"Unknown database type {settings.Database.Type}.",
        };
        return new(error is null, error);
    }

    /// <inheritdoc/>
    public void SetDefaultUserCredentials(string username, string password)
    {
        if (!InSetupMode)
            throw new InvalidOperationException("The default user's credentials can only be set in setup mode.");

        var settings = _settingsProvider.GetSettings();
        settings.Database.DefaultUserUsername = username;
        settings.Database.DefaultUserPassword = password;
    }

    #endregion

    #region Startup | Late Start

    /// <summary>
    ///   Gives the web UI settings that settings migration 30 took out of the
    ///   server settings to the first admin, as their own <c>webui</c>
    ///   configuration. Kept for a later start while there is no admin yet.
    /// </summary>
    private void ApplyWebUISettingsCarryOver()
    {
        var dataPath = _webHost!.Services.GetRequiredService<IApplicationPaths>().DataPath;
        if (SettingsMigrations.ReadWebUISettingsCarryOver(dataPath) is not { } webUISettings)
            return;

        var firstAdmin = _webHost.Services.GetRequiredService<IUserService>().GetUsers()
            .Where(user => user.IsAdmin)
            .MinBy(user => user.LocalID);
        if (firstAdmin is null)
            return;

        _webHost.Services.GetRequiredService<UserConfigurationService>().ImportIfMissing(firstAdmin, UserConfigurationService.WebUIConfigurationID, webUISettings);
        SettingsMigrations.ClearWebUISettingsCarryOver(dataPath);
    }

    /// <summary>
    ///   Responsible for the late start of the application after the initial
    ///   setup is complete.
    /// </summary>
    private void LateStart()
    {
        using var span = ShokoTelemetry.Source.StartActivity("shoko.server.late_start");
        var settings = _settingsProvider.GetSettings();
        try
        {
            var databaseFactory = _webHost!.Services.GetRequiredService<DatabaseFactory>();
            var repoFactory = _webHost.Services.GetRequiredService<RepoFactory>();
            var fileWatcherService = _webHost.Services.GetRequiredService<FileWatcherService>();
            var lifetime = _webHost.Services.GetRequiredService<IHostApplicationLifetime>();
            var cancellationToken = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, _shutdownTokenSource.Token).Token;
            if (cancellationToken.IsCancellationRequested)
                return;

            if (!InitializeDatabase(databaseFactory, repoFactory, cancellationToken) && !cancellationToken.IsCancellationRequested)
                return;

            if (cancellationToken.IsCancellationRequested)
                return;

            StartupMessage = "Initializing Session Factory...";
            databaseFactory.CloseSessionFactory();
            _ = databaseFactory.SessionFactory;

            // From now on a corrupt SQLite file turns the database read-only rather than stopping the server.
            DatabaseHealth.Instance.SetArmed(databaseFactory.Instance is SQLite);

            if (cancellationToken.IsCancellationRequested)
                return;

            // Right after the core's database, before anything that may reach a plugin's.
            if (MigratePluginDatabases(_webHost.Services.GetRequiredService<PluginDatabaseMigrator>(), message => StartupMessage = message) is { } failure)
            {
                (StartupMessage, StartupFailedException) = failure;
                return;
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            if (ProcessPasswordResetFile())
                return;

            ApplyWebUISettingsCarryOver();

            StartupMessage = "Migrating failed relocation presets...";
            _webHost!.Services.GetRequiredService<RelocationPresetMigrationService>().MigrateFailedPresets();

            StartupMessage = "Initializing UDP Connection Handler...";
            var udpConnectionHandler = _webHost.Services.GetRequiredService<AniDBUDPConnectionHandler>();
            try
            {
                udpConnectionHandler.InitAsync(cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initializing UDP Connection Handler");
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            StartupMessage = "Initializing File Watchers...";
            fileWatcherService.StartWatchingFiles();

            StartupMessage = "About to start...";
            AboutToStart?.Invoke(this, new() { ServiceProvider = _webHost.Services });

            if (cancellationToken.IsCancellationRequested)
                return;

            if (settings.FirstRun)
            {
                settings.FirstRun = false;
                _settingsProvider.SaveSettings(settings);

                Task.Run(() => SetupCompleted?.Invoke(this, EventArgs.Empty), CancellationToken.None);
            }

            // The caches and an upgrade's data fixes fragment the heap by gigabytes on a large library;
            // compacting once and returning the C allocator's free memory keeps that off the resident size.
            StartupMessage = "Compacting memory...";
            // Start-up is done with the parsed XML docs; a later read loads them again.
            TypeReflectionExtensions.ReleaseXmlDocs();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            NativeAllocator.Trim();

            StartedAt = DateTime.UtcNow;
            ClearStartupMessagesLater();

            Task.Run(() => Started?.Invoke(this, EventArgs.Empty), CancellationToken.None);

            StartupMessage = "Startup Complete!";
            StartupMessage = null;

            _startupTaskSource.TrySetResult();
        }
        catch (Exception ex)
        {
            StartupMessage = "Failed to start. Check your logs for more information.";
            StartupFailedException = new(innerException: ex);
        }
    }

    /// <summary>
    /// Brings the plugin databases up to date and opens them, after the core's own database is,
    /// so the first-run setup has picked it and a plugin migration never runs before the core's.
    /// </summary>
    /// <param name="migrator">The plugin database migrator.</param>
    /// <param name="reportProgress">Told of each copy and each migration, one line apiece.</param>
    /// <returns>
    /// The start-up message and failure to record when a migration failed, which stops the start-up;
    /// otherwise <c>null</c>.
    /// </returns>
    internal static (string Message, StartupFailedException Exception)? MigratePluginDatabases(PluginDatabaseMigrator migrator, Action<string> reportProgress)
    {
        try
        {
            migrator.MigrateAll(reportProgress);
            return null;
        }
        catch (PluginDatabaseMigrationException ex)
        {
            return DescribePluginStartupFailure(ex);
        }
    }

    /// <summary>
    /// Checks for a <c>password-reset.json</c> file in the data folder and, if found, resets the
    /// password of the user it refers to and invalidates all of that user's API tokens. The file
    /// is expected to contain an object like
    /// <code>
    /// { "username": "Default", "password": "NewPassword12" }
    /// </code>
    /// A valid file is always processed, whether the user was found or not, and the server exits
    /// afterwards either way so it can be restarted with the new credentials (or with a corrected
    /// file). The file is deleted on success and kept when the user was not found, so it can be
    /// corrected and retried. An unparseable or empty file is only reported and ignored, so a typo
    /// in the file can never take the server down.
    /// </summary>
    /// <returns><c>true</c> if the startup sequence should stop here; otherwise, <c>false</c>.</returns>
    private bool ProcessPasswordResetFile()
    {
        var filePath = Path.Combine(ApplicationPaths.StaticDataPath, "password-reset.json");
        if (!File.Exists(filePath))
            return false;

        PasswordResetRequest? resetRequest;
        try
        {
            resetRequest = JsonSerializer.Deserialize<PasswordResetRequest>(File.ReadAllText(filePath), _tokenResetJsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse the password reset file {FilePath}. Continuing startup without resetting any password. Fix or remove the file, then restart the server to try again.", filePath);
            return false;
        }

        if (resetRequest is null || string.IsNullOrWhiteSpace(resetRequest.Username) || string.IsNullOrEmpty(resetRequest.Password))
        {
            _logger.LogError("The password reset file {FilePath} is missing a username or a password. Continuing startup without resetting any password. Fix or remove the file, then restart the server to try again.", filePath);
            return false;
        }

        var user = RepoFactory.ShokoUser.GetByUsername(resetRequest.Username);
        if (user is null)
        {
            StartupMessage = $"Password reset failed: no user named {resetRequest.Username}.";
            _logger.LogError("Password reset requested for username '{Username}', but no such user was found. The reset file has been kept, so it can be corrected and the server restarted to try again.", resetRequest.Username);
        }
        else
        {
            user.Password = Digest.Hash(resetRequest.Password);
            RepoFactory.ShokoUser.Save(user);
            RepoFactory.AuthTokens.DeleteAllWithUserID(user.ID);
            try
            {
                File.Delete(filePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The password for user '{Username}' was reset, but the reset file could not be deleted. Remove it manually to avoid it being processed again on the next startup.", resetRequest.Username);
            }

            StartupMessage = $"Password reset for user {resetRequest.Username} completed.";
            _logger.LogInformation("Password for user '{Username}' has been reset. The server will now exit; restart it to continue normal operation.", resetRequest.Username);
        }

        // Complete the startup task so the database unblock loop (and anything else waiting on
        // startup) finishes while the host shuts down.
        _startupTaskSource.TrySetResult();

        _webHost?.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        return true;
    }

    private static readonly JsonSerializerOptions _tokenResetJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private class PasswordResetRequest
    {
        public string Username { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;
    }

    #endregion

    #region Startup | Database

    /// <summary>
    /// Initialize the database and repositories.
    /// </summary>
    /// <param name="databaseFactory">The database factory.</param>
    /// <param name="repositoryFactory">The repository factory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> if the database and repositories were initialized successfully; otherwise, <c>false</c>.</returns>
    private bool InitializeDatabase(DatabaseFactory databaseFactory, RepoFactory repositoryFactory, CancellationToken cancellationToken)
    {
        DatabaseHealth.Instance.SetArmed(false);
        var recoveries = new List<SqliteRecoveryOutcome>();
        string? originalsFolder = null;
        while (true)
        {
            try
            {
                // A file found corrupt while the server last ran may still open, so it is checked first.
                if (recoveries.Count is 0 && databaseFactory.Instance is SQLite pending && FindPreviousCorruption(pending.GetDatabaseFile(), out originalsFolder) is { } previous)
                    throw new SqliteException($"SQLite Error {previous}: the database was found corrupt while the server last ran, and fails its quick check.", previous);

                if (!InitializeDatabaseOnce(databaseFactory, repositoryFactory, cancellationToken))
                    return false;

                if (databaseFactory.Instance is SQLite loaded)
                    RememberSqliteDatabase(loaded.GetDatabaseFile());
                return true;
            }
            catch (Exception ex) when (databaseFactory.Instance is SQLite sqlite && SqliteCorruption.TryGetErrorCode(ex, out var errorCode))
            {
                _logger.LogError(ex, "The database file is corrupt (SQLite error {ErrorCode}: {Description})", errorCode, DatabaseCorruptedException.DescribeErrorCode(errorCode));
                databaseFactory.CloseSessionFactory();
                SqliteConnection.ClearAllPools();
                var databasePath = sqlite.GetDatabaseFile();

                // A checkpoint and a quick check first, then a rebuild; a third corruption ends it.
                var outcome = recoveries.Count < 2
                    ? new SqliteRecovery(_logger, message => StartupMessage = message).Recover(databasePath, errorCode, DateTime.UtcNow, tryQuickCheck: recoveries.Count is 0, originalsFolder: recoveries.Count is 0 ? originalsFolder : null)
                    : new SqliteRecoveryOutcome(false, true, recoveries[^1].OriginalsFolder, "the recovered database was found corrupt as well", string.Empty);
                if (outcome.Succeeded)
                {
                    recoveries.Add(outcome);
                    _logger.LogWarning("Recovered the corrupt database {Path}: {Summary} The original files are in {Folder}.", databasePath, outcome.Summary, outcome.OriginalsFolder);
                    StartupMessage = $"Database - Recovered the corrupt database: {outcome.Summary} The original files are in \"{outcome.OriginalsFolder}\".";
                    continue;
                }

                var backup = SqliteBackups.FindNewest(DatabaseBackupLocation.GetDirectory(ApplicationPaths.Instance), BootstrappedAt);
                FailDatabaseStart(new(
                    errorCode,
                    databasePath,
                    outcome.OriginalsFolder,
                    backup?.Path,
                    backup?.WrittenAt,
                    outcome.Attempted,
                    outcome.FailureReason,
                    ex
                ));
                return false;
            }
        }
    }

    /// <summary>
    ///   Looks for a corruption seen while the server last ran: a copy from
    ///   memory written then, no later start or repair has left behind, and
    ///   a file that still fails its quick check.
    /// </summary>
    /// <remarks>
    ///   When a log beside the file holds changes, the check must read it,
    ///   which changes the files beside it, so the originals are copied aside
    ///   first.
    /// </remarks>
    /// <param name="databasePath">The database.</param>
    /// <param name="originalsFolder">The folder the originals were copied into before the check, if they were.</param>
    /// <returns>The SQLite error code to recover from, or <c>null</c>.</returns>
    private int? FindPreviousCorruption(string databasePath, out string? originalsFolder)
    {
        originalsFolder = null;
        if (!File.Exists(databasePath) || SqliteMemoryCopy.FindUsable(databasePath) is not { } copy)
            return null;

        StartupMessage = "Database - Checking the database found corrupt while the server last ran...";
        if (!SqliteRecovery.HasNoPendingLog(databasePath))
        {
            try
            {
                originalsFolder = SqliteRecovery.SetAsideOriginals(databasePath, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The recovery copies them aside again, and stops if it cannot.
                _logger.LogWarning(ex, "The original database files could not be copied aside before the check");
            }
        }

        if (SqliteRecovery.QuickCheck(databasePath, out var lines, out var errorCode))
            return null;

        _logger.LogWarning("The database found corrupt while the server last ran fails its quick check: {Lines}", string.Join("; ", lines.Take(5)));
        return errorCode ?? (copy.ErrorCode is SqliteCorruption.NotADatabaseErrorCode ? SqliteCorruption.NotADatabaseErrorCode : SqliteCorruption.CorruptErrorCode);
    }

    /// <summary>
    ///   Reads the schema and versions of the SQLite database the start-up
    ///   loaded, for an emergency copy should the file turn corrupt later, and
    ///   leaves the copies of earlier corruptions behind, as the file is good.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    private void RememberSqliteDatabase(string databasePath)
    {
        SqliteSchemaSnapshot? schema = null;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            schema = SqliteSchemaSnapshot.Read(connection);
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Could not read the schema of the database for an emergency copy");
        }

        _webHost!.Services.GetRequiredService<DatabaseHealthMonitor>().SetDatabase(databasePath, schema);
        SqliteMemoryCopy.MarkSuperseded(databasePath, "a later start loaded the database");
    }

    /// <summary>
    ///   Records a start stopped by a corrupt database file: the server comes
    ///   up in failure mode with the corruption as the start-up failure's inner
    ///   exception.
    /// </summary>
    /// <param name="corrupted">The corruption.</param>
    private void FailDatabaseStart(DatabaseCorruptedException corrupted)
    {
        _logger.LogError("{Message}", corrupted.Message);
        StartupMessage = $"Failed to start. {corrupted.Message}";
        StartupFailedException = new(StartupMessage, innerException: corrupted);
    }

    /// <summary>
    ///   Opens, checks, upgrades and loads the database once. A failure that
    ///   comes from a corrupt SQLite file is thrown for
    ///   <see cref="InitializeDatabase"/> to handle; any other is recorded.
    /// </summary>
    /// <param name="databaseFactory">The database factory.</param>
    /// <param name="repositoryFactory">The repository factory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> if the database and repositories were initialized successfully; otherwise, <c>false</c>.</returns>
    private bool InitializeDatabaseOnce(DatabaseFactory databaseFactory, RepoFactory repositoryFactory, CancellationToken cancellationToken)
    {
        try
        {
            databaseFactory.Instance = null;
            var instance = databaseFactory.Instance;
            if (instance is null)
            {
                StartupMessage = "Failed to start. Could not initialize database factory instance!";
                StartupFailedException = new(StartupMessage);
                return false;
            }

            StartupMessage = $"Setting up database connection to {instance.GetType().Name}...";
            for (var attempt = 1; attempt <= 60; attempt++)
            {
                if (instance.TestConnection())
                {
                    StartupMessage = "Database Connection OK!";
                    break;
                }

                if (attempt is 60)
                {
                    StartupMessage = "Failed to start. Could not connect to database!";
                    StartupFailedException = new(StartupMessage);
                    return false;
                }

                if (cancellationToken.IsCancellationRequested)
                    return false;

                StartupMessage = $"Waiting for database connection... ({attempt}/60)";
                Thread.Sleep(1000);
            }

            if (!instance.DatabaseAlreadyExists())
            {
                instance.CreateDatabase();
                Thread.Sleep(3000);
            }

            if (cancellationToken.IsCancellationRequested)
                return false;

            databaseFactory.CloseSessionFactory();

            StartupMessage = "Initializing Session Factory...";

            instance.Init();
            var version = instance.GetDatabaseVersion();
            if (version > instance.RequiredVersion)
            {
                StartupMessage = "The database version is bigger than the supported version by Shoko Server. You should upgrade Shoko Server or manually restore your database from a backup.";
                StartupFailedException = new(StartupMessage);
                return false;
            }

            if (instance.GetUnsupportedServerReason() is { } unsupportedReason)
            {
                StartupMessage = unsupportedReason;
                StartupFailedException = new(StartupMessage);
                return false;
            }

            // A release may only add revisions to a version it already
            // opened, so any step still to run warrants a backup.
            var upgrading = version is not 0 && (version < instance.RequiredVersion || instance.HasPendingSchemaSteps());
            if (upgrading)
            {
                StartupMessage = "Database changes detected. Database backup in progress...";
                var backupName = instance.GetDatabaseBackupName(version);
                instance.BackupDatabase(backupName);
                MetadataNumberRegistry.CopyWithBackup(backupName);
                PluginDatabaseBackups.CopyWithBackup(ApplicationPaths.Instance, backupName, _logger);
            }

            try
            {
                StartupMessage = $"Creating and updating database schema for {instance.GetType().Name}...";
                instance.CreateAndUpdateSchema();

                StartupMessage = "RepoFactory.PostInit()";
                repositoryFactory.Init(cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return false;

                instance.ExecuteDatabaseFixes();
                instance.PopulateInitialData();
                repositoryFactory.PostInit();

                StartupMessage = "Database - Checking stored metadata sources and entity types...";
                DatabaseFixes.CheckStoredMetadataNumbers(databaseFactory, message => StartupMessage = $"Database - {message}");

                // Nothing else writes yet, so the file is rebuilt without
                // blocking the API or draining the queue.
                StartupCompaction.Run(instance, upgrading, _logger, message => StartupMessage = message);
            }
            catch (DatabaseCommandException ex) when (!SqliteCorruption.IsCorruption(ex))
            {
                _logger.LogError(ex, ex.Message);
                StartupMessage = "Failed to start. Please review database settings. Notify developers about this error, it will be logged in your logs!";
                StartupFailedException = new($"{StartupMessage} Error Message: {ex.Message}", innerException: ex);
                return false;
            }
            catch (TimeoutException ex)
            {
                StartupMessage = "Failed to start. Database timed out!";
                StartupFailedException = new($"{StartupMessage} Error Message: {ex.Message}", innerException: ex);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (!SqliteCorruption.IsCorruption(ex))
        {
            _logger.LogError(ex, ex.Message);
            StartupMessage = "Failed to start. Please review database settings.";
            StartupFailedException = new($"{StartupMessage} Error Message: {ex.Message}", innerException: ex);
            return false;
        }
    }

    #endregion

    #endregion

    #region Shutdown

    private readonly CancellationTokenSource _shutdownTokenSource = new();

    private static readonly TimeSpan _anidbShutdownTimeout = TimeSpan.FromSeconds(10);

    // Set once the host has stopped. Continuations run on the thread that stopped it, never on the pool.
    private readonly TaskCompletionSource _hostStopped = new();

    /// <inheritdoc/>
    public event EventHandler<CancelEventArgs>? ShutdownOrRestartRequested;

    /// <inheritdoc/>
    public event EventHandler? Shutdown;

    /// <inheritdoc/>
    public bool CanShutdown { get; private set; }

    /// <inheritdoc/>
    public bool ShutdownPending { get; private set; }

    /// <inheritdoc/>
    public bool RequestShutdown()
    {
        if (!CanShutdown || RestartPending || ShutdownPending || _webHost is null)
            return false;

        lock (_logger)
        {
            if (!CanShutdown || RestartPending || ShutdownPending || _webHost is null)
                return false;

            _logger.LogTrace("Shutdown requested");
            var args = new CancelEventArgs();
            try
            {
                ShutdownOrRestartRequested?.Invoke(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while invoking ShutdownOrRestartRequested");
                return false;
            }
            if (args.Cancel || _webHost is null)
            {
                _logger.LogInformation("Shutdown request blocked");
                return false;
            }

            _logger.LogInformation("Shutdown request accepted");
            ShutdownPending = true;
            var lifetime = _webHost.Services.GetRequiredService<IHostApplicationLifetime>();
            RunOnOwnThread("Shoko stop request", lifetime.StopApplication);
            return true;
        }
    }

    /// <inheritdoc/>
    public Task WaitForShutdownAsync()
        => _webHost is null ? Task.CompletedTask : _hostStopped.Task;

    /// <summary>
    ///   Stops the web host and its hosted services, within the host's
    ///   shutdown timeout, and lets <see cref="WaitForShutdownAsync"/> return.
    ///   Not awaited on the thread pool as the host's own wait does, so a pool
    ///   that blocked work has starved cannot hold the stop up.
    /// </summary>
    private void StopHost()
    {
        try
        {
            _webHost?.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Not every service stopped cleanly within the shutdown timeout.");
        }
        finally
        {
            _hostStopped.TrySetResult();
        }
    }

    /// <summary>
    ///   Runs a step of stopping on a thread of its own, outside the thread
    ///   pool, or on the calling thread when no thread can be started.
    /// </summary>
    /// <param name="name">The thread's name.</param>
    /// <param name="action">The step.</param>
    private void RunOnOwnThread(string name, Action action)
    {
        void Run()
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while stopping the server");
            }
        }

        try
        {
            new Thread(Run) { Name = name, IsBackground = false }.Start();
        }
        catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException)
        {
            _logger.LogWarning(ex, "Could not start a thread to stop the server on; stopping on this one.");
            Run();
        }
    }

    internal void OnShutdown()
    {
        // Mark the server as shutting down.
        lock (_logger)
        {
            if (!RestartPending && !ShutdownPending)
                ShutdownPending = true;
        }

        _shutdownTokenSource.Cancel();
        if (_webHost is not null)
        {
            var fileWatcherService = _webHost.Services.GetRequiredService<FileWatcherService>();
            fileWatcherService.StopWatchingFiles();

            // Bounded: this runs inside the host's stopping callbacks, and the host cannot stop the
            // queue or anything else until they return. The queue is paused first so it starts
            // nothing new meanwhile; its own stop pauses it too, so this changes nothing after.
            try
            {
                _webHost.Services.GetRequiredService<QueueHandler>().Pause().GetAwaiter().GetResult();

                var udpConnectionHandler = _webHost.Services.GetRequiredService<AniDBUDPConnectionHandler>();
                udpConnectionHandler.ShutdownAsync(_anidbShutdownTimeout).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while ending the AniDB UDP session");
            }
        }

        try
        {
            Shutdown?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while invoking Shutdown");
        }
    }

    #region Shutdown | Restart

    public bool CanRestart { get; private init; }

    public bool RestartPending { get; private set; }

    /// <inheritdoc/>
    public bool IsInUse
        => ApiInUseAttribute.IsInUse || (_webHost?.Services.GetService<VideoStreamSessionManager>()?.HasActiveResponses ?? false);

    /// <inheritdoc/>
    public bool RequestRestart()
    {
        if (!CanRestart || RestartPending || ShutdownPending || _webHost is null)
            return false;

        lock (_logger)
        {
            if (!CanRestart || RestartPending || ShutdownPending || _webHost is null)
                return false;

            _logger.LogTrace("Restart requested");
            var args = new CancelEventArgs();
            try
            {
                ShutdownOrRestartRequested?.Invoke(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while invoking ShutdownOrRestartRequested");
                return false;
            }
            if (args.Cancel || _webHost is null)
            {
                _logger.LogInformation("Restart request blocked");
                return false;
            }

            _logger.LogInformation("Restart request accepted");
            RestartPending = true;
            var lifetime = _webHost.Services.GetRequiredService<IHostApplicationLifetime>();
            RunOnOwnThread("Shoko stop request", lifetime.StopApplication);
            return true;
        }
    }

    #endregion

    #region Shutdown | Restart Required

    /// <inheritdoc/>
    /// <remarks>
    ///   Handlers are added straight to the tracker, which calls each on its
    ///   own, so one that throws does not keep the others from being told.
    /// </remarks>
    public event EventHandler<RestartReasonsChangedEventArgs>? RestartReasonsChanged
    {
        add => _restartReasons.Changed += value;
        remove => _restartReasons.Changed -= value;
    }

    /// <inheritdoc/>
    public IReadOnlyList<RestartReason> RestartReasons => _restartReasons.Reasons;

    /// <inheritdoc/>
    public bool RestartRequired => RestartReasons.Count > 0;

    /// <inheritdoc/>
    public IRestartRequirement RequireRestart<TPlugin>(string description) where TPlugin : class, IPlugin
        => RequireRestart(
            _pluginManager.GetPluginInfo<TPlugin>() is { IsActive: true } plugin
                ? plugin
                : throw new InvalidOperationException($"Could not raise a restart reason for {typeof(TPlugin).FullName}: it is not an active plugin."),
            description
        );

    /// <summary>
    ///   Raises a restart reason for a known plugin.
    /// </summary>
    /// <param name="plugin">The plugin raising the reason.</param>
    /// <param name="description">A short, human-readable description of the change.</param>
    /// <returns>The hold on the reason.</returns>
    /// <exception cref="ArgumentException"><paramref name="plugin"/> is not active, or <paramref name="description"/> is empty.</exception>
    internal IRestartRequirement RequireRestart(LocalPluginInfo plugin, string description)
        => _restartReasons.Require(plugin, description);

    #endregion

    #endregion

    #region Unknown Languages

    /// <summary>
    ///   Names the first few methods outside the language lookup and the
    ///   framework on the current call stack, so a report of an unknown
    ///   language string says where the string came from. Each string is
    ///   reported once, so walking the stack costs little.
    /// </summary>
    /// <returns>The calling methods, innermost first.</returns>
    private static string DescribeLanguageCaller()
    {
        var callers = new System.Diagnostics.StackTrace(false).GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method?.DeclaringType is { } type
                && type.Namespace?.StartsWith("Shoko.", StringComparison.Ordinal) is true
                && type != typeof(LanguageExtensions)
                && type != typeof(SystemService))
            .Take(3)
            .Select(method => $"{method!.DeclaringType!.Name}.{method.Name}")
            .ToList();
        return callers.Count > 0 ? string.Join(" < ", callers) : "an unknown caller";
    }

    #endregion

    #region Database

    private readonly List<Task> _databaseBlockingTasks = [];

    private CancellationTokenSource? _databaseTasksChangedCTS;

    private TaskCompletionSource? _databaseTaskSource = new();

    /// <inheritdoc/>
    public event EventHandler<DatabaseBlockedChangedEventArgs>? DatabaseBlockedChanged;

    /// <inheritdoc/>
    public bool IsDatabaseBlocked => _databaseTaskSource is not null;

    /// <inheritdoc/>
    public Task WaitForDatabaseUnblockedAsync()
        => _databaseTaskSource?.Task ?? Task.CompletedTask;

    public void AddDatabaseBlockingTask(Task task)
    {
        lock (_databaseBlockingTasks)
        {
            _databaseBlockingTasks.Add(task);

            // Signal to the loop that we have a new task to wait for.
            _databaseTasksChangedCTS?.Cancel();

            // Start the loop if it's not already running.
            if (_databaseTaskSource is null)
            {
                _databaseTaskSource = new TaskCompletionSource();
                using (DetachedFlow.Suppress())
                    Task.Factory.StartNew(DatabaseUnblockLoop, TaskCreationOptions.LongRunning);
            }
        }
    }

    /// <summary>
    /// Waits for all database blocking tasks to complete.
    /// </summary>
    private void DatabaseUnblockLoop()
    {
        Task[] tasks;
        TaskCompletionSource taskSource;
        CancellationTokenSource changedSignal;
        lock (_databaseBlockingTasks)
        {
            taskSource = _databaseTaskSource!;
            changedSignal = _databaseTasksChangedCTS = new();
            tasks = _databaseBlockingTasks.ToArray();
        }

        try
        {
            Task.Run(() => DatabaseBlockedChanged?.Invoke(this, new() { IsBlocked = true }), CancellationToken.None);

            while (tasks.Length > 0)
            {
                int task;
                try
                {
                    task = Task.WaitAny(tasks, changedSignal.Token);
                }
                // If the operation was cancelled, we need to get the new list of tasks since
                // the list of tasks may have changed.
                catch (OperationCanceledException)
                {
                    lock (_databaseBlockingTasks)
                    {
                        // Signals are only cancelled and swapped under this lock, so none is cancelled once disposed.
                        var previousSignal = changedSignal;
                        changedSignal = _databaseTasksChangedCTS = new();
                        previousSignal.Dispose();
                        tasks = _databaseBlockingTasks.ToArray();
                    }
                    continue;
                }

                // A blocking task that faulted (a failed startup, for one) means the database never became
                // usable, so keep the block up and fail the waiters rather than unblock them. The block then
                // stays until the process restarts, which is the only way out of a failed startup anyway.
                var finished = tasks[task];
                if (finished.IsFaulted || finished.IsCanceled)
                {
                    lock (_databaseBlockingTasks)
                    {
                        _databaseBlockingTasks.Remove(finished);
                        _databaseTasksChangedCTS = null;
                    }

                    if (finished.Exception is { } exception)
                        taskSource.TrySetException(exception.InnerExceptions);
                    else
                        taskSource.TrySetCanceled(CancellationToken.None);
                    _logger.LogError(finished.Exception, "A database blocking task failed; the database stays blocked until the server is restarted.");
                    return;
                }

                lock (_databaseBlockingTasks)
                {
                    _databaseBlockingTasks.Remove(finished);
                    if (_databaseBlockingTasks.Count is 0)
                    {
                        taskSource.TrySetResult();
                        _databaseTaskSource = null;
                        _databaseTasksChangedCTS = null;

                        Task.Run(() => DatabaseBlockedChanged?.Invoke(this, new() { IsBlocked = false }), CancellationToken.None);
                        return;
                    }

                    var previousSignal = changedSignal;
                    changedSignal = _databaseTasksChangedCTS = new();
                    previousSignal.Dispose();
                    tasks = _databaseBlockingTasks.ToArray();
                }
            }
        }
        finally
        {
            // Whatever way the loop ends, the current signal is unpublished before it is disposed, so nothing can Cancel() a disposed one.
            lock (_databaseBlockingTasks)
            {
                if (ReferenceEquals(_databaseTasksChangedCTS, changedSignal))
                    _databaseTasksChangedCTS = null;
                changedSignal.Dispose();
            }
        }
    }

    #endregion
}
