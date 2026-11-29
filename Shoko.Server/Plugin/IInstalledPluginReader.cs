using System.Collections.Generic;

namespace Shoko.Server.Plugin;

/// <summary>
///   Reads the installed plugins the way the plugin scan does, without
///   registering any of them, so the package manager can look at them before
///   the scan runs.
/// </summary>
public interface IInstalledPluginReader
{
    /// <summary>
    ///   Reads every installed plugin, system and user ones alike.
    /// </summary>
    /// <returns>The installed plugins, one entry per installed version.</returns>
    IReadOnlyList<InstalledPlugin> ReadInstalledPlugins();

    /// <summary>
    ///   Reads the plugin in one directory.
    /// </summary>
    /// <param name="directoryPath">The directory holding the plugin.</param>
    /// <returns>The plugin, or <c>null</c> when the directory holds none.</returns>
    InstalledPlugin? ReadPlugin(string directoryPath);
}
