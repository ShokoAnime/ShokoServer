using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shoko.Abstractions.Plugin;

namespace Shoko.Server.Plugin.Databases;

/// <summary>
/// A database of <typeparamref name="TPlugin"/>, kept in
/// <typeparamref name="TContext"/>.
/// </summary>
/// <typeparam name="TPlugin">The plugin.</typeparam>
/// <typeparam name="TContext">The context.</typeparam>
/// <param name="paths">The plugin's paths.</param>
/// <param name="pluginManager">The plugin manager, for the plugin's name and dll.</param>
/// <param name="factory">The context factory.</param>
/// <param name="name">The database's name within the plugin.</param>
internal sealed class PluginDatabase<TPlugin, TContext>(
    PluginPaths<TPlugin> paths,
    IPluginManager pluginManager,
    PluginDbContextFactory<TPlugin, TContext> factory,
    string name
) : IPluginDatabase
    where TPlugin : class, IPlugin
    where TContext : DbContext
{
    /// <inheritdoc/>
    public Guid PluginID => paths.PluginID;

    /// <inheritdoc/>
    public string PluginName => pluginManager.GetPluginInfo<TPlugin>()?.Name ?? typeof(TPlugin).FullName!;

    /// <inheritdoc/>
    public string PluginDllName => pluginManager.GetPluginInfo<TPlugin>() is { } pluginInfo
        ? Path.GetFileNameWithoutExtension(pluginInfo.DLLs[0])
        : typeof(TPlugin).Assembly.GetName().Name!;

    /// <inheritdoc/>
    public Type ContextType => typeof(TContext);

    /// <inheritdoc/>
    public string Name => name;

    /// <inheritdoc/>
    public string FilePath => PluginPathRules.GetDatabaseFile(paths.DatabasePath, name);

    /// <inheritdoc/>
    public PluginDatabaseTarget Target => factory.Target;

    /// <inheritdoc/>
    public IReadOnlyList<string> GetPendingMigrations()
    {
        using var context = factory.CreateMigrationContext();
        return context.Database.GetPendingMigrations().ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetAppliedMigrations()
    {
        using var context = factory.CreateMigrationContext();
        return context.Database.GetAppliedMigrations().ToList();
    }

    /// <inheritdoc/>
    public void Migrate(string migration)
    {
        using var context = factory.CreateMigrationContext();
        context.GetService<IMigrator>().Migrate(migration);
    }

    /// <inheritdoc/>
    public void MigrateAll()
    {
        using var context = factory.CreateMigrationContext();
        context.GetService<IMigrator>().Migrate();
    }
}
