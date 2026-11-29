using System;
using Avalonia;
using NLog;
using Shoko.Server.Server;

namespace Shoko.TrayService;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            UnhandledExceptionManager.AddHandler();
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.ToString());
        }

        try
        {
            return AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            // Such as the server failing to set itself up, thrown out of the app initialization.
            ReportFatal(ex);
            return 1;
        }
    }

    private static void ReportFatal(Exception exception)
    {
        try
        {
            Console.Error.WriteLine("Shoko Server stopped: " + exception);
        }
        catch
        {
            // No console to write to.
        }

        try
        {
            // Goes nowhere when the failure came before the server set up its logging.
            LogManager.GetLogger("Main").Fatal(exception, "Shoko Server stopped: {Message}", exception.Message);
            LogManager.Flush(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Nothing left to report it to.
        }
    }
}
