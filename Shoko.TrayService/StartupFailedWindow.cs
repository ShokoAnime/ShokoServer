using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Shoko.TrayService;

/// <summary>
///   Says why the server could not start when it failed before its web UI was
///   up, so a start from the desktop does not just vanish.
/// </summary>
public sealed class StartupFailedWindow : Window
{
    /// <summary>
    ///   A window showing a failed start.
    /// </summary>
    /// <param name="message">The start-up message the server failed with.</param>
    /// <param name="details">The failure's full text, its inner exceptions included.</param>
    /// <param name="logsPath">The server's log folder, or <c>null</c> when it is not known.</param>
    public StartupFailedWindow(string? message, string? details, string? logsPath)
    {
        Title = "Shoko Server failed to start";
        Width = 720;
        Height = 480;
        MinWidth = 400;
        MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 12, 0, 0),
        };
        if (!string.IsNullOrEmpty(logsPath))
        {
            var openLogs = new Button { Content = "Open log folder" };
            openLogs.Click += (_, _) => OpenFolder(logsPath);
            buttons.Children.Add(openLogs);
        }

        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);

        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);

        var heading = new SelectableTextBlock
        {
            Text = string.IsNullOrWhiteSpace(message) ? "Shoko Server failed to start." : message,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 12),
        };
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);

        if (!string.IsNullOrWhiteSpace(details))
        {
            layout.Children.Add(new TextBox
            {
                Text = details,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("monospace"),
                FontSize = 12,
            });
        }

        Content = layout;
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Nothing to open it with; the path is in the log and on stderr.
        }
    }
}
