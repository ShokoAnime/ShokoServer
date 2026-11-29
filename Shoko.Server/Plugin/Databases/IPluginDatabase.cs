using System;
using System.Collections.Generic;

namespace Shoko.Server.Plugin.Databases;

/// <summary>
/// One database a plugin registered, as the migrator sees it.
/// </summary>
internal interface IPluginDatabase
{
    /// <summary>
    /// The plugin's ID.
    /// </summary>
    Guid PluginID { get; }

    /// <summary>
    /// The plugin's name, for messages.
    /// </summary>
    string PluginName { get; }

    /// <summary>
    /// The name of the plugin's main dll without its extension, which keys it
    /// in <c>Plugins.EnabledPlugins</c>.
    /// </summary>
    string PluginDllName { get; }

    /// <summary>
    /// The context type.
    /// </summary>
    Type ContextType { get; }

    /// <summary>
    /// The database's name within the plugin.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The database's own SQLite file, which is where it is kept when
    /// <see cref="Target"/> is SQLite, and otherwise a file left from when the
    /// core ran on SQLite, if there is one.
    /// </summary>
    string FilePath { get; }

    /// <summary>
    /// Where the database is kept.
    /// </summary>
    PluginDatabaseTarget Target { get; }

    /// <summary>
    /// The migrations not yet applied, oldest first.
    /// </summary>
    /// <returns>The migration IDs.</returns>
    IReadOnlyList<string> GetPendingMigrations();

    /// <summary>
    /// The migrations already applied, oldest first.
    /// </summary>
    /// <returns>The migration IDs.</returns>
    IReadOnlyList<string> GetAppliedMigrations();

    /// <summary>
    /// Applies the migrations up to and including one. Any applied migration
    /// that sorts after it is reverted first, so only use it when none does.
    /// </summary>
    /// <param name="migration">The migration ID.</param>
    void Migrate(string migration);

    /// <summary>
    /// Applies every pending migration, those that sort before an applied
    /// one included, and reverts none.
    /// </summary>
    void MigrateAll();
}
