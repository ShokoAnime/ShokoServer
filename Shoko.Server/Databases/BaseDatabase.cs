using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using NHibernate;
using NLog;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Internal;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;
using Shoko.Server.Services;
using Shoko.Server.Settings;

using Constants = Shoko.Server.Server.Constants;

#pragma warning disable CS0618
namespace Shoko.Server.Databases;

public abstract class BaseDatabase<T>(SystemService systemService) : IDatabase
{
    protected readonly SystemService SystemService = systemService;

    // ReSharper disable once StaticMemberInGenericType
    protected static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    // ReSharper disable once StaticMemberInGenericType
    private static string? _databaseBackupDirectoryPath;
    private static string DatabaseBackupDirectoryPath
    {
        get
        {
            if (_databaseBackupDirectoryPath != null)
                return _databaseBackupDirectoryPath;

            var dirPath = ISettingsProvider.Instance.GetSettings().Database.DatabaseBackupDirectory;
            if (string.IsNullOrWhiteSpace(dirPath))
                return _databaseBackupDirectoryPath = ApplicationPaths.StaticDataPath;

            return _databaseBackupDirectoryPath = Path.Combine(ApplicationPaths.StaticDataPath, dirPath);
        }
    }

    public abstract int RequiredVersion { get; }

    public string GetDatabaseBackupName(int version)
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        try
        {
            Directory.CreateDirectory(DatabaseBackupDirectoryPath);
        }
        catch
        {
            //ignored
        }

