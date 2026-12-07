# The `Shoko.Abstractions.Plugin` Namespace

The plugin system's own types: `IPlugin`, the two static registration hooks,
the paths and database a plugin gets, the services that describe and manage
installed plugins, and the package and repository models. How a plugin is found,
constructed and started is in the [plugin overview](../README.md).

| Type | Your plugin |
|---|---|
| `IPlugin` | **Implements.** Exactly one class per plugin assembly. |
| `IPluginServiceRegistration` | **Implements**, optionally, on any one exported class, usually the plugin class. Static abstract. |
| `IPluginApplicationRegistration` | **Implements**, optionally, on any one exported class, usually the plugin class. Static abstract. |
| `IApplicationPaths` | **Consumes.** Injected, or handed to the two registration hooks. |
| `PluginPaths<TPlugin>` | **Consumes.** Injected, for your own configuration, database and cache folders. |
| `AddPluginDbContext<TPlugin, TContext>` | **Calls**, optionally, from `RegisterServices`, for a database of your own. |
| `PluginDbContextOptions<TContext>` | **Configures**, in the overload that names your MySQL and SQL Server contexts. |
| `IPluginManager` | **Consumes.** Core-provided singleton. |
| `IPluginPackageManager` | **Consumes.** Core-provided singleton. |
| `IPluginDependencyResolver` | **Consumes.** Core-provided singleton. |
| `Models/`, `Events/`, `Enums/`, `Exceptions/` | Data passed in both directions. |

---

## `IPlugin`

