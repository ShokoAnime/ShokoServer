using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;
using Shoko.Abstractions.Core.Services;
using Shoko.QueueProcessor.Workers;
using Shoko.Server.Services;
using Shoko.Server.Settings;

#pragma warning disable CS0618
namespace Shoko.TrayService;

public partial class App : Application
{
    private ILogger? _logger;

    private TrayIcon? _trayIcon;

    private SystemService? _systemService;

    private bool _startFailed;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Needed for the Windows installer (Installer/ShokoServer.iss) to shut the server down and free
            // the files it has in use: Inno Setup's Restart Manager asks the app to close through the OS
            // session-end request. Without handling it, only the tray icon went away and ShokoServer.exe
            // kept running and locking files. Do what the tray's Exit does, so the queue is flushed too.
            // Logoff and system shutdown take the same path.
            desktop.ShutdownRequested += (_, args) =>
            {
                args.Cancel = true;
                _ = DispatchShutdown();
            };
        }

        Console.CancelKeyPress += OnConsoleOnCancelKeyPress;
        InitialiseTrayIcon();

        var systemService = _systemService = new SystemService();
        systemService.Shutdown += (_, _) => _ = DispatchShutdown();

        // The server's logging is set up now; the web host's loggers replace this one once it is built.
        _logger = LoggerFactory.Create(o => o.AddNLog()).CreateLogger("Main");

        // Started on the thread pool, as its awaits would otherwise resume on this
        // thread, which is blocked waiting for them.
        var host = Task.Run(systemService.StartAsync)
            .GetAwaiter()
            .GetResult();
        if (host is null)
        {
            // The server logged the failure; say it where whoever started the tray can see it too.
            _startFailed = true;
            ReportStartupFailure(systemService);
            ShowStartupFailure(systemService);
        }
        else
        {
            var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
            _logger = loggerFactory.CreateLogger("Main");

            // Failure mode: the web UI says why, so stay up for it.
            if (systemService.StartupFailedException is not null)
            {
                ReportStartupFailure(systemService);
                _trayIcon?.ToolTipText = "Shoko Server (failed to start)";
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ReportStartupFailure(SystemService systemService)
    {
        try
        {
            // The exception's own text carries its inner exceptions and their stack traces.
            Console.Error.WriteLine($"Shoko Server failed to start: {systemService.StartupMessage}");
            if (systemService.StartupFailedException is { } exception)
                Console.Error.WriteLine(exception.ToString());
        }
        catch
        {
            // No console to write to.
        }
    }

    /// <summary>
    ///   Shows why the start failed and exits once the window is closed, or
    ///   at once when no window can be shown.
    /// </summary>
    private void ShowStartupFailure(SystemService systemService)
    {
        try
        {
            string? logsPath = null;
            try
            {
                logsPath = ApplicationPaths.Instance.LogsPath;
            }
            catch (Exception)
            {
                // The failure came before the paths were known.
            }

            var window = new StartupFailedWindow(systemService.StartupMessage, systemService.StartupFailedException?.ToString(), logsPath);
            window.Closed += (_, _) => _ = DispatchShutdown();
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not show why the start failed");
            _ = DispatchShutdown();
        }
    }

    private void InitialiseTrayIcon()
    {
        var menu = new NativeMenu();

        var openWebUI = new NativeMenuItem("Open WebUI");
        openWebUI.Click += OnTrayOpenWebUIClick;
        menu.Add(openWebUI);

        var exit = new NativeMenuItem("Exit");
        exit.Click += OnTrayExit;
        menu.Add(exit);

        _trayIcon = new TrayIcon
        {
            ToolTipText = "Shoko Server",
            Menu = menu,
            IsVisible = true
        };

        try
        {
            var uri = new Uri("avares://ShokoServer/db.ico");
            using var assetStream = AssetLoader.Open(uri);
            _trayIcon.Icon = new WindowIcon(assetStream);
        }
        catch (Exception)
        {
            // Icon loading may fail on some platforms; continue without icon
        }
    }

    private void OnTrayOpenWebUIClick(object? sender, EventArgs args)
    {
        try
        {
            var settings = ISystemService.StaticServices.GetRequiredService<ISettingsProvider>().GetSettings();
            OpenUrl($"http://localhost:{settings.Web.Port}");
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Failed to Open WebUI");
        }
    }

    private void OnTrayExit(object? sender, EventArgs args)
        => _ = DispatchShutdown();

    /// <summary>
    /// Signal the queue processor to shutdown, since it's not properly signalled by the application's lifetime
    /// when running in a desktop application.
    /// </summary>
    private async Task ShutdownQueue()
    {
        // Nothing to stop when the start failed before the web host was built.
        if (!ISystemService.HasStaticServices)
            return;

        var queue = ISystemService.StaticServices.GetServices<IHostedService>().FirstOrDefault(a => a is WorkerPoolManager);
        if (queue == null)
        {
            _logger?.LogError("Could not get WorkerPoolManager");
            return;
        }

        // Bounded, so a long-running job (hashing a large file, say) cannot keep the process alive past what
        // an installer or the OS will wait for. The queue flushes what it has once the token is cancelled.
        using var cts = new CancellationTokenSource(_queueShutdownTimeout);
        await queue.StopAsync(cts.Token);
    }

    private void OnConsoleOnCancelKeyPress(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        _ = DispatchShutdown();
    }

    private static readonly TimeSpan _queueShutdownTimeout = TimeSpan.FromSeconds(10);

    private int _shutdownDispatched;

    private async Task DispatchShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownDispatched, 1) != 0)
            return;

        try
        {
            // Await queue teardown before the UI exits. WorkerPoolManager.StopAsync cancels
            // workers, waits for in-flight Process() calls to finish, and flushes the
            // PersistenceBuffer. The prior fire-and-forget Task.Run let desktop.Shutdown race
            // ahead — the process could exit mid-flush, leaving completed jobs in the DB to
            // re-run on next startup. async void is fine here: the three callers
            // (Console.CancelKeyPress, tray exit, SystemService.Shutdown) all return
            // immediately, and the process stays alive until desktop.Shutdown actually fires.
            await ShutdownQueue().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Queue shutdown failed; proceeding to exit anyway");
        }

        try
        {
            Dispatcher.UIThread.Invoke(() =>
            {
                if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                    return;

                _trayIcon?.IsVisible = false;

                var exitCode = 0;
                if (_systemService?.RestartPending ?? false)
                    exitCode = 140; // Custom restart exit code
                else if (_startFailed || _systemService?.StartupFailedException is not null)
                    exitCode = 1;
                desktop.Shutdown(exitCode);
            });
        }
        catch (TaskCanceledException)
        {
            // ignore
        }
    }

    private static void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