        var dateNow = DateTime.Now;
        var fname = settings.Database.Schema + "_" + version.ToString("D3") + "_" +
                    dateNow.Year.ToString("D4") + dateNow.Month.ToString("D2") +
                    dateNow.Day.ToString("D2") + dateNow.Hour.ToString("D2") +
                    dateNow.Minute.ToString("D2");
        return Path.Combine(DatabaseBackupDirectoryPath, fname);
    }


    protected abstract Tuple<bool, string?> ExecuteCommand(T connection, string command);
    protected abstract void Execute(T connection, string command);
    protected abstract long ExecuteScalar(T connection, string command);
    protected abstract List<object[]> ExecuteReader(T connection, string command);

    public abstract string GetConnectionString();

    /// <inheritdoc />
    public virtual string? GetUnsupportedServerReason()
        => null;

    public virtual bool TestConnection()
    {
        // For SQLite, we assume connection succeeds
        return true;
    }

    public abstract bool HasVersionsTable();
    public abstract string GetTestConnectionString();

    protected abstract void ConnectionWrapper(string connectionstring, Action<T> action);

    protected Dictionary<(string Version, string Revision), Versions> AllVersions { get; set; } = null!;
    protected List<DatabaseCommand> Fixes = new();


    public void Init()
    {
        try
        {
            AllVersions = HasVersionsTable() ? RepoFactory.Versions.GetAllByType(Constants.DatabaseTypeKey) : new Dictionary<(string, string), Versions>();
        }
        // A corrupt file is left to the start-up recovery, rather than taken for a new database.
        catch (Exception e) when (!SqliteCorruption.IsCorruption(e)) //First Time
        {
            Logger.Error(e, "There was an error setting up the database: {Message}", e);
            AllVersions = new Dictionary<(string, string), Versions>();
        }

        Fixes = new List<DatabaseCommand>();
    }

    protected void AddVersion(string version, string revision, string command)
    {
        var v = new Versions
        {
            VersionType = Constants.DatabaseTypeKey,
            VersionValue = version,
            VersionRevision = revision,
            VersionCommand = command,
            VersionProgram = SystemService.Version.Version.ToSemanticVersioningString(SystemService.Version.Channel),
        };
        RepoFactory.Versions.Save(v);

        AllVersions.Add((v.VersionValue, v.VersionRevision), v);
    }

    protected void ExecuteWithException(T connection, DatabaseCommand cmd)
    {
        var t = ExecuteCommand(connection, cmd);
        if (!t.Item1)
        {
            throw new DatabaseCommandException(t.Item2!, cmd);
        }
    }

    protected void ExecuteWithException(T connection, IEnumerable<DatabaseCommand> cmds)
    {
        cmds.ForEach(a => ExecuteWithException(connection, a));
    }

    public int GetDatabaseVersion()
    {
        if (AllVersions.Count == 0) return 0;
        return AllVersions.Keys.Select(a => int.Parse(a.Version)).Max();
    }

    public abstract ISessionFactory CreateSessionFactory();
    public abstract bool DatabaseAlreadyExists();
    public abstract void CreateDatabase();
    public abstract void CreateAndUpdateSchema();
    public abstract void BackupDatabase(string fullfilename);

    /// <inheritdoc />
    public abstract void Vacuum(IProgress<decimal>? progress = null, CancellationToken token = default);

    /// <summary>
    /// Every numbered step of the schema: the tables, the patches and the
    /// data fixes among them.
    /// </summary>
    protected abstract IEnumerable<DatabaseCommand> SchemaCommands { get; }

    /// <inheritdoc />
    public bool HasPendingSchemaSteps()
        => SchemaCommands.Any(command => command.Version is not 0 && command.Revision is not 0 &&
            !AllVersions.ContainsKey((command.Version.ToString(), command.Revision.ToString())));

    public abstract string Name { get; }

    internal void PreFillVersions(IEnumerable<DatabaseCommand> commands)
    {
        // Get first version. If the first patch has been fully run, return
        if (AllVersions.Count <= 1 || AllVersions.Count(a => a.Key.Version == "1") != 1) return;

        var v = AllVersions.FirstOrDefault().Value;
        var value = v.VersionValue;
        AllVersions.Clear();
        RepoFactory.Versions.Delete(v);
        var version = int.Parse(value);

        foreach (var dc in commands.Where(a => a.Version <= version))
        {
            AddVersion(dc.Version.ToString(), dc.Revision.ToString(), dc.CommandName);
        }
    }

    public void ExecuteDatabaseFixes()
    {
        foreach (var cmd in Fixes)
        {
            try
            {
                var message = cmd.CommandName;
                if (message.Length > 42)
                {
                    message = message.Substring(0, 42) + "...";
                }

                message = SystemService.StartupMessage =
                    $"Database - Applying Schema Patches...{cmd.Version}.{cmd.Revision} - {message}";
                Logger.Info($"Starting Server: {message}");
                SystemService.StartupMessage = message;

                cmd.DatabaseFix!();
                AddVersion(cmd.Version.ToString(), cmd.Revision.ToString(), cmd.CommandName);
            }
            catch (Exception e)
            {
                throw new DatabaseCommandException(e.ToString(), cmd);
            }
        }
    }

    public void AddFix(DatabaseCommand cmd)
    {
        Fixes.Add(cmd);
    }


    public Tuple<bool, string?> ExecuteCommand(T connection, DatabaseCommand cmd)
    {
        if (cmd.Version != 0 && cmd.Revision != 0 && AllVersions.ContainsKey((cmd.Version.ToString(), cmd.Revision.ToString())))
        {
            return new Tuple<bool, string?>(true, null);
        }

        Tuple<bool, string?> ret;

        var message = cmd.CommandName;
        if (message.Length > 42)
        {
            message = message.Substring(0, 42) + "...";
        }

        message = SystemService.StartupMessage = $"Database - Applying Schema Patches...{cmd.Version}.{cmd.Revision} - {message}";
        SystemService.StartupMessage = message;

        switch (cmd.Type)
        {
            case DatabaseCommandType.CodedCommand:
                ret = cmd.UpdateCommand!(connection!);
                break;
            case DatabaseCommandType.PostDatabaseFix:
                try
                {
                    AddFix(cmd);
                    ret = new Tuple<bool, string?>(true, null);
                }
                catch (Exception e)
                {
                    ret = new Tuple<bool, string?>(false, e.ToString());
                }

                break;
            default:
                ret = ExecuteCommand(connection, cmd.Command!);
                break;
        }

        if (cmd.Version != 0 && ret.Item1 && cmd.Type != DatabaseCommandType.PostDatabaseFix)
        {
            AddVersion(cmd.Version.ToString(), cmd.Revision.ToString(), cmd.CommandName);
        }

        return ret;
    }

    public void PopulateInitialData()
    {
        var message = "Database - Populating Data (Users)...";

        Logger.Info($"Starting Server: {message}");
        SystemService.StartupMessage = message;
        CreateInitialUsers();

        message = "Database - Populating Data (Group Filters)...";
        Logger.Info($"Starting Server: {message}");
        SystemService.StartupMessage = message;
        CreateInitialGroupFilters();

        message = "Database - Populating Data (Locked Group Filters)...";
        Logger.Info($"Starting Server: {message}");
        SystemService.StartupMessage = message;
        CreateOrVerifyLockedFilters();

        message = "Database - Populating Data (Rename Script)...";
        Logger.Info($"Starting Server: {message}");
        SystemService.StartupMessage = message;
        CreateInitialRenameScript();

        message = "Database - Populating Data (Custom Tags)...";
        Logger.Info($"Starting Server: {message}");
        SystemService.StartupMessage = message;
        CreateInitialCustomTags();
    }

    public void CreateOrVerifyLockedFilters()
    {
        RepoFactory.FilterPreset.CreateOrVerifyLockedFilters();
    }

    private void CreateInitialGroupFilters()
    {
        RepoFactory.FilterPreset.CreateInitialFilters();
    }

    private void CreateInitialUsers()
    {
        if (RepoFactory.ShokoUser.GetAll().Any())
        {
            return;
        }

        var settings = ISettingsProvider.Instance.GetSettings();

        var defaultPassword = settings.Database.DefaultUserPassword == ""
            ? ""
            : Digest.Hash(settings.Database.DefaultUserPassword);
        var defaultUser = new ShokoUser
        {
            HideCategories = string.Empty,
            IsAdmin = 1,
            IsAniDBUser = 1,
            Password = defaultPassword,
            Username = settings.Database.DefaultUserUsername
        };
        RepoFactory.ShokoUser.Save(defaultUser);
    }

    private void CreateInitialRenameScript()
    {
        if (RepoFactory.StoredRelocationPreset.GetAll().Any())
            return;

        var configurationService = ISystemService.StaticServices.GetRequiredService<IConfigurationService>();
        var relocationService = ISystemService.StaticServices.GetRequiredService<IVideoRelocationService>();
        // The bundled WebAOM plugin may be turned off, and the preset is made on a later start once it is on.
        if (relocationService.GetProviderInfo(WebAOMRenamerMigration.ProviderID) is not { } provider)
            return;

        var configuration = provider.ConfigurationInfo is null ? null : Encoding.UTF8.GetBytes(
            configurationService.Serialize(
                configurationService.New(provider.ConfigurationInfo)
            )
        );
        var preset = new StoredRelocationPreset
        {
            Name = "Default",
            Configuration = configuration,
            ProviderID = provider.ID,
        };

        RepoFactory.StoredRelocationPreset.Save(preset);
    }

    public void CreateInitialCustomTags()
    {
        try
        {
            // group filters

            if (RepoFactory.CustomTag.GetAll().Any())
            {
                return;
            }

            // Dropped
            var tag = new CustomTag
            {
                TagName = "Dropped",
                TagDescription = "Started watching this series, but have since dropped it"
            };
            RepoFactory.CustomTag.Save(tag);

            // Pinned
            tag = new CustomTag
            {
                TagName = "Pinned",
                TagDescription = "Pinned this series for whatever reason you like"
            };
            RepoFactory.CustomTag.Save(tag);

            // Ongoing
            tag = new CustomTag
            {
                TagName = "Ongoing",
                TagDescription = "This series does not have an end date"
            };
            RepoFactory.CustomTag.Save(tag);

            // Waiting for Series Completion
            tag = new CustomTag
            {
                TagName = "Waiting for Series Completion",
                TagDescription = "Will start watching this once this series is finished"
            };
            RepoFactory.CustomTag.Save(tag);

            // Waiting for Bluray Completion
            tag = new CustomTag
            {
                TagName = "Waiting for Blu-ray Completion",
                TagDescription = "Will start watching this once all episodes are available in Blu-Ray"
            };
            RepoFactory.CustomTag.Save(tag);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not Create Initial Custom Tags: " + ex);
        }
    }
}