A plugin whose class only states its identity can have it generated from its
project instead; see
[Generated plugin class](../../Shoko.BuildTools/README.md#generated-plugin-class).
Written by hand, it looks like this:

```csharp
public class MyPlugin : IPlugin
{
    // Stable for the life of the plugin. It keys configuration, settings and
    // dependency declarations, so generate it once and never change it.
    public Guid ID { get; } = new("1a2b3c4d-0000-0000-0000-000000000000");

    public string Name => "My Plugin";

    public string Description => "Does a useful thing.";

    // Absolute resource names, assembly name included. Both optional.
    public string? EmbeddedThumbnailResourceName => "MyPlugin.assets.Thumbnail.png";

    public string? EmbeddedIconResourceName => "MyPlugin.assets.Icon.png";

    public IReadOnlyList<PluginPage> GetPages() =>
    [
        new() { Name = "My Plugin", Url = "/webui/my-plugin" },
    ];

    public IReadOnlyList<PluginFeature> GetFeatures() =>
    [
        new()
        {
            Name = "my-sync",
            Version = new(1, 2, 0),
            Visibility = PluginFeatureVisibility.Authenticated,
            Metadata = JObject.FromObject(new { supportsBackfill = true }),
        },
    ];
}
```

`ID` and `Name` are the only required members; the rest have defaults. The
class needs a public parameterless constructor and takes its services in
`Setup(IServiceProvider)`; see the [plugin overview](../README.md).

### Pages

A `PluginPage` is a link the Web UI offers the user: a `Name`, a relative or
absolute `Url`, and `CanEmbed` (default `true`) which decides whether the page
is shown in an iframe or opened in a new window. Set it to `false` for anything
that sets frame-busting headers or needs its own top-level origin.

`Visibility` (a `PluginPageVisibility`, default `Admin`) says who the link is
offered to: `Admin` for administrators only, `Authenticated` for every user. It
only decides who is shown the link, so the page and the routes behind it must
still check the caller themselves.

The list is de-duplicated by `Name` and then by `Url`, first one wins, so two
pages sharing either lose one of them. Each surviving page becomes a
`LocalPluginPage` whose `ID` is a deterministic UUIDv5 of the URL within your
plugin's ID: stable across restarts, and it changes when you change the URL.

### Features

A `PluginFeature` tells clients what the server can do, so a client can turn UI
on without sniffing for endpoints. `GetFeatures()` is called every time a client
asks, so leave out a feature the current configuration cannot deliver.

- **`Name`** must be lowercase kebab-case and at most 64 characters, so it can
  go straight into a URL. It is unique per plugin, and identity is the pair of
  your plugin ID and this name.
- **`Version`** defaults to `1.0.0`. Bump the major on a breaking change,
  including a change to the shape of `Metadata`, and the minor on an addition.
  Only major, minor and patch are advertised.
- **`Visibility`** is `Anonymous`, `Authenticated` (the default) or `Admin`, and
  each level includes the ones below it.
- **`Metadata`** is an optional `JObject` of parameters, advertised at the same
  visibility as the feature. Never put anything in the metadata of an
  `Anonymous` feature that an unauthenticated caller should not read.

Anything invalid is dropped rather than raised: a null or malformed name, a null
version, an undefined visibility, or a second feature reusing a name already
taken. `PluginFeature.IsValid(feature, out var error)` is public, so you can
check your own before returning them.

### The two registration hooks

`IPluginServiceRegistration` and `IPluginApplicationRegistration` each declare a
single `static abstract RegisterServices` method, taking an `IServiceCollection`
or an `IApplicationBuilder` alongside `IApplicationPaths`. Each is taken from
the first exported type implementing it. What belongs in each is in the
[plugin overview](../README.md#where-dependencies-go-instead).

---

## `IApplicationPaths`

Every directory the server uses, resolved for the current install. Inject it, or
take the one handed to `RegisterServices`, rather than building paths from
`AppContext.BaseDirectory`: the user can move the data directory.

| Property | Directory |
|---|---|
| `ApplicationPath` | The executable's parent directory. |
| `DataPath` | The data directory, the root of everything writable. |
| `ConfigurationsPath` | Configuration files, `configuration`. |
| `PluginsPath` | Installed plugins, `plugins`. |
| `DatabasePath` | Databases, `data`: the plugins' own, one folder per plugin ID. |
| `CachePath` | Caches anyone may empty at any time, `cache`, one folder per plugin ID. |
| `ImagesPath` | The image cache. |
| `StreamCachePath` | Transcode and rendition cache, `transcodes`. |
| `ThemesPath` | Web UI themes, `themes`. |
| `LogsPath` | Log files, `logs`. |

The folder names are relative to `DataPath`. What goes where:

- **`plugins`** holds installed plugins and nothing else. An update or an
  uninstall replaces or removes a plugin's folder, so a plugin never writes
  anything of its own there.
- **`configuration/<plugin-id>`** holds a plugin's configuration files; the
  server writes them through `ConfigurationProvider<T>`.
- **`data/<plugin-id>`** holds what a plugin cannot fetch again: its databases
  and any other state. The server copies it with its own database backups.
- **`cache/<plugin-id>`** holds what a plugin can fetch or build again. Backups
  leave it out, and the user may empty it.

The core's own database stays wherever the database settings put it; `data` is
for the databases that are new. `PluginPaths<TPlugin>` below hands a plugin its
own three folders.

A `PackageImageInfo` path may contain `%PluginsPath%` or `%ApplicationPaths%`,
which `GetStream(IApplicationPaths)` expands.

### Thumbnail and icon

Both images are optional. The **thumbnail** is wide, shown where there is room;
the **icon** is square, shown beside the plugin's name. The server neither crops
nor scales them, so keep the icon readable at 24 pixels. A file on disk wins
over an embedded resource:

| | in a plugin directory | as a loose dll |
|---|---|---|
| thumbnail | `thumbnail.*` | `<dll name>.thumbnail.*` |
| icon | `icon.*` | `<dll name>.icon.*` |

An embedded resource must be rooted in the plugin's assembly name, and is
written out beside the plugin the first time it is read. The simplest way is
the project's `PluginIcon` and `PluginThumbnail` properties, which
`Shoko.BuildTools.Targets` embeds and names for the server; see
[Plugin images](../../Shoko.BuildTools/README.md#plugin-images). Otherwise
`EmbeddedThumbnailResourceName` and `EmbeddedIconResourceName` name them, and
the stamped names win when both are there. Any format the image
system takes is accepted: PNG, JPEG, WebP, GIF, BMP, TIFF and SVG.

They are served from `/api/v3/Plugin/{pluginID}/Thumbnail` and
`/api/v3/Plugin/{pluginID}/Icon`, and from the same two paths under a version.

---

## `PluginPaths<TPlugin>`

The directories one plugin uses. Inject `PluginPaths<MyPlugin>`; there is
nothing to register.

```csharp
public class MyCache(PluginPaths<MyPlugin> paths)
{
    public string ThumbnailFile(int id)
        => paths.GetCacheFile(Path.Join("thumbnails", $"{id}.jpg"));
}
```

It has the same property names as `IApplicationPaths`. Three are the plugin's
own, named by its ID and created the first time they are read:
`ConfigurationsPath` (`configuration/<plugin-id>`), `DatabasePath`
(`data/<plugin-id>`) and `CachePath` (`cache/<plugin-id>`). `ApplicationPath`,
`DataPath`, `ImagesPath`, `StreamCachePath`, `ThemesPath` and
`LogsPath` are the server's. There is no `PluginsPath`: `InstallPath` is the
plugin's own install folder, or the folder holding its dll when it is a single
file, and a plugin only reads from it. `PluginID` is the plugin's ID.

`GetDatabaseFile(relativePath)` and `GetCacheFile(relativePath)` resolve a file
inside the plugin's database or cache folder, creating the folder the file sits
in, and refuse a rooted path or one that leaves the folder.

Resolving it for a type that is not a loaded plugin throws
`InvalidOperationException`.

---

## A database of your own

A plugin that keeps data of its own gets a database the server looks after: a
SQLite file under `DatabasePath`, or tables in the server's own MySQL or SQL
Server database when the plugin ships migrations for it. The server migrates
it right after its own database, backs it up, and removes it with the plugin
when the user asks.

### Registering it

Write an Entity Framework Core `DbContext` that takes
`DbContextOptions<TContext>`, and register it from `RegisterServices`:

```csharp
public class NotesContext(DbContextOptions<NotesContext> options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();
}

public class Plugin : IPlugin, IPluginServiceRegistration
{
    public static void RegisterServices(IServiceCollection services, IApplicationPaths applicationPaths)
        => services.AddPluginDbContext<Plugin, NotesContext>("notes");
}
```

The name is the file name without its extension, unique within the plugin; a
new name is a new, empty database. The server configures the context: registered
like this it is SQLite in WAL mode, in `data/<plugin-id>/notes.db3`, whatever
the server itself runs on. Never call `UseSqlite` or another provider method.

Inject `IDbContextFactory<NotesContext>` into singletons and hosted services,
and create a context per unit of work. A scoped service can take
`NotesContext` itself. Neither hands out a context before the server has
migrated the database (see [when they run](#when-they-run-and-when-one-fails)).

### On the server's MySQL or SQL Server database

Migrations are generated for one provider: a SQLite migration carries SQLite
column types and annotations that MySQL and SQL Server refuse. So each server
gets a context of its own, derived from yours, with its own migrations, and
the registration names them:

```csharp
public class MySqlNotesContext(DbContextOptions<NotesContext> options) : NotesContext(options);

public class SqlServerNotesContext(DbContextOptions<NotesContext> options) : NotesContext(options);

services.AddPluginDbContext<Plugin, NotesContext>("notes", options => options
    .WithMySqlMigrations<MySqlNotesContext>()
    .WithSqlServerMigrations<SqlServerNotesContext>());
```

A derived context adds nothing to the model. It takes your context's options,
as above, or its own `DbContextOptions<MySqlNotesContext>` handed to a
`protected NotesContext(DbContextOptions options)` constructor. `NotesContext`
keeps the SQLite migrations. Name only the servers you have migrations for.

By default every plugin database is a SQLite file, whatever the server itself
runs on. An admin can turn on `Database.UseMainDatabaseForPlugins`
(`DB_PLUGINS_IN_MAIN_DATABASE`), an advanced and experimental option, to place
them in the server's database instead. With it on, while the server runs on
MySQL (MariaDB included) or SQL Server and you named a context for it, the
database lives in the server's own database, through its connection. Every table, constraint and sequence, the migrations history
included, gets a prefix of the plugin and the database, `p<8 hex>_<6 hex>_`
(`p1a2b3c4d_9f8e7d_Notes`); index names stay as they are. Your code sees none
of it: the server renames the tables in the model and in each migration, and
`IDbContextFactory<NotesContext>` and `NotesContext` hand out the server's
context. Without a context for that server, the database stays in its SQLite
file, and the log says so.

Data is never moved between them: a database that follows the server onto MySQL
starts empty there, and a SQLite file left from before is only reported. The
same goes the other way, when the option is turned off again.

For the migrations of a server context:

- no `HasDefaultSchema` or `ToTable(name, schema)`; a migration that creates or
  drops a schema is refused, as it could reach the server's own;
- `migrationBuilder.Sql` runs as written, unprefixed, so leave table names out
  of it, or keep it to SQLite;
- what the generated MySQL migration sets on the database itself, its
  character set, is dropped: the database is the server's, not yours;
- a table name longer than the server allows (64 on MySQL, 128 on SQL Server)
  once prefixed keeps its start and ends in a hash, so keep them short.

### Packages

The server already loads Entity Framework Core and its SQLite, MySQL and SQL
Server providers (the queue uses them), and a plugin shares the server's
assemblies, so reference them for compiling only:

```xml
<PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="10.0.12" ExcludeAssets="runtime;native" PrivateAssets="all" />
<!-- Only with migrations for the servers: -->
<PackageReference Include="Microting.EntityFrameworkCore.MySql" Version="10.0.11" ExcludeAssets="runtime" PrivateAssets="all" />
<PackageReference Include="Microsoft.EntityFrameworkCore.SqlServer" Version="10.0.12" ExcludeAssets="runtime;native" PrivateAssets="all" />
```

Use the server's versions: a plugin built against a newer one fails to load
its context. A plugin referencing `Shoko.QueueProcessor` (with
`ExcludeAssets="runtime;native"`) gets these through it and can skip them.

### Migrations

`dotnet ef` needs the assemblies your plugin leaves out, so give it a small
design project next to the plugin, which is never shipped:

```xml
<!-- design/MyPlugin.Design.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../plugin/MyPlugin.csproj" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="10.0.12" />
    <PackageReference Include="Microting.EntityFrameworkCore.MySql" Version="10.0.11" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.SqlServer" Version="10.0.12" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="10.0.12" PrivateAssets="all" />
  </ItemGroup>
</Project>
```

```csharp
// design/DesignTimeFactory.cs, one factory per context
public class NotesContextFactory : IDesignTimeDbContextFactory<NotesContext>
{
    public NotesContext CreateDbContext(string[] args)
        => new(new DbContextOptionsBuilder<NotesContext>().UseSqlite("Data Source=design-time.db3").Options);
}

public class MySqlNotesContextFactory : IDesignTimeDbContextFactory<MySqlNotesContext>
{
    // No server is needed; the version only picks the SQL the migrations are written for.
    public MySqlNotesContext CreateDbContext(string[] args)
        => new(new DbContextOptionsBuilder<NotesContext>().UseMySql("Server=localhost", new MySqlServerVersion(new Version(8, 0))).Options);
}

public class SqlServerNotesContextFactory : IDesignTimeDbContextFactory<SqlServerNotesContext>
{
    public SqlServerNotesContext CreateDbContext(string[] args)
        => new(new DbContextOptionsBuilder<NotesContext>().UseSqlServer("Server=localhost").Options);
}

public static class Program
{
    public static void Main() { }
}
```

Then add each migration to the plugin project, once per context, each into
its own folder:

```sh
dotnet tool install --global dotnet-ef --version 10.0.12
dotnet ef migrations add CreateNotes --project plugin --startup-project design --context NotesContext -o Migrations/Sqlite
dotnet ef migrations add CreateNotes --project plugin --startup-project design --context MySqlNotesContext -o Migrations/MySql
dotnet ef migrations add CreateNotes --project plugin --startup-project design --context SqlServerNotesContext -o Migrations/SqlServer
```

A plugin referencing `Shoko.QueueProcessor` needs it in the design project as
well, as a plain reference without `ExcludeAssets`, or `dotnet ef` fails to
load the plugin's assembly:

```xml
<!-- The same version the plugin references. -->
<PackageReference Include="Shoko.QueueProcessor" Version="6.0.0" />
```

The migrations, designer files and model snapshots go in the plugin; the design
project only runs the tool. Never edit a migration a release has shipped; add
another, for every context.

### When they run, and when one fails

The server applies every plugin database's pending migrations in its late
start, right after its own database's schema steps and data fixes and before
`AboutToStart`, one migration at a time, in the order the plugins registered
their databases. After a first-run setup that is the backend the setup picked.
Each copy and migration shows as a start-up message, such as
`Migrating plugin database <plugin>/notes: 20260901000000_CreateNotes (1/2)...`.

Until then `IDbContextFactory<NotesContext>` and an injected `NotesContext`
throw `InvalidOperationException` rather than wait, since `IPlugin.Setup`,
`IPlugin.Ready` and every hosted service's `StartAsync` run before the
migrations, where a wait would never end. Use a database from `AboutToStart`
on: in an `AboutToStart` or `Started` handler, after `WaitForStartupAsync()`,
or from a queue job marked `[DatabaseRequired]`.

Before a database's first pending migration, the server copies it (the backup
folder follows the database backup setting) and keeps the newest three copies:

- SQLite: the file, to
  `DatabaseBackup/plugin-databases/<plugin-id>/<name>_<yyyyMMddHHmmss>.db3`;
- MySQL: the plugin database's tables, structure and rows, as a SQL dump that
  recreates them, to `…/<name>_<yyyyMMddHHmmss>.sql`, since MySQL cannot roll
  back a migration's schema changes;
- SQL Server: nothing. Each migration runs in a transaction, so a failed one
  leaves the tables as they were, and the server's own backups hold them.

A new database, with nothing in it yet, is not copied.

A failed migration stops the server's start-up and the databases stay closed.
The process stays up, every endpoint not marked `[InitFriendly]` answers `503`,
and the start-up message names the plugin, context, migration and error, and
says how to recover:

- SQLite: stop the server and copy the copy it names over the database file,
  then fix the plugin;
- MySQL: stop the server, drop the tables with the database's prefix, which
  the message names, and load the dump it names into the server's database;
- SQL Server: the failed migration was rolled back; restore a backup of the
  server's database to go further back;
- or, on any of them, disable the plugin and restart. The plugin API
  (`PATCH /api/v3/Plugin/{id}`, or `PUT` with `IsEnabled: false`) stays open
  while the start-up has failed, and so does `POST /api/v3/Init/Restart` where
  restarting is allowed. Without the API, set the plugin's dll name to `false`
  under `Plugins.EnabledPlugins` in `settings-server.json`, which is what the
  API writes.

The migrations that ran before the failing one stay applied.

### Backups and uninstalling

When the server backs up its own database before upgrading it, it copies every
folder under `data` next to that backup, as `<backup>.plugin-data`. Caches are
left out. On MySQL and SQL Server the plugin tables are in the server's
database, so its backup holds them already.

`IPluginManager.UninstallPlugin(pluginInfo, purgeData: true)`, or
`purgeData=true` on the uninstall endpoints (admins only), removes the plugin's
database and cache folders, and on MySQL and SQL Server drops every table with
its prefix. It happens on the next start, since the plugin is still running
until then, and tables that could not be dropped are tried again the start
after. The endpoints refuse it with `403` during setup or after a failed
start-up, when callers are let in without an API key. It is skipped while
another installed version still uses the data, as are purging the configuration
and dropping the plugin's enabled state, and taken back if the plugin is
installed again before the restart.

---

## Telemetry

When an admin turns on the OpenTelemetry export, the server also exports what a
plugin reports through .NET's own `ActivitySource` and `Meter`, so a plugin
needs nothing from Shoko for it:

- Name the source and the meter after your assembly, or after a name under
  it: `new ActivitySource("MyPlugin")`, `new Meter("MyPlugin.Queue")`.
  Anything else is not exported, names under the core's own (`Shoko.Server`,
  `Shoko.QueueProcessor`) included.
- Check `ActivitySource.HasListeners()` (or `Instrument.Enabled`) before work
  done only for a span or a measurement; both are `false` while nothing is
  exported.
- Keep secrets, file paths and people's details out of names and tags. The
  server hides secrets in URLs and statements, but not in what you add.
- A span you start inside a request or a queue job nests under it, and its
  sampling follows the server's settings.

---

## Third-party notices

The server lists the licences of every third-party package it ships, the core's
and each loaded plugin's, for signed-in users (`GET /api/v3/ThirdPartyNotice`,
with the texts by key from `GET /api/v3/ThirdPartyNotice/Text?key=…`). A plugin
built with `Shoko.BuildTools.Targets` needs nothing more: every build writes
`third-party-notices.json.br` next to the assembly, which the server finds in the
plugin's folder. A plugin built another way can write the file itself; the format
is in the [build tools guide](../../Shoko.BuildTools/README.md#third-party-notices).

A package whose licence the build cannot read fails CI. Set it by hand in the
project:

```xml
<ItemGroup>
  <ThirdPartyNoticeOverride Include="Some.Package" License="MIT" TextFile="licenses/some-package.txt" />
  <ThirdPartyNotice Include="Some Font" License="OFL-1.1" TextFile="fonts/OFL.txt" />
</ItemGroup>
```

`IThirdPartyNoticeService` reads the same notices: `GetSections()` gives one
`ThirdPartyNoticeSection` per plugin, the core first, each headed by the plugin's
own licence (`Project`), and `GetText(key)` a licence or notice text.

---

## `IPluginManager`

The registry of what is installed, loaded and exported. A plugin mostly uses it
to learn about itself and whether some other plugin is around.

```csharp
public class MyService(IPluginManager pluginManager)
{
    public void LogWhoIAm()
    {
        if (pluginManager.GetPluginInfo<MyPlugin>() is { } me)
            logger.LogInformation("{Name} {Version}", me.Name, me.Version);

        // Optional interop: only light up if the other plugin is actually loaded.
        if (pluginManager.GetPluginInfo(OtherPluginIds.Something) is { IsActive: true })
            EnableTheIntegration();
    }
}
```

### Plugin info

`GetPluginInfos()` lists everything registered. `GetPluginInfos(Guid)` returns
every registered version of one plugin, while the singular lookups return the
active version (or the highest, when none is active):
`GetPluginInfo(Guid, Version?)`, `GetPluginInfo(IPlugin)`,
`GetPluginInfo<TPlugin>()`, `GetPluginInfo(Type)` and `GetPluginInfo(Assembly)`.

`LocalPluginInfo` is the answer to all of them. Its state flags:

| Flag | Meaning |
|---|---|
| `IsInstalled` | Still on disk, i.e. not uninstalled during this session. |
| `IsEnabled` | Enabled for this session **or the next one**. |
| `IsActive` | Actually loaded right now. Implies `Plugin` and `PluginType` are non-null. |
| `IsPinned` | The version is pinned against automatic upgrades. |
| `IsKept` | A `.keep` file protects the version from `PurgeInactivePluginVersions`. |
| `CanLoad` | Loadable by this runtime: assemblies present, ABI compatible, dependencies satisfied. When it is not, `CannotLoadReason` says why, if known. |
| `RestartPending` | A restart would change whether it is loaded: enabled, not loaded and loadable, or disabled but still loaded. An enabled plugin that cannot load is not waiting on a restart. The server-wide view is the single `PluginState` reason in `ISystemService.RestartReasons`, which follows the same rule. |
| `CanUninstall` | Removable by the user. |

It also carries `Version`, `Authors`, `RepositoryUrl`, `HomepageUrl`,
`DocsUrl`, `IssuesUrl`, `Tags`,
`Thumbnail` and `Icon`, `InstalledAt`/`UninstalledAt`, `LoadOrder`
(dependencies always ahead of their dependents), the `ContainingDirectory`
(`null` for a loose dll), the `DLLs` and `Types` of the assembly, the declared
`Dependencies`, and the resolved `Plugin` instance with its `PluginType`,
`ServiceRegistrationType` and `ApplicationRegistrationType`. `GetPages()` and
`GetFeatures()` on it return the validated `LocalPluginPage` and
`LocalPluginFeature` forms.

### Types and exports

`GetTypes<T>()` returns every type across all loaded plugins assignable to `T`,
and the `IPlugin` overload narrows that to one plugin. `GetExports<T>()` and its
per-plugin overload do the same and then instantiate each type through
`ActivatorUtilities.GetServiceOrCreateInstance`, so constructor injection works
and a type that fails to construct is logged and skipped rather than throwing.
`GetExport<T>(Type)` does one type, and returns `null` when it is not assignable
to `T`.

**`GetExports<T>()` hands you a *new* instance for any type not registered in
DI**, not the one the core holds. To share one object with the core, register
the concrete type as a singleton; see
[Contracts the server discovers for you](../README.md#contracts-the-server-discovers-for-you).

`GetService` and `GetRequiredService` are a service-locator escape hatch over
the root container, for code that cannot take constructor injection.

### Compatibility

`AbstractionVersion` is the ABI the running server exposes, `RuntimeIdentifier`
is its platform, and `IPluginManager.AnyRuntimeIdentifier` (`"any"`) is the
wildcard a platform-neutral package declares.
`IsAbiAndRuntimeCompatible(version, runtimeIdentifier)` answers whether a given
pair could be loaded here, which is what the package layer uses to filter
release archives.

### Lifecycle management, and what not to call

`EnablePlugin`, `DisablePlugin`, `PinPlugin`, `UnpinPlugin`, `KeepPlugin`,
`UnkeepPlugin` and
`UninstallPlugin(pluginInfo, purgeConfiguration, purgeData)` each return the
updated `LocalPluginInfo`. They are for a management UI, not a plugin managing
itself:

- **They take effect from the next session.** Enabling does not load anything
  now, disabling does not unload anything now, and an uninstalled plugin stays
  active until restart. Watch `RestartPending`, or the `PluginState` reason
  in `ISystemService.RestartReasons`, which stands while any plugin's next
  start would load a different version, or none.
- **Enabling pins**, if the version is not the latest; disabling unpins.
- The built-in core plugin cannot be toggled or uninstalled.

`UninstallPlugin` surfaces an `IOException` when the plugin's files cannot be
removed from disk. `LoadFromPath(string)` loads plugin info from a path inside
the user plugin directory, and fails for anything outside it.

`PluginInstalled` and `PluginUninstalled` are raised with a
`PluginInstallationEventArgs` carrying the `Plugin` and `OccurredAt`.
`PluginEnabled` and `PluginDisabled` are raised with a `PluginToggledEventArgs`
of the same shape, and only when the state changed: toggling a plugin to the
state it is already in raises nothing. Enabling one version disables the
others, so that call raises `PluginDisabled` for each version it turned off
before the `PluginEnabled` of the one asked for. All four are raised off the
calling thread, and carry `Actor`, the API token of whoever made the change,
or `null` for the system.

---

## `IPluginPackageManager`

Packages are the distribution layer: repositories serve manifests, a manifest
lists releases, and a release lists per-runtime archives.

```
PackageRepositoryInfo  a feed, with its own StaleTime and LastFetchedAt
   └─ PackageManifestInfo   one package: id, name, overview, authors, tags, thumbnail, icon
        └─ PackageReleaseInfo   one version: channel, release notes, dependencies
             └─ PackageArchiveInfo   one build: runtime id, ABI version, url, checksum

PackageInfo  = repository + manifest + release + archive (+ the local plugin, if installed)
```

**Repositories.** `ListPackageRepositories()`,
`AddPackageRepository(PackageRepositoryData)`,
`RemovePackageRepository(PackageRepositoryInfo)`,
`EnablePackageRepository(repository)`, `DisablePackageRepository(repository)`,
`SyncPackageRepository(repository, forceSync)` and
`SyncAllPackageRepositories(forceSync)`. The server adds the repositories it
ships with once, so one an admin removed stays removed;
`RestoreDefaultPackageRepositories()` adds the missing ones back. A disabled
repository (`IsEnabled`) is kept with what it last synced, but it is not synced
and its packages are not offered. A sync is skipped when the cached copy
is younger than the repository's `StaleTime` (falling back to
`DefaultRepositoryStaleTime`), which is what `forceSync` overrides.

**Discovery.** `GetAvailablePackageManifests(allowSync, forceSyncNow)` returns
the manifests, and `FilterPackageManifests(manifests, onlyCompatible, onlyLatest)`
flattens them into `PackageInfo` entries, by default dropping releases this
server could not load and keeping only the newest per package.
`GetLocalPackages()` and `GetInstalledPackages()` cover what is already here.

**Installing and updating.** `InstallPackage(packageInfo)` installs one package
on its own and returns the resulting `LocalPluginInfo`, or `null`. To bring its
dependencies along, plan first: `PlanInstall(packageInfo, includeOptional)`
returns a `PackageInstallPlan` (see
[Dependencies](#installing-with-dependencies)), and `InstallPackages(plan)`
carries it out. `GetAvailableUpdates(...)` reports
`PackageUpdateInfo` entries pairing `Current` with `Latest`, optionally
including inactive and pinned plugins. `CheckForUpdates` runs the check now,
`ScheduleCheckForUpdates` queues it, and both can force a sync and perform the
upgrade. `IsAutoUpgradeEnabled`, `DefaultRepositoryStaleTime` and
`InactivePluginVersionRetention` are the settings behind the automatic
behaviour; when the check runs on its own is up to the triggers of the "Check
Plugin Updates" scheduled action.

`IsUpgradeOnStartEnabled` (on by default, independent of
`IsAutoUpgradeEnabled`) has the server install upgrades while it starts, before
any plugin loads, so they apply without a restart. Each enabled plugin gets the
newest release above its installed version that has an archive built for this
server's ABI and runtime, which also repairs a plugin left behind by a contract
change in the server. Plugins with a pinned version are left alone, and the
step is skipped when the plugins folder is read-only, a stale repository cannot
be reached, or it takes longer than 90 seconds. Before it looks, it fetches
each repository fetched longer than `RepositoryStaleTimeOnStart` ago (5
minutes by default). The older version stays installed. A new version that fails at start fails like any plugin, so the
admin can see why and decide; nothing falls back on its own.

`SkipBundledPluginUpgrades` (off by default) has both automatic upgrades, on
start and while running, leave the plugins the server ships alone, so they only
change with the server. Installing a release by hand still works.

A version built for a newer server is not a mismatch, only one this server
cannot load yet: the older version keeps loading in its place, and the newer
one loads once the server is upgraded. Only installing by hand picks such a
release; automatic upgrades, on start or while running, never do.

A version built for a contract this server never loads, the legacy
`Shoko.Plugin.Abstractions` or an older major version of `Shoko.Abstractions`,
fails the start like any plugin that cannot load, so the admin decides: disable
or uninstall it, or install a version built for this server. A legacy plugin
has no ID of its own, so an installed build of the same assembly for this
server replaces it, and installing that build is enough.

**Cleaning up.** An update leaves the older versions installed beside the new
one. `PurgeInactivePluginVersions(retention)` marks for removal on the next
start the inactive versions of each plugin with an active version, keeping the
plugin's configuration and data. The "Purge Inactive Plugin Versions" scheduled
action runs it daily with `InactivePluginVersionRetention` (30 days by default).
Zero removes them at the next run; a negative retention throws.

- An older version goes once the retention has passed since the first newer
  version was installed. The time counts from that install, not from the
  restart that activated the newer version, so an old version can go right away
  when the restart came long after the update.
- A newer version goes once the retention has passed since its own install, but
  only while the active version is pinned. Otherwise it is a pending update and
  stays.
- Active, pinned and kept versions, and versions that cannot be uninstalled,
  always stay.

The install time is `InstalledAt`, the last-write time of the version's main
DLL. The package manager stamps it with the time of the install after
extracting a package, while a manually copied plugin keeps whatever time the
copy gave the file. A DLL copied on 2001-09-21 by a tool that keeps its
2001-03-01 time counts as installed on 2001-03-01.

A `.keep` file in a version's directory, or `<name>.keep` next to a single-DLL
plugin, protects that version from the purge (`IsKept`). `KeepPlugin` and
`UnkeepPlugin` write and delete it, and an admin may also create it by hand.
Unlike pinning, it does not make the version the active one, and the version
can still be uninstalled, which removes the file with it.

A plugin the server ships, in its own `plugins` folder, cannot be uninstalled.
An upgrade of one is installed beside it, and the next server release usually
ships that same version. The server's copy wins a tie between equal versions,
and at start the installed copy of a version the server ships is removed,
unless it is pinned or kept. An older installed copy goes through the purge
like any inactive version.

### Installing with dependencies

`PlanInstall(packageInfo, includeOptional)` works out what installing a package
takes, without downloading anything. Each required dependency is satisfied by
an installed version in its range, loaded or not, and otherwise by the newest
release in its range with an archive this server can load. When two
repositories list the same version, the dependent's own repository wins. The
dependencies of what it picks are planned in turn.

The `PackageInstallPlan` lists the `Steps`, dependencies first and the package
asked for last, each with the plugins needing it (`RequiredBy`). `Problems`
says why it cannot be carried out, and `CanInstall` is `true` when there are
none:

- a dependency in no enabled repository, or with no release in range this
  server can load;
- an installed dependency pinned at a version outside the range, or disabled;
- two plugins in the plan needing ranges of one plugin that do not overlap;
- a dependency cycle.

Optional dependencies are left out unless `includeOptional` is set, and the
ones left out are listed in `OptionalDependencies`, with the package that would
be installed for each.

`InstallPackages(plan)` carries a plan out, all or nothing: if one package
fails, the versions the call installed are uninstalled again.

Automatic upgrades, on start and while running, follow the same rules. An
upgrade a plugin depending on it does not accept (its version range) is held
back, and a release needing plugins the old one did not installs them with it,
or is skipped when they cannot be installed.

### Plugins installed as dependencies

A version installed for another plugin is marked with a `.dependency` file in
its directory, or `<name>.dependency` next to a single-DLL plugin
(`LocalPluginInfo.IsDependency`). The file holds which plugins needed it and
when, for the record; only whether it exists matters. A plugin is installed as
a dependency while every installed version is marked
(`IPluginManager.IsInstalledAsDependency`), so one version installed on purpose
makes the whole plugin one installed on purpose. Plugins installed before the
marker existed, copied in by hand, or shipped with the server have no marker.

Whether an install marks the new version:

| Installed by | Marked when |
|---|---|
| `InstallPackage`, or the package a plan was made for | Never |
| A plan, as a dependency | The plugin is not installed yet, or every installed version is marked |
| An automatic upgrade | Every installed version is marked |

`MarkAsDependency` and `UnmarkAsDependency` change the mark of one version, as
pinning does, and an admin may create or delete the file by hand.

A plugin installed as a dependency has no enabled state of its own
(`LocalPluginInfo.IsEnabledOnDemand`): it is enabled while an enabled plugin
depends on it, required or optional, directly or through other dependencies.
Disabling the plugin that needs it disables it too. Enabling or disabling it
gives it a state of its own, which then wins.

A plugin installed as a dependency that no plugin installed on purpose needs is
an orphan. `IPluginManager.GetOrphanedPlugins()` lists them and
`UninstallOrphanedPlugins(pluginIDs)` uninstalls them, apart from their pinned
and kept versions. Uninstalling a plugin through the API uninstalls the orphans
it leaves behind with it, unless asked not to.

A **meta plugin** is a plugin with no code of its own, which only brings in the
plugins it depends on. `Shoko.BuildTools.Targets` builds one from a project
setting `PluginGenerateClass` with no other code; see the
[build tools guide](../../Shoko.BuildTools/README.md#generated-plugin-class).

**Events.** `PackageInstallationStarted` / `Completed` / `Failed`, and
`RepositorySyncStarted` / `Completed` / `Failed`. The two `Started` args carry a
settable `Cancel` flag, so a handler can veto an install or a sync;
`RepositorySyncStartedEventArgs` also exposes `ForceSync` and a `StaleTime` that
rejects a negative value. The `Failed` args carry a `Reason` string and the
`Exception`, which is `InvalidChecksumException` (with `ExpectedChecksum` and
`ActualChecksum`) when a downloaded archive does not match its manifest.

---

## `IPluginDependencyResolver`

Plugin-to-plugin dependencies. A `PluginDependency` is a target `PluginID`, a
`VersionRange` constraint (`">=1.0.0"`, `"^2.0.0"`, `"1.5.0"`) and an
`IsOptional` flag; a missing optional dependency warns instead of blocking.

`ResolveDependencies` takes either a `LocalPluginInfo` or a raw dependency list
and returns a `DependencyResolutionResult`: `CanResolve` for the overall answer,
`Dependencies` for the per-entry `ResolvedDependency` (each with `IsResolved`,
the matching `Plugin`, and a human-readable `Message` when it failed), and
`MissingDependencies` for the required ones that came up short. Each entry's
`State` (`DependencyState`) says why one is not resolved: `NotInstalled`,
`Disabled`, `VersionOutOfRange`, `MissingMembers` or `NotLoaded`. Resolved for
a `LocalPluginInfo`, it is what that plugin was given in the current session:
an optional dependency the start-up scan withheld, because its version is out
of range or it lacks types or members the plugin refers to, is not resolved,
with the scan's reason as `Message` and, for `MissingMembers`, those types and
members in `MissingMembers`. So a plugin reads why it was not given a
dependency with `ResolveDependencies(pluginManager.GetPluginInfo(myPlugin))`.
A raw dependency list has no plugin to answer for, and only says what is
installed and loaded.

`ValidateEnable(plugin)` returns the same result shape for the enable check,
which looks at the next start instead: a dependency counts when an installed
version in range is enabled, or enabled on demand.
`ValidateDisable(plugin)` returns the enabled plugins that depend on it, empty
when disabling is safe. `GetDependents(plugin)` returns the plugins that depend
on it, and `GetUninstallCascade(plugin)` the plugins that uninstalling that
version would leave without a version they require, transitively, excluding
the plugin itself: uninstalling an older version while one in range stays takes
none. `IsVersionSatisfied(versionRange, candidate)` is the range check on its
own.

Resolution only ever considers the plugins loaded in this run, so the answers
change as the user installs and removes things. To plan an install, use
`IPluginPackageManager.PlanInstall`, which counts installed versions that are
not loaded yet.

### Libraries and load contexts

Each plugin loads in a load context of its own, so the libraries it ships are
its own: two plugins can bundle two versions of the same package (say, two
JavaScript engines) and each runs with its own. An assembly is looked for in
this order:

1. **The server's.** Every assembly the server ships (the framework,
   `Shoko.Abstractions`, `Newtonsoft.Json`, EF Core and the rest) is shared, so
   reference those with `ExcludeAssets="runtime"`; a copy you ship is never
   used.
2. **What your dependencies export.** A plugin you depend on (a
   `PluginDependency`, optional or not, directly or through another) exports
   its own code: its main assembly and the projects it was built with, as its
   `.deps.json` lists them (`"type": "project"`). Those come from that plugin,
   so a contract it defines, such as its `*.Abstractions` package, is the same
   type on both sides, even when you ship a copy of it.
3. **Your own files**, through your `.deps.json`, or beside your DLL without
   one. The packages you ship are private to you.
4. **The packages your dependencies ship**, when you do not ship them.
5. **What any other loaded plugin exports**, as a last resort for a plugin
   that uses another's types without declaring the dependency.

So declare every plugin whose types you use as a dependency, and do not pass a
package's types between plugins unless one of them owns the package as a
project: two plugins shipping the same package each have their own copy, and
an object from one is not an instance of the other's type.

---

For writing the plugin itself, start at the [plugin overview](../README.md).
