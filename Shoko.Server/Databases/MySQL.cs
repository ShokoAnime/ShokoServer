using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using FluentNHibernate.Cfg;
using FluentNHibernate.Cfg.Db;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using NHibernate;
using NHibernate.Driver.MySqlConnector;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Utilities;
using Shoko.Server.Databases.NHibernate;
using Shoko.Server.Repositories;
using Shoko.Server.Server;
using Shoko.Server.Services;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry.Database;

// ReSharper disable InconsistentNaming

#pragma warning disable CS0618
namespace Shoko.Server.Databases;

public class MySQL(SystemService systemService) : BaseDatabase<MySqlConnection>(systemService)
{
    public override string Name { get; } = "MySQL";

    private int? _requiredVersion;

    public override int RequiredVersion => _requiredVersion ??= _createVersionTable
        .Concat(_updateVersionTable)
        .Concat(_createTables)
        .Concat(_patchCommands)
        .Max(x => x.Version);

    /// <inheritdoc />
    protected override IEnumerable<DatabaseCommand> SchemaCommands => _createTables.Concat(_patchCommands);

    public override void BackupDatabase(string fileName)
    {
        fileName += ".sql";
        using var conn = new MySqlConnection(GetConnectionString());
        using var cmd = new MySqlCommand();
        using var mb = new MySqlBackup(cmd);
        cmd.CommandTimeout = 0;
        cmd.Connection = conn;
        conn.Open();
        mb.ExportToFile(fileName);
        conn.Close();
    }

    public override bool TestConnection()
        => FindConnectionError(ISettingsProvider.Instance.GetSettings().Database) is null;

    /// <summary>
    /// Connects to the server the database settings name, without opening the core's database.
    /// </summary>
    /// <param name="settings">The database settings.</param>
    /// <returns>Why the connection failed, or <c>null</c> when it succeeded.</returns>
    internal static string? FindConnectionError(DatabaseSettings settings)
    {
        try
        {
            using var conn = new MySqlConnection(GetTestConnectionString(settings));
            const string Sql = "select 1";
            var cmd = new MySqlCommand(Sql, conn);
            conn.Open();
            cmd.ExecuteScalar();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    protected override Tuple<bool, string?> ExecuteCommand(MySqlConnection connection, string command)
    {
        try
        {
            Execute(connection, command);
            return new Tuple<bool, string?>(true, null);
        }
        catch (Exception ex)
        {
            return new Tuple<bool, string?>(false, ex.ToString());
        }
    }

    protected override void Execute(MySqlConnection connection, string command)
    {
        using var cmd = new MySqlCommand(command, connection);
        cmd.CommandTimeout = 0;
        cmd.ExecuteNonQuery();
    }

    protected override long ExecuteScalar(MySqlConnection connection, string command)
    {
        using var cmd = new MySqlCommand(command, connection);
        cmd.CommandTimeout = 0;
        var result = cmd.ExecuteScalar();
        return long.Parse(result!.ToString()!);
    }

    protected override List<object[]> ExecuteReader(MySqlConnection connection, string command)
    {
        using var cmd = new MySqlCommand(command, connection);
        cmd.CommandTimeout = 0;
        using var reader = cmd.ExecuteReader();
        var rows = new List<object[]>();
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(values);
        }

        reader.Close();
        return rows;
    }

    /// <inheritdoc />
    public override string? GetUnsupportedServerReason()
    {
        string? reason = null;
        ConnectionWrapper(GetConnectionString(), conn => reason = GetUnsupportedServerReason(conn.ServerVersion));
        return reason;
    }

    /// <summary>
    /// Checks a server version string, as the server reports it, against the
    /// oldest versions with <c>JSON_TABLE</c>, which the schema steps use:
    /// MariaDB 10.6 and MySQL 8.0.4.
    /// </summary>
    /// <param name="serverVersion">The server's version string, e.g. <c>10.5.13-MariaDB-1:10.5.13+maria~focal</c>.</param>
    /// <returns>Why the server cannot be used, or <c>null</c> when it can.</returns>
    internal static string? GetUnsupportedServerReason(string serverVersion)
    {
        var isMariaDB = serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        // MariaDB used to put a fake MySQL version before its own.
        var trimmed = isMariaDB && serverVersion.StartsWith("5.5.5-") ? serverVersion[6..] : serverVersion;
        var match = Regex.Match(trimmed, @"^(\d+)\.(\d+)(?:\.(\d+))?");
        if (!match.Success)
            return null;

        var version = new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0);
        var (name, required) = isMariaDB ? ("MariaDB", new Version(10, 6, 0)) : ("MySQL", new Version(8, 0, 4));
        if (version >= required)
            return null;

        return $"{name} {version} is not supported. Shoko Server needs MariaDB 10.6 or newer, or MySQL 8.0.4 or newer. Upgrade the database server, then start Shoko Server again.";
    }

    protected override void ConnectionWrapper(string connectionString, Action<MySqlConnection> action)
    {
        using var conn = new MySqlConnection(connectionString);
        conn.Open();
        action(conn);
    }

    /// <inheritdoc />
    public override void Vacuum(IProgress<decimal>? progress = null, CancellationToken token = default)
        => ConnectionWrapper(GetConnectionString(), connection =>
        {
            var tables = ExecuteReader(connection, "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE';");
            var items = new ItemProgress(progress, tables.Count);
            items.Report(0);
            foreach (var table in tables)
            {
                token.ThrowIfCancellationRequested();
                Execute(connection, $"OPTIMIZE TABLE `{table[0]}`;");
                items.Increment();
            }
        });

    public override string GetConnectionString()
    {
        return ConnectionString;
    }

    private static string ConnectionString
        => GetConnectionString(ISettingsProvider.Instance.GetSettings().Database);

    /// <summary>
    /// The connection string to the core's database, from the database settings.
    /// </summary>
    /// <param name="settings">The database settings.</param>
    /// <returns>The connection string.</returns>
    internal static string GetConnectionString(DatabaseSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.OverrideConnectionString))
            return settings.OverrideConnectionString;
        return
            $"Server={settings.Hostname};Port={settings.Port};Database={settings.Schema};User ID={settings.Username};Password={settings.Password};Default Command Timeout=3600;Allow User Variables=true";
    }

    public override string GetTestConnectionString()
        => GetTestConnectionString(ISettingsProvider.Instance.GetSettings().Database);

    private static string GetTestConnectionString(DatabaseSettings settings)
    {
        // we are assuming that if you have overridden the connection string, you know what you're doing, and have set up the database and perms
        if (!string.IsNullOrWhiteSpace(settings.OverrideConnectionString))
            return settings.OverrideConnectionString;

        return
            $"Server={settings.Hostname};Port={settings.Port};Database=information_schema;User ID={settings.Username};Password={settings.Password};Default Command Timeout=3600";
    }

    public override bool HasVersionsTable()
    {
        var connStr = GetConnectionString();

        const string sql = "SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'Versions'";
        using var conn = new MySqlConnection(connStr);
        var com = new MySqlCommand(sql, conn);
        conn.Open();
        var count = (long)com.ExecuteScalar()!;
        return count > 0;
    }

    public override ISessionFactory CreateSessionFactory()
    {
        var settings = ISettingsProvider.Instance.GetSettings();

        var connectionConfig = MySQLConfiguration.Standard
            .Driver<MySqlConnectorDriver>();

        if (!string.IsNullOrWhiteSpace(settings.Database.OverrideConnectionString))
            connectionConfig = connectionConfig.ConnectionString(settings.Database.OverrideConnectionString);
        else
            connectionConfig = connectionConfig.ConnectionString(x => x.Database(settings.Database.Schema)
                .Server(settings.Database.Hostname)
                .Port(settings.Database.Port)
                .Username(settings.Database.Username)
                .Password(settings.Database.Password));

        return Fluently.Configure()
            .Database(connectionConfig)
            .Mappings(m => m.FluentMappings.AddFromAssemblyOf<SystemService>())
            .ExposeConfiguration(c => c.DataBaseIntegration(prop =>
            {
                if (DatabaseTelemetry.IsEnabled)
                    prop.Batcher<TracingBatcherFactory>();
                prop.LogSqlInConsole = settings.Database.LogSqlInConsole;
            }).SetInterceptor(new NHibernateDependencyInjector(ISystemService.StaticServices)))
            .BuildSessionFactory();
    }

    public override bool DatabaseAlreadyExists()
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        try
        {
            var connStr = GetConnectionString();

            var sql =
                $"SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = '{settings.Database.Schema}'";
            Logger.Trace(sql);

            using var conn = new MySqlConnection(connStr);
            conn.Open();
            var rows = ExecuteReader(conn, sql);
            if (rows.Count > 0)
            {
                var db = (string)rows[0][0];
                Logger.Trace("Found db already exists: {DB}", db);
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, ex.ToString());
        }

        Logger.Trace("db does not exist: {0}", settings.Database.Schema);
        return false;
    }

    public override void CreateDatabase()
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        try
        {
            if (DatabaseAlreadyExists()) return;

            var connStr = GetTestConnectionString();
            var sql = $"CREATE DATABASE {settings.Database.Schema} DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;";

            using var conn = new MySqlConnection(connStr);
            conn.Open();
            Execute(conn, sql);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, ex.ToString());
        }
    }


    public override void CreateAndUpdateSchema()
    {
        ConnectionWrapper(GetConnectionString(), myConn =>
        {
            var settings = ISettingsProvider.Instance.GetSettings();
            var create = false;
            var fixTablesForLinux = false;
            var count = ExecuteScalar(myConn,
                $"select count(*) from information_schema.tables where table_schema='{settings.Database.Schema}' and table_name = 'Versions'");
            if (count == 0)
            {
                count = ExecuteScalar(myConn,
                    $"select count(*) from information_schema.tables where table_schema='{settings.Database.Schema}' and table_name = 'versions'");
                if (count > 0)
                {
                    fixTablesForLinux = true;
                    ExecuteWithException(myConn, _linuxTableVersionsFix);
                }
                else
                {
                    create = true;
                }
            }

            if (create)
            {
                SystemService.StartupMessage = "Database - Creating Initial Schema...";
                ExecuteWithException(myConn, _createVersionTable);
            }

            var update = ExecuteScalar(myConn, $"select count(*) from information_schema.columns where table_schema='{settings.Database.Schema}' and table_name = 'Versions' and column_name = 'VersionRevision'");
            if (count == 0)
            {
                ExecuteWithException(myConn, _updateVersionTable);
                AllVersions = RepoFactory.Versions.GetAllByType(Constants.DatabaseTypeKey);
            }

            PreFillVersions(_createTables.Union(_patchCommands));
            if (create)
            {
                ExecuteWithException(myConn, _createTables);
            }

            if (fixTablesForLinux)
            {
                ExecuteWithException(myConn, _linuxTableFixes);
            }

            SystemService.StartupMessage = "Database - Applying Schema Patches...";

            ExecuteWithException(myConn, _patchCommands);
        });
    }

    #region Tables | Version Commands

    private readonly List<DatabaseCommand> _createVersionTable =
    [
        new(  0,  1, "CREATE TABLE `Versions` ( `VersionsID` INT NOT NULL AUTO_INCREMENT , `VersionType` VARCHAR(100) NOT NULL , `VersionValue` VARCHAR(100) NOT NULL ,  PRIMARY KEY (`VersionsID`) ) ; "),
        new(  0,  2, "ALTER TABLE `Versions` ADD UNIQUE INDEX `UIX_Versions_VersionType` (`VersionType` ASC) ;")
    ];

    private readonly List<DatabaseCommand> _updateVersionTable =
    [
        new(  0,  3, "ALTER TABLE `Versions` ADD `VersionRevision` varchar(100) NULL;"),
        new(  0,  4, "ALTER TABLE `Versions` ADD `VersionCommand` text NULL;"),
        new(  0,  5, "ALTER TABLE `Versions` ADD `VersionProgram` varchar(100) NULL;"),
        new(  0,  6, "ALTER TABLE `Versions` DROP INDEX `UIX_Versions_VersionType` ;"),
        new(  0,  7, "ALTER TABLE `Versions` ADD INDEX `IX_Versions_VersionType` (`VersionType`,`VersionValue`,`VersionRevision`);")
    ];

    private readonly DatabaseCommand _linuxTableVersionsFix = new("RENAME TABLE versions TO Versions;");

    #endregion

    #region Tables | Create Commands

    private readonly List<DatabaseCommand> _createTables =
    [
        new(  1,   1),
        new(  1,   2),
        new(  1,   3, "CREATE TABLE `AniDB_Anime` ( `AniDB_AnimeID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `EpisodeCount` INT NOT NULL, `AirDate` varchar(10) NULL, `EndDate` varchar(10) NULL, `URL` text character set utf8 NULL, `Picname` text character set utf8 NULL, `BeginYear` INT NOT NULL, `EndYear` INT NOT NULL, `AnimeType` INT NOT NULL, `MainTitle` varchar(500) character set utf8 NOT NULL, `AllTitles` varchar(1500) character set utf8 NOT NULL, `AllCategories` text character set utf8 NOT NULL, `AllTags` text character set utf8 NOT NULL, `Description` text character set utf8 NOT NULL, `EpisodeCountNormal` INT NOT NULL, `EpisodeCountSpecial` INT NOT NULL, `Rating` INT NOT NULL, `VoteCount` INT NOT NULL, `TempRating` INT NOT NULL, `TempVoteCount` INT NOT NULL, `AvgReviewRating` INT NOT NULL, `ReviewCount` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, `DateTimeDescUpdated` datetime NOT NULL, `ImageEnabled` int NOT NULL, `AwardList` text character set utf8 NOT NULL, `Restricted` int NOT NULL, `AnimePlanetID` int NULL, `ANNID` int NULL, `AllCinemaID` int NULL, `AnimeNfo` int NULL, `LatestEpisodeNumber` int NULL, PRIMARY KEY (`AniDB_AnimeID`) ) ; "),
        new(  1,   4, "ALTER TABLE `AniDB_Anime` ADD UNIQUE INDEX `UIX_AniDB_Anime_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,   5, "CREATE TABLE `AniDB_Anime_Category` ( `AniDB_Anime_CategoryID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `CategoryID` int NOT NULL, `Weighting` int NOT NULL, PRIMARY KEY (`AniDB_Anime_CategoryID`) ) ; "),
        new(  1,   6, "ALTER TABLE `AniDB_Anime_Category` ADD INDEX `IX_AniDB_Anime_Category_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,   7, "ALTER TABLE `AniDB_Anime_Category` ADD UNIQUE INDEX `UIX_AniDB_Anime_Category_AnimeID_CategoryID` (`AnimeID` ASC, `CategoryID` ASC) ;"),
        new(  1,   8, "CREATE TABLE AniDB_Anime_Character ( `AniDB_Anime_CharacterID`  INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `CharID` int NOT NULL, `CharType` varchar(100) NOT NULL, `EpisodeListRaw` text NULL, PRIMARY KEY (`AniDB_Anime_CharacterID`) ) ; "),
        new(  1,   9, "ALTER TABLE `AniDB_Anime_Character` ADD INDEX `IX_AniDB_Anime_Character_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  10, "ALTER TABLE `AniDB_Anime_Character` ADD UNIQUE INDEX `UIX_AniDB_Anime_Character_AnimeID_CharID` (`AnimeID` ASC, `CharID` ASC) ;"),
        new(  1,  11, "CREATE TABLE `AniDB_Anime_Relation` ( `AniDB_Anime_RelationID`  INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `RelatedAnimeID` int NOT NULL, `RelationType` varchar(100) NOT NULL, PRIMARY KEY (`AniDB_Anime_RelationID`) ) ; "),
        new(  1,  12, "ALTER TABLE `AniDB_Anime_Relation` ADD INDEX `IX_AniDB_Anime_Relation_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  13, "ALTER TABLE `AniDB_Anime_Relation` ADD UNIQUE INDEX `UIX_AniDB_Anime_Relation_AnimeID_RelatedAnimeID` (`AnimeID` ASC, `RelatedAnimeID` ASC) ;"),
        new(  1,  14, "CREATE TABLE `AniDB_Anime_Review` ( `AniDB_Anime_ReviewID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `ReviewID` int NOT NULL, PRIMARY KEY (`AniDB_Anime_ReviewID`) ) ; "),
        new(  1,  15, "ALTER TABLE `AniDB_Anime_Review` ADD INDEX `IX_AniDB_Anime_Review_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  16, "ALTER TABLE `AniDB_Anime_Review` ADD UNIQUE INDEX `UIX_AniDB_Anime_Review_AnimeID_ReviewID` (`AnimeID` ASC, `ReviewID` ASC) ;"),
        new(  1,  17, "CREATE TABLE `AniDB_Anime_Similar` ( `AniDB_Anime_SimilarID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `SimilarAnimeID` int NOT NULL, `Approval` int NOT NULL, `Total` int NOT NULL, PRIMARY KEY (`AniDB_Anime_SimilarID`) ) ; "),
        new(  1,  18, "ALTER TABLE `AniDB_Anime_Similar` ADD INDEX `IX_AniDB_Anime_Similar_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  19, "ALTER TABLE `AniDB_Anime_Similar` ADD UNIQUE INDEX `UIX_AniDB_Anime_Similar_AnimeID_SimilarAnimeID` (`AnimeID` ASC, `SimilarAnimeID` ASC) ;"),
        new(  1,  20, "CREATE TABLE `AniDB_Anime_Tag` ( `AniDB_Anime_TagID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `TagID` int NOT NULL, `Approval` int NOT NULL, PRIMARY KEY (`AniDB_Anime_TagID`) ) ; "),
        new(  1,  21, "ALTER TABLE `AniDB_Anime_Tag` ADD INDEX `IX_AniDB_Anime_Tag_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  22, "ALTER TABLE `AniDB_Anime_Tag` ADD UNIQUE INDEX `UIX_AniDB_Anime_Tag_AnimeID_TagID` (`AnimeID` ASC, `TagID` ASC) ;"),
        new(  1,  23, "CREATE TABLE `AniDB_Anime_Title` ( `AniDB_Anime_TitleID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `TitleType` varchar(50) character set utf8 NOT NULL, `Language` varchar(50) character set utf8 NOT NULL, `Title` varchar(500) character set utf8 NOT NULL, PRIMARY KEY (`AniDB_Anime_TitleID`) ) ; "),
        new(  1,  24, "ALTER TABLE `AniDB_Anime_Title` ADD INDEX `IX_AniDB_Anime_Title_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  25, "CREATE TABLE `AniDB_Category` ( `AniDB_CategoryID` INT NOT NULL AUTO_INCREMENT, `CategoryID` int NOT NULL, `ParentID` int NOT NULL, `IsHentai` int NOT NULL, `CategoryName` varchar(50) NOT NULL, `CategoryDescription` text NOT NULL, PRIMARY KEY (`AniDB_CategoryID`) ) ; "),
        new(  1,  26, "ALTER TABLE `AniDB_Category` ADD UNIQUE INDEX `UIX_AniDB_Category_CategoryID` (`CategoryID` ASC) ;"),
        new(  1,  27, "CREATE TABLE `AniDB_Character` ( `AniDB_CharacterID` INT NOT NULL AUTO_INCREMENT, `CharID` int NOT NULL, `CharName` varchar(200) character set utf8 NOT NULL, `PicName` varchar(100) NOT NULL, `CharKanjiName` text character set utf8 NOT NULL, `CharDescription` text character set utf8 NOT NULL, `CreatorListRaw` text NOT NULL, PRIMARY KEY (`AniDB_CharacterID`) ) ; "),
        new(  1,  28, "ALTER TABLE `AniDB_Character` ADD UNIQUE INDEX `UIX_AniDB_Character_CharID` (`CharID` ASC) ;"),
        new(  1,  29, "CREATE TABLE `AniDB_Character_Seiyuu` ( `AniDB_Character_SeiyuuID` INT NOT NULL AUTO_INCREMENT, `CharID` int NOT NULL, `SeiyuuID` int NOT NULL, PRIMARY KEY (`AniDB_Character_SeiyuuID`) ) ; "),
        new(  1,  30, "ALTER TABLE `AniDB_Character_Seiyuu` ADD INDEX `IX_AniDB_Character_Seiyuu_CharID` (`CharID` ASC) ;"),
        new(  1,  31, "ALTER TABLE `AniDB_Character_Seiyuu` ADD INDEX `IX_AniDB_Character_Seiyuu_SeiyuuID` (`SeiyuuID` ASC) ;"),
        new(  1,  32, "ALTER TABLE `AniDB_Character_Seiyuu` ADD UNIQUE INDEX `UIX_AniDB_Character_Seiyuu_CharID_SeiyuuID` (`CharID` ASC, `SeiyuuID` ASC) ;"),
        new(  1,  33, "CREATE TABLE `AniDB_Seiyuu` ( `AniDB_SeiyuuID` INT NOT NULL AUTO_INCREMENT, `SeiyuuID` int NOT NULL, `SeiyuuName` varchar(200) character set utf8 NOT NULL, `PicName` varchar(100) NOT NULL, PRIMARY KEY (`AniDB_SeiyuuID`) ) ; "),
        new(  1,  34, "ALTER TABLE `AniDB_Seiyuu` ADD UNIQUE INDEX `UIX_AniDB_Seiyuu_SeiyuuID` (`SeiyuuID` ASC) ;"),
        new(  1,  35, "CREATE TABLE `AniDB_Episode` ( `AniDB_EpisodeID` INT NOT NULL AUTO_INCREMENT, `EpisodeID` int NOT NULL, `AnimeID` int NOT NULL, `LengthSeconds` int NOT NULL, `Rating` varchar(200) NOT NULL, `Votes` varchar(200) NOT NULL, `EpisodeNumber` int NOT NULL, `EpisodeType` int NOT NULL, `RomajiName` varchar(200) character set utf8 NOT NULL, `EnglishName` varchar(200) character set utf8 NOT NULL, `AirDate` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, PRIMARY KEY (`AniDB_EpisodeID`) ) ; "),
        new(  1,  36, "ALTER TABLE `AniDB_Episode` ADD INDEX `IX_AniDB_Episode_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  37, "ALTER TABLE `AniDB_Episode` ADD UNIQUE INDEX `UIX_AniDB_Episode_EpisodeID` (`EpisodeID` ASC) ;"),
        new(  1,  38, "CREATE TABLE `AniDB_File`( `AniDB_FileID` INT NOT NULL AUTO_INCREMENT, `FileID` int NOT NULL, `Hash` varchar(50) NOT NULL, `AnimeID` int NOT NULL, `GroupID` int NOT NULL, `File_Source` varchar(200) NOT NULL, `File_AudioCodec` varchar(500) NOT NULL, `File_VideoCodec` varchar(200) NOT NULL, `File_VideoResolution` varchar(200) NOT NULL, `File_FileExtension` varchar(200) NOT NULL, `File_LengthSeconds` int NOT NULL, `File_Description` varchar(500) NOT NULL, `File_ReleaseDate` int NOT NULL, `Anime_GroupName` varchar(200) character set utf8 NOT NULL, `Anime_GroupNameShort` varchar(50) character set utf8 NOT NULL, `Episode_Rating` int NOT NULL, `Episode_Votes` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, `IsWatched` int NOT NULL, `WatchedDate` datetime NULL, `CRC` varchar(200) NOT NULL, `MD5` varchar(200) NOT NULL, `SHA1` varchar(200) NOT NULL, `FileName` varchar(500) character set utf8 NOT NULL, `FileSize` bigint NOT NULL, PRIMARY KEY (`AniDB_FileID`) ) ; "),
        new(  1,  39, "ALTER TABLE `AniDB_File` ADD UNIQUE INDEX `UIX_AniDB_File_Hash` (`Hash` ASC) ;"),
        new(  1,  40, "ALTER TABLE `AniDB_File` ADD UNIQUE INDEX `UIX_AniDB_File_FileID` (`FileID` ASC) ;"),
        new(  1,  41, "CREATE TABLE `AniDB_GroupStatus` ( `AniDB_GroupStatusID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `GroupID` int NOT NULL, `GroupName` varchar(200) character set utf8 NOT NULL, `CompletionState` int NOT NULL, `LastEpisodeNumber` int NOT NULL, `Rating` int NOT NULL, `Votes` int NOT NULL, `EpisodeRange` text NOT NULL, PRIMARY KEY (`AniDB_GroupStatusID`) ) ; "),
        new(  1,  42, "ALTER TABLE `AniDB_GroupStatus` ADD INDEX `IX_AniDB_GroupStatus_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  43, "ALTER TABLE `AniDB_GroupStatus` ADD UNIQUE INDEX `UIX_AniDB_GroupStatus_AnimeID_GroupID` (`AnimeID` ASC, `GroupID` ASC) ;"),
        new(  1,  44, "CREATE TABLE `AniDB_ReleaseGroup` ( `AniDB_ReleaseGroupID` INT NOT NULL AUTO_INCREMENT, `GroupID` int NOT NULL, `Rating` int NOT NULL, `Votes` int NOT NULL, `AnimeCount` int NOT NULL, `FileCount` int NOT NULL, `GroupName` varchar(200) character set utf8 NOT NULL, `GroupNameShort` varchar(50) character set utf8 NOT NULL, `IRCChannel` varchar(200) character set utf8 NOT NULL, `IRCServer` varchar(200) character set utf8 NOT NULL, `URL` varchar(200) character set utf8 NOT NULL, `Picname` varchar(50) NOT NULL, PRIMARY KEY (`AniDB_ReleaseGroupID`) ) ; "),
        new(  1,  45, "ALTER TABLE `AniDB_ReleaseGroup` ADD UNIQUE INDEX `UIX_AniDB_ReleaseGroup_GroupID` (`GroupID` ASC) ;"),
        new(  1,  46, "CREATE TABLE `AniDB_Review` ( `AniDB_ReviewID` INT NOT NULL AUTO_INCREMENT, `ReviewID` int NOT NULL, `AuthorID` int NOT NULL, `RatingAnimation` int NOT NULL, `RatingSound` int NOT NULL, `RatingStory` int NOT NULL, `RatingCharacter` int NOT NULL, `RatingValue` int NOT NULL, `RatingEnjoyment` int NOT NULL, `ReviewText` text character set utf8 NOT NULL, PRIMARY KEY (`AniDB_ReviewID`) ) ; "),
        new(  1,  47, "ALTER TABLE `AniDB_Review` ADD UNIQUE INDEX `UIX_AniDB_Review_ReviewID` (`ReviewID` ASC) ;"),
        new(  1,  48, "CREATE TABLE `AniDB_Tag` ( `AniDB_TagID` INT NOT NULL AUTO_INCREMENT, `TagID` int NOT NULL, `Spoiler` int NOT NULL, `LocalSpoiler` int NOT NULL, `GlobalSpoiler` int NOT NULL, `TagName` varchar(150) character set utf8 NOT NULL, `TagCount` int NOT NULL, `TagDescription` text character set utf8 NOT NULL, PRIMARY KEY (`AniDB_TagID`) ) ; "),
        new(  1,  49, "ALTER TABLE `AniDB_Tag` ADD UNIQUE INDEX `UIX_AniDB_Tag_TagID` (`TagID` ASC) ;"),
        new(  1,  50, "CREATE TABLE `AnimeEpisode` ( `AnimeEpisodeID` INT NOT NULL AUTO_INCREMENT, `AnimeSeriesID` int NOT NULL, `AniDB_EpisodeID` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, `DateTimeCreated` datetime NOT NULL, PRIMARY KEY (`AnimeEpisodeID`) ) ; "),
        new(  1,  51, "ALTER TABLE `AnimeEpisode` ADD UNIQUE INDEX `UIX_AnimeEpisode_AniDB_EpisodeID` (`AniDB_EpisodeID` ASC) ;"),
        new(  1,  52, "ALTER TABLE `AnimeEpisode` ADD INDEX `IX_AnimeEpisode_AnimeSeriesID` (`AnimeSeriesID` ASC) ;"),
        new(  1,  53, "CREATE TABLE `AnimeEpisode_User` ( `AnimeEpisode_UserID` INT NOT NULL AUTO_INCREMENT, `JMMUserID` int NOT NULL, `AnimeEpisodeID` int NOT NULL, `AnimeSeriesID` int NOT NULL, `WatchedDate` datetime NULL, `PlayedCount` int NOT NULL, `WatchedCount` int NOT NULL, `StoppedCount` int NOT NULL, PRIMARY KEY (`AnimeEpisode_UserID`) ) ; "),
        new(  1,  54, "ALTER TABLE `AnimeEpisode_User` ADD UNIQUE INDEX `UIX_AnimeEpisode_User_User_EpisodeID` (`JMMUserID` ASC, `AnimeEpisodeID` ASC) ;"),
        new(  1,  55, "ALTER TABLE `AnimeEpisode_User` ADD INDEX `IX_AnimeEpisode_User_User_AnimeSeriesID` (`JMMUserID` ASC, `AnimeSeriesID` ASC) ;"),
        new(  1,  56, "CREATE TABLE `AnimeGroup` ( `AnimeGroupID` INT NOT NULL AUTO_INCREMENT, `AnimeGroupParentID` int NULL, `GroupName` varchar(200) character set utf8 NOT NULL, `Description` text character set utf8 NULL, `IsManuallyNamed` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, `DateTimeCreated` datetime NOT NULL, `SortName` varchar(200) character set utf8 NOT NULL, `MissingEpisodeCount` int NOT NULL, `MissingEpisodeCountGroups` int NOT NULL, `OverrideDescription` int NOT NULL, `EpisodeAddedDate` datetime NULL, PRIMARY KEY (`AnimeGroupID`) ) ; "),
        new(  1,  57, "CREATE TABLE `AnimeSeries` ( `AnimeSeriesID` INT NOT NULL AUTO_INCREMENT, `AnimeGroupID` int NOT NULL, `AniDB_ID` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, `DateTimeCreated` datetime NOT NULL, `DefaultAudioLanguage` varchar(50) NULL, `DefaultSubtitleLanguage` varchar(50) NULL, `MissingEpisodeCount` int NOT NULL, `MissingEpisodeCountGroups` int NOT NULL, `LatestLocalEpisodeNumber` int NOT NULL, `EpisodeAddedDate` datetime NULL, PRIMARY KEY (`AnimeSeriesID`) ) ; "),
        new(  1,  58, "ALTER TABLE `AnimeSeries` ADD UNIQUE INDEX `UIX_AnimeSeries_AniDB_ID` (`AniDB_ID` ASC) ;"),
        new(  1,  59, "CREATE TABLE `AnimeSeries_User` ( `AnimeSeries_UserID` INT NOT NULL AUTO_INCREMENT, `JMMUserID` int NOT NULL, `AnimeSeriesID` int NOT NULL, `UnwatchedEpisodeCount` int NOT NULL, `WatchedEpisodeCount` int NOT NULL, `WatchedDate` datetime NULL, `PlayedCount` int NOT NULL, `WatchedCount` int NOT NULL, `StoppedCount` int NOT NULL, PRIMARY KEY (`AnimeSeries_UserID`) ) ; "),
        new(  1,  60, "ALTER TABLE `AnimeSeries_User` ADD UNIQUE INDEX `UIX_AnimeSeries_User_User_SeriesID` (`JMMUserID` ASC, `AnimeSeriesID` ASC) ;"),
        new(  1,  61, "CREATE TABLE `AnimeGroup_User` ( `AnimeGroup_UserID` INT NOT NULL AUTO_INCREMENT, `JMMUserID` int NOT NULL, `AnimeGroupID` int NOT NULL, `IsFave` int NOT NULL, `UnwatchedEpisodeCount` int NOT NULL, `WatchedEpisodeCount` int NOT NULL, `WatchedDate` datetime NULL, `PlayedCount` int NOT NULL, `WatchedCount` int NOT NULL, `StoppedCount` int NOT NULL, PRIMARY KEY (`AnimeGroup_UserID`) ) ; "),
        new(  1,  62, "ALTER TABLE `AnimeGroup_User` ADD UNIQUE INDEX `UIX_AnimeGroup_User_User_GroupID` (`JMMUserID` ASC, `AnimeGroupID` ASC) ;"),
        new(  1,  63, "CREATE TABLE `VideoLocal` ( `VideoLocalID` INT NOT NULL AUTO_INCREMENT, `FilePath` text character set utf8 NOT NULL, `ImportFolderID` int NOT NULL, `Hash` varchar(50) NOT NULL, `CRC32` varchar(50) NULL, `MD5` varchar(50) NULL, `SHA1` varchar(50) NULL, `HashSource` int NOT NULL, `FileSize` bigint NOT NULL, `IsIgnored` int NOT NULL, `DateTimeUpdated` datetime NOT NULL, PRIMARY KEY (`VideoLocalID`) ) ; "),
        new(  1,  64, "ALTER TABLE `VideoLocal` ADD UNIQUE INDEX `UIX_VideoLocal_Hash` (`Hash` ASC) ;"),
        new(  1,  65, "CREATE TABLE VideoLocal_User( `VideoLocal_UserID` INT NOT NULL AUTO_INCREMENT, `JMMUserID` int NOT NULL, `VideoLocalID` int NOT NULL, `WatchedDate` datetime NOT NULL, PRIMARY KEY (`VideoLocal_UserID`) ) ; "),
        new(  1,  66, "ALTER TABLE `VideoLocal_User` ADD UNIQUE INDEX `UIX_VideoLocal_User_User_VideoLocalID` (`JMMUserID` ASC, `VideoLocalID` ASC) ;"),
        new(  1,  67, "CREATE TABLE `CommandRequest` ( `CommandRequestID` INT NOT NULL AUTO_INCREMENT, `Priority` int NOT NULL, `CommandType` int NOT NULL, `CommandID` varchar(250) NOT NULL, `CommandDetails` text character set utf8 NOT NULL, `DateTimeUpdated` datetime NOT NULL, PRIMARY KEY (`CommandRequestID`) ) ; "),
        new(  1,  68, "CREATE TABLE `CrossRef_AniDB_Other` ( `CrossRef_AniDB_OtherID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `CrossRefID` varchar(100) character set utf8 NOT NULL, `CrossRefSource` int NOT NULL, `CrossRefType` int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_OtherID`) ) ; "),
        new(  1,  69, "ALTER TABLE `CrossRef_AniDB_Other` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_Other` (`AnimeID` ASC, `CrossRefID` ASC, `CrossRefSource` ASC, `CrossRefType` ASC) ;"),
        new(  1,  70, "CREATE TABLE `CrossRef_AniDB_TvDB` ( `CrossRef_AniDB_TvDBID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `TvDBID` int NOT NULL, `TvDBSeasonNumber` int NOT NULL, `CrossRefSource` int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TvDBID`) ) ; "),
        new(  1,  71, "ALTER TABLE `CrossRef_AniDB_TvDB` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_TvDB_AnimeID` (`AnimeID` ASC) ;"),
        new(  1,  72, "CREATE TABLE `CrossRef_File_Episode` ( `CrossRef_File_EpisodeID` INT NOT NULL AUTO_INCREMENT, `Hash` varchar(50) NULL, `FileName` varchar(500) character set utf8 NOT NULL, `FileSize` bigint NOT NULL, `CrossRefSource` int NOT NULL, `AnimeID` int NOT NULL, `EpisodeID` int NOT NULL, `Percentage` int NOT NULL, `EpisodeOrder` int NOT NULL, PRIMARY KEY (`CrossRef_File_EpisodeID`) ) ; "),
        new(  1,  73, "ALTER TABLE `CrossRef_File_Episode` ADD UNIQUE INDEX `UIX_CrossRef_File_Episode_Hash_EpisodeID` (`Hash` ASC, `EpisodeID` ASC) ;"),
        new(  1,  74, "CREATE TABLE `CrossRef_Languages_AniDB_File` ( `CrossRef_Languages_AniDB_FileID` INT NOT NULL AUTO_INCREMENT, `FileID` int NOT NULL, `LanguageID` int NOT NULL, PRIMARY KEY (`CrossRef_Languages_AniDB_FileID`) ) ; "),
        new(  1,  75, "CREATE TABLE `CrossRef_Subtitles_AniDB_File` ( `CrossRef_Subtitles_AniDB_FileID` INT NOT NULL AUTO_INCREMENT, `FileID` int NOT NULL, `LanguageID` int NOT NULL, PRIMARY KEY (`CrossRef_Subtitles_AniDB_FileID`) ) ; "),
        new(  1,  76, "CREATE TABLE `FileNameHash` ( `FileNameHashID` INT NOT NULL AUTO_INCREMENT, `FileName` varchar(500) character set utf8 NOT NULL, `FileSize` bigint NOT NULL, `Hash` varchar(50) NOT NULL, `DateTimeUpdated` datetime NOT NULL, PRIMARY KEY (`FileNameHashID`) ) ; "),
        new(  1,  77, "CREATE TABLE `Language` ( `LanguageID` INT NOT NULL AUTO_INCREMENT, `LanguageName` varchar(100) NOT NULL, PRIMARY KEY (`LanguageID`) ) ; "),
        new(  1,  78, "ALTER TABLE `Language` ADD UNIQUE INDEX `UIX_Language_LanguageName` (`LanguageName` ASC) ;"),
        new(  1,  79, "CREATE TABLE `ImportFolder` ( `ImportFolderID` INT NOT NULL AUTO_INCREMENT, `ImportFolderType` int NOT NULL, `ImportFolderName` varchar(500) character set utf8 NOT NULL, `ImportFolderLocation` varchar(500) character set utf8 NOT NULL, `IsDropSource` int NOT NULL, `IsDropDestination` int NOT NULL, PRIMARY KEY (`ImportFolderID`) ) ; "),
        new(  1,  80, "CREATE TABLE `ScheduledUpdate` ( `ScheduledUpdateID` INT NOT NULL AUTO_INCREMENT, `UpdateType` int NOT NULL, `LastUpdate` datetime NOT NULL, `UpdateDetails` text character set utf8 NOT NULL, PRIMARY KEY (`ScheduledUpdateID`) ) ; "),
        new(  1,  81, "ALTER TABLE `ScheduledUpdate` ADD UNIQUE INDEX `UIX_ScheduledUpdate_UpdateType` (`UpdateType` ASC) ;"),
        new(  1,  82, "CREATE TABLE `VideoInfo` ( `VideoInfoID` INT NOT NULL AUTO_INCREMENT, `Hash` varchar(50) NOT NULL, `FileSize` bigint NOT NULL, `FileName` text character set utf8 NOT NULL, `DateTimeUpdated` datetime NOT NULL, `VideoCodec` varchar(100) NOT NULL, `VideoBitrate` varchar(100) NOT NULL, `VideoFrameRate` varchar(100) NOT NULL, `VideoResolution` varchar(100) NOT NULL, `AudioCodec` varchar(100) NOT NULL, `AudioBitrate` varchar(100) NOT NULL, `Duration` bigint NOT NULL, PRIMARY KEY (`VideoInfoID`) ) ; "),
        new(  1,  83, "ALTER TABLE `VideoInfo` ADD UNIQUE INDEX `UIX_VideoInfo_Hash` (`Hash` ASC) ;"),
        new(  1,  84, "CREATE TABLE `DuplicateFile` ( `DuplicateFileID` INT NOT NULL AUTO_INCREMENT, `FilePathFile1` varchar(500) character set utf8 NOT NULL, `FilePathFile2` varchar(500) character set utf8 NOT NULL, `ImportFolderIDFile1` int NOT NULL, `ImportFolderIDFile2` int NOT NULL, `Hash` varchar(50) NOT NULL, `DateTimeUpdated` datetime NOT NULL, PRIMARY KEY (`DuplicateFileID`) ) ; "),
        new(  1,  85, "CREATE TABLE `GroupFilter` ( `GroupFilterID` INT NOT NULL AUTO_INCREMENT, `GroupFilterName` varchar(500) character set utf8 NOT NULL, `ApplyToSeries` int NOT NULL, `BaseCondition` int NOT NULL, `SortingCriteria` text character set utf8, PRIMARY KEY (`GroupFilterID`) ) ; "),
        new(  1,  86, "CREATE TABLE `GroupFilterCondition` ( `GroupFilterConditionID` INT NOT NULL AUTO_INCREMENT, `GroupFilterID` int NOT NULL, `ConditionType` int NOT NULL, `ConditionOperator` int NOT NULL, `ConditionParameter` text character set utf8 NOT NULL, PRIMARY KEY (`GroupFilterConditionID`) ) ; "),
        new(  1,  87, "CREATE TABLE `AniDB_Vote` ( `AniDB_VoteID` INT NOT NULL AUTO_INCREMENT, `EntityID` int NOT NULL, `VoteValue` int NOT NULL, `VoteType` int NOT NULL, PRIMARY KEY (`AniDB_VoteID`) ) ; "),
        new(  1,  88, "CREATE TABLE `TvDB_ImageFanart` ( `TvDB_ImageFanartID` INT NOT NULL AUTO_INCREMENT, `Id` int NOT NULL, `SeriesID` int NOT NULL, `BannerPath` varchar(200) character set utf8,  `BannerType` varchar(200) character set utf8,  `BannerType2` varchar(200) character set utf8,  `Colors` varchar(200) character set utf8,  `Language` varchar(200) character set utf8,  `ThumbnailPath` varchar(200) character set utf8,  `VignettePath` varchar(200) character set utf8,  `Enabled` int NOT NULL, `Chosen` int NOT NULL, PRIMARY KEY (`TvDB_ImageFanartID`) ) ; "),
        new(  1,  89, "ALTER TABLE `TvDB_ImageFanart` ADD UNIQUE INDEX `UIX_TvDB_ImageFanart_Id` (`Id` ASC) ;"),
        new(  1,  90, "CREATE TABLE `TvDB_ImageWideBanner` ( `TvDB_ImageWideBannerID` INT NOT NULL AUTO_INCREMENT, `Id` int NOT NULL, `SeriesID` int NOT NULL, `BannerPath` varchar(200) character set utf8,  `BannerType` varchar(200) character set utf8,  `BannerType2` varchar(200) character set utf8,  `Language`varchar(200) character set utf8,  `Enabled` int NOT NULL, `SeasonNumber` int, PRIMARY KEY (`TvDB_ImageWideBannerID`) ) ; "),
        new(  1,  91, "ALTER TABLE `TvDB_ImageWideBanner` ADD UNIQUE INDEX `UIX_TvDB_ImageWideBanner_Id` (`Id` ASC) ;"),
        new(  1,  92, "CREATE TABLE `TvDB_ImagePoster` ( `TvDB_ImagePosterID` INT NOT NULL AUTO_INCREMENT, `Id` int NOT NULL, `SeriesID` int NOT NULL, `BannerPath` varchar(200) character set utf8,  `BannerType` varchar(200) character set utf8,  `BannerType2` varchar(200) character set utf8,  `Language` varchar(200) character set utf8,  `Enabled` int NOT NULL, `SeasonNumber` int, PRIMARY KEY (`TvDB_ImagePosterID`) ) ; "),
        new(  1,  93, "ALTER TABLE `TvDB_ImagePoster` ADD UNIQUE INDEX `UIX_TvDB_ImagePoster_Id` (`Id` ASC) ;"),
        new(  1,  94, "CREATE TABLE `TvDB_Episode` ( `TvDB_EpisodeID` INT NOT NULL AUTO_INCREMENT, `Id` int NOT NULL, `SeriesID` int NOT NULL, `SeasonID` int NOT NULL, `SeasonNumber` int NOT NULL, `EpisodeNumber` int NOT NULL, `EpisodeName` varchar(200) character set utf8, `Overview` text character set utf8, `Filename` varchar(500) character set utf8, `EpImgFlag` int NOT NULL, `FirstAired` varchar(100) character set utf8, `AbsoluteNumber` int, `AirsAfterSeason` int, `AirsBeforeEpisode` int, `AirsBeforeSeason` int, PRIMARY KEY (`TvDB_EpisodeID`) ) ; "),
        new(  1,  95, "ALTER TABLE `TvDB_Episode` ADD UNIQUE INDEX `UIX_TvDB_Episode_Id` (`Id` ASC) ;"),
        new(  1,  96, "CREATE TABLE `TvDB_Series` ( `TvDB_SeriesID` INT NOT NULL AUTO_INCREMENT, `SeriesID` int NOT NULL, `Overview` text character set utf8, `SeriesName` varchar(250) character set utf8, `Status` varchar(100), `Banner` varchar(100), `Fanart` varchar(100), `Poster` varchar(100), `Lastupdated` varchar(100), PRIMARY KEY (`TvDB_SeriesID`) ) ; "),
        new(  1,  97, "ALTER TABLE `TvDB_Series` ADD UNIQUE INDEX `UIX_TvDB_Series_Id` (`SeriesID` ASC) ;"),
        new(  1,  98, "CREATE TABLE `AniDB_Anime_DefaultImage` ( `AniDB_Anime_DefaultImageID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `ImageParentID` int NOT NULL, `ImageParentType` int NOT NULL, `ImageType` int NOT NULL, PRIMARY KEY (`AniDB_Anime_DefaultImageID`) ) ; "),
        new(  1,  99, "ALTER TABLE `AniDB_Anime_DefaultImage` ADD UNIQUE INDEX `UIX_AniDB_Anime_DefaultImage_ImageType` (`AnimeID` ASC, `ImageType` ASC) ;"),
        new(  1, 100, "CREATE TABLE `MovieDB_Movie` ( `MovieDB_MovieID` INT NOT NULL AUTO_INCREMENT, `MovieId` int NOT NULL, `MovieName` varchar(250) character set utf8, `OriginalName` varchar(250) character set utf8, `Overview` text character set utf8, PRIMARY KEY (`MovieDB_MovieID`) ) ; "),
        new(  1, 101, "ALTER TABLE `MovieDB_Movie` ADD UNIQUE INDEX `UIX_MovieDB_Movie_Id` (`MovieId` ASC) ;"),
        new(  1, 102, "CREATE TABLE `MovieDB_Poster` ( `MovieDB_PosterID` INT NOT NULL AUTO_INCREMENT, `ImageID` varchar(100), `MovieId` int NOT NULL, `ImageType` varchar(100), `ImageSize` varchar(100),  `URL` text character set utf8,  `ImageWidth` int NOT NULL,  `ImageHeight` int NOT NULL,  `Enabled` int NOT NULL, PRIMARY KEY (`MovieDB_PosterID`) ) ; "),
        new(  1, 103, "CREATE TABLE `MovieDB_Fanart` ( `MovieDB_FanartID` INT NOT NULL AUTO_INCREMENT, `ImageID` varchar(100), `MovieId` int NOT NULL, `ImageType` varchar(100), `ImageSize` varchar(100),  `URL` text character set utf8,  `ImageWidth` int NOT NULL,  `ImageHeight` int NOT NULL,  `Enabled` int NOT NULL, PRIMARY KEY (`MovieDB_FanartID`) ) ; "),
        new(  1, 104, "CREATE TABLE `JMMUser` ( `JMMUserID` INT NOT NULL AUTO_INCREMENT, `Username` varchar(100) character set utf8, `Password` varchar(100) character set utf8, `IsAdmin` int NOT NULL, `IsAniDBUser` int NOT NULL, `IsTraktUser` int NOT NULL, `HideCategories` text character set utf8, PRIMARY KEY (`JMMUserID`) ) ; "),
        new(  1, 105, "CREATE TABLE `Trakt_Episode` ( `Trakt_EpisodeID` INT NOT NULL AUTO_INCREMENT, `Trakt_ShowID` int NOT NULL, `Season` int NOT NULL, `EpisodeNumber` int NOT NULL, `Title` varchar(500) character set utf8, `URL` text character set utf8, `Overview` text character set utf8, `EpisodeImage` varchar(500) character set utf8, PRIMARY KEY (`Trakt_EpisodeID`) ) ; "),
        new(  1, 106, "CREATE TABLE `Trakt_ImagePoster` ( `Trakt_ImagePosterID` INT NOT NULL AUTO_INCREMENT, `Trakt_ShowID` int NOT NULL, `Season` int NOT NULL, `ImageURL` varchar(500) character set utf8, `Enabled` int NOT NULL, PRIMARY KEY (`Trakt_ImagePosterID`) ) ; "),
        new(  1, 107, "CREATE TABLE `Trakt_ImageFanart` ( `Trakt_ImageFanartID` INT NOT NULL AUTO_INCREMENT, `Trakt_ShowID` int NOT NULL, `Season` int NOT NULL, `ImageURL` varchar(500) character set utf8, `Enabled` int NOT NULL, PRIMARY KEY (`Trakt_ImageFanartID`) ) ; "),
        new(  1, 108, "CREATE TABLE `Trakt_Show` ( `Trakt_ShowID` INT NOT NULL AUTO_INCREMENT, `TraktID` varchar(100) character set utf8, `Title` varchar(500) character set utf8, `Year` varchar(50) character set utf8, `URL` text character set utf8, `Overview` text character set utf8, `TvDB_ID` int NULL, PRIMARY KEY (`Trakt_ShowID`) ) ; "),
        new(  1, 109, "CREATE TABLE `Trakt_Season` ( `Trakt_SeasonID` INT NOT NULL AUTO_INCREMENT, `Trakt_ShowID` int NOT NULL, `Season` int NOT NULL, `URL` text character set utf8, PRIMARY KEY (`Trakt_SeasonID`) ) ; "),
        new(  1, 110, "CREATE TABLE `CrossRef_AniDB_Trakt` ( `CrossRef_AniDB_TraktID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `TraktID` varchar(100) character set utf8, `TraktSeasonNumber` int NOT NULL, `CrossRefSource` int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TraktID`) ) ; "),
    ];

    #endregion

    #region  Tables | Patch Commands

    private readonly List<DatabaseCommand> _patchCommands =
    [
        new(  2,  1, "CREATE TABLE `IgnoreAnime` ( `IgnoreAnimeID` INT NOT NULL AUTO_INCREMENT ,  `JMMUserID` int NOT NULL,  `AnimeID` int NOT NULL,  `IgnoreType` int NOT NULL,  PRIMARY KEY (`IgnoreAnimeID`) ) ; "),
        new(  2,  2, "ALTER TABLE `IgnoreAnime` ADD UNIQUE INDEX `UIX_IgnoreAnime_User_AnimeID` (`JMMUserID` ASC, `AnimeID` ASC, `IgnoreType` ASC) ;"),
        new(  3,  1, "CREATE TABLE `Trakt_Friend` ( `Trakt_FriendID` INT NOT NULL AUTO_INCREMENT , `Username` varchar(100) character set utf8 NOT NULL, `FullName` varchar(100) character set utf8 NULL, `Gender` varchar(100) character set utf8 NULL, `Age` varchar(100) character set utf8 NULL, `Location` varchar(100) character set utf8 NULL, `About` text character set utf8 NULL, `Joined` int NOT NULL, `Avatar` text character set utf8 NULL, `Url` text character set utf8 NULL, `LastAvatarUpdate` datetime NOT NULL, PRIMARY KEY (`Trakt_FriendID`) ) ; "),
        new(  3,  2, "ALTER TABLE `Trakt_Friend` ADD UNIQUE INDEX `UIX_Trakt_Friend_Username` (`Username` ASC) ;"),
        new(  4,  1, "ALTER TABLE AnimeGroup ADD DefaultAnimeSeriesID int NULL"),
        new(  5,  1, "ALTER TABLE JMMUser ADD CanEditServerSettings int NULL"),
        new(  6,  1, "ALTER TABLE VideoInfo ADD VideoBitDepth varchar(100) NULL"),
        new(  7,  1),
        new(  7,  2),
        new(  7,  3, "ALTER TABLE `CrossRef_AniDB_TvDB` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_TvDB_Season` (`TvDBID` ASC, `TvDBSeasonNumber` ASC) ;"),
        new(  7,  4, "ALTER TABLE `CrossRef_AniDB_Trakt` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_Trakt_Season` (`TraktID` ASC, `TraktSeasonNumber` ASC) ;"),
        new(  7,  5, "ALTER TABLE `CrossRef_AniDB_Trakt` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_Trakt_Anime` (`AnimeID` ASC) ;"),
        new(  8,  1, "ALTER TABLE JMMUser CHANGE COLUMN Password Password VARCHAR(150) NULL DEFAULT NULL ;"),
        new(  9,  1, "ALTER TABLE `CommandRequest` CHANGE COLUMN `CommandID` `CommandID` text character set utf8 NOT NULL ;"),
        new(  9,  2, "ALTER TABLE `CrossRef_File_Episode` CHANGE COLUMN `FileName` `FileName` text character set utf8 NOT NULL ;"),
        new(  9,  3, "ALTER TABLE `FileNameHash` CHANGE COLUMN `FileName` `FileName` text character set utf8 NOT NULL ;"),
        new( 10,  1, "ALTER TABLE `AniDB_Category` CHANGE COLUMN `CategoryName` `CategoryName` text character set utf8 NOT NULL ;"),
        new( 10,  2, "ALTER TABLE `AniDB_Category` CHANGE COLUMN `CategoryDescription` `CategoryDescription` text character set utf8 NOT NULL ;"),
        new( 10,  3, "ALTER TABLE `AniDB_Episode` CHANGE COLUMN `RomajiName` `RomajiName` text character set utf8 NOT NULL ;"),
        new( 10,  4, "ALTER TABLE `AniDB_Episode` CHANGE COLUMN `EnglishName` `EnglishName` text character set utf8 NOT NULL ;"),
        new( 10,  5, "ALTER TABLE `AniDB_Anime_Relation` CHANGE COLUMN `RelationType` `RelationType` text character set utf8 NOT NULL ;"),
        new( 10,  6, "ALTER TABLE `AniDB_Character` CHANGE COLUMN `CharName` `CharName` text character set utf8 NOT NULL ;"),
        new( 10,  7, "ALTER TABLE `AniDB_Seiyuu` CHANGE COLUMN `SeiyuuName` `SeiyuuName` text character set utf8 NOT NULL ;"),
        new( 10,  8, "ALTER TABLE `AniDB_File` CHANGE COLUMN `File_Description` `File_Description` text character set utf8 NOT NULL ;"),
        new( 10,  9, "ALTER TABLE `AniDB_File` CHANGE COLUMN `Anime_GroupName` `Anime_GroupName` text character set utf8 NOT NULL ;"),
        new( 10, 10, "ALTER TABLE `AniDB_File` CHANGE COLUMN `Anime_GroupNameShort` `Anime_GroupNameShort` text character set utf8 NOT NULL ;"),
        new( 10, 11, "ALTER TABLE `AniDB_File` CHANGE COLUMN `FileName` `FileName` text character set utf8 NOT NULL ;"),
        new( 10, 12, "ALTER TABLE `AniDB_GroupStatus` CHANGE COLUMN `GroupName` `GroupName` text character set utf8 NOT NULL ;"),
        new( 10, 13, "ALTER TABLE `AniDB_ReleaseGroup` CHANGE COLUMN `GroupName` `GroupName` text character set utf8 NOT NULL ;"),
        new( 10, 14, "ALTER TABLE `AniDB_ReleaseGroup` CHANGE COLUMN `GroupNameShort` `GroupNameShort` text character set utf8 NOT NULL ;"),
        new( 10, 15, "ALTER TABLE `AniDB_ReleaseGroup` CHANGE COLUMN `URL` `URL` text character set utf8 NOT NULL ;"),
        new( 10, 16, "ALTER TABLE `AnimeGroup` CHANGE COLUMN `GroupName` `GroupName` text character set utf8 NOT NULL ;"),
        new( 10, 17, "ALTER TABLE `AnimeGroup` CHANGE COLUMN `SortName` `SortName` text character set utf8 NOT NULL ;"),
        new( 10, 18, "ALTER TABLE `CommandRequest` CHANGE COLUMN `CommandID` `CommandID` text character set utf8 NOT NULL ;"),
        new( 10, 19, "ALTER TABLE `CrossRef_File_Episode` CHANGE COLUMN `FileName` `FileName` text character set utf8 NOT NULL ;"),
        new( 10, 20, "ALTER TABLE `FileNameHash` CHANGE COLUMN `FileName` `FileName` text character set utf8 NOT NULL ;"),
        new( 10, 21, "ALTER TABLE `ImportFolder` CHANGE COLUMN `ImportFolderLocation` `ImportFolderLocation` text character set utf8 NOT NULL ;"),
        new( 10, 22, "ALTER TABLE `DuplicateFile` CHANGE COLUMN `FilePathFile1` `FilePathFile1` text character set utf8 NOT NULL ;"),
        new( 10, 23, "ALTER TABLE `DuplicateFile` CHANGE COLUMN `FilePathFile2` `FilePathFile2` text character set utf8 NOT NULL ;"),
        new( 10, 24, "ALTER TABLE `TvDB_Episode` CHANGE COLUMN `Filename` `Filename` text character set utf8 NOT NULL ;"),
        new( 10, 25, "ALTER TABLE `TvDB_Episode` CHANGE COLUMN `EpisodeName` `EpisodeName` text character set utf8 NOT NULL ;"),
        new( 10, 26, "ALTER TABLE `TvDB_Series` CHANGE COLUMN `SeriesName` `SeriesName` text character set utf8 NOT NULL ;"),
        new( 10, 27, "ALTER TABLE `DuplicateFile` CHANGE COLUMN `FilePathFile2` `FilePathFile2` text character set utf8 NOT NULL ;"),
        new( 10, 28, "ALTER TABLE `DuplicateFile` CHANGE COLUMN `FilePathFile2` `FilePathFile2` text character set utf8 NOT NULL ;"),
        new( 11,  1, "ALTER TABLE `ImportFolder` ADD `IsWatched` int NULL ;"),
        new( 11,  2, "UPDATE ImportFolder SET IsWatched = 1 ;"),
        new( 11,  3, "ALTER TABLE `ImportFolder` CHANGE COLUMN `IsWatched` `IsWatched` int NOT NULL ;"),
        new( 12,  1, "CREATE TABLE CrossRef_AniDB_MAL( CrossRef_AniDB_MALID INT NOT NULL AUTO_INCREMENT, AnimeID int NOT NULL, MALID int NOT NULL, MALTitle text, CrossRefSource int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_MALID`) ) ; "),
        new( 12,  2, "ALTER TABLE `CrossRef_AniDB_MAL` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_MAL_AnimeID` (`AnimeID` ASC) ;"),
        new( 12,  3, "ALTER TABLE `CrossRef_AniDB_MAL` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_MAL_MALID` (`MALID` ASC) ;"),
        new( 13,  1, "drop table `CrossRef_AniDB_MAL`;"),
        new( 13,  2, "CREATE TABLE CrossRef_AniDB_MAL( CrossRef_AniDB_MALID INT NOT NULL AUTO_INCREMENT, AnimeID int NOT NULL, MALID int NOT NULL, MALTitle text, StartEpisodeType int NOT NULL, StartEpisodeNumber int NOT NULL, CrossRefSource int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_MALID`) ) ; "),
        new( 13,  3, "ALTER TABLE `CrossRef_AniDB_MAL` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_MAL_AnimeID` (`AnimeID` ASC) ;"),
        new( 13,  4, "ALTER TABLE `CrossRef_AniDB_MAL` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_MAL_Anime` (`MALID` ASC, `AnimeID` ASC, `StartEpisodeType` ASC, `StartEpisodeNumber` ASC) ;"),
        new( 14,  1, "CREATE TABLE Playlist( PlaylistID INT NOT NULL AUTO_INCREMENT, PlaylistName text character set utf8, PlaylistItems text character set utf8, DefaultPlayOrder int NOT NULL, PlayWatched int NOT NULL, PlayUnwatched int NOT NULL, PRIMARY KEY (`PlaylistID`) ) ; "),
        new( 15,  1, "ALTER TABLE `AnimeSeries` ADD `SeriesNameOverride` text NULL ;"),
        new( 16,  1, "CREATE TABLE BookmarkedAnime( BookmarkedAnimeID INT NOT NULL AUTO_INCREMENT, AnimeID int NOT NULL, Priority int NOT NULL, Notes text character set utf8, Downloading int NOT NULL, PRIMARY KEY (`BookmarkedAnimeID`) ) ; "),
        new( 16,  2, "ALTER TABLE `BookmarkedAnime` ADD UNIQUE INDEX `UIX_BookmarkedAnime_AnimeID` (`AnimeID` ASC) ;"),
        new( 17,  1, "ALTER TABLE `VideoLocal` ADD `DateTimeCreated` datetime NULL ;"),
        new( 17,  2, "UPDATE VideoLocal SET DateTimeCreated = DateTimeUpdated ;"),
        new( 17,  3, "ALTER TABLE `VideoLocal` CHANGE COLUMN `DateTimeCreated` `DateTimeCreated` datetime NOT NULL ;"),
        new( 18,  1, "CREATE TABLE `CrossRef_AniDB_TvDB_Episode` ( `CrossRef_AniDB_TvDB_EpisodeID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `AniDBEpisodeID` int NOT NULL, `TvDBEpisodeID` int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TvDB_EpisodeID`) ) ; "),
        new( 18,  2, "ALTER TABLE `CrossRef_AniDB_TvDB_Episode` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_TvDB_Episode_AniDBEpisodeID` (`AniDBEpisodeID` ASC) ;"),
        new( 19,  1, "CREATE TABLE `AniDB_MylistStats` ( `AniDB_MylistStatsID` INT NOT NULL AUTO_INCREMENT, `Animes` int NOT NULL, `Episodes` int NOT NULL, `Files` int NOT NULL, `SizeOfFiles` bigint NOT NULL, `AddedAnimes` int NOT NULL, `AddedEpisodes` int NOT NULL, `AddedFiles` int NOT NULL, `AddedGroups` int NOT NULL, `LeechPct` int NOT NULL, `GloryPct` int NOT NULL, `ViewedPct` int NOT NULL, `MylistPct` int NOT NULL, `ViewedMylistPct` int NOT NULL, `EpisodesViewed` int NOT NULL, `Votes` int NOT NULL, `Reviews` int NOT NULL, `ViewiedLength` int NOT NULL, PRIMARY KEY (`AniDB_MylistStatsID`) ) ; "),
        new( 20,  1, "CREATE TABLE `FileFfdshowPreset` ( `FileFfdshowPresetID` INT NOT NULL AUTO_INCREMENT, `Hash` varchar(50) NOT NULL, `FileSize` bigint NOT NULL, `Preset` text character set utf8, PRIMARY KEY (`FileFfdshowPresetID`) ) ; "),
        new( 20,  2, "ALTER TABLE `FileFfdshowPreset` ADD UNIQUE INDEX `UIX_FileFfdshowPreset_Hash` (`Hash` ASC, `FileSize` ASC) ;"),
        new( 21,  1, "ALTER TABLE `AniDB_Anime` ADD `DisableExternalLinksFlag` int NULL ;"),
        new( 21,  2, "UPDATE AniDB_Anime SET DisableExternalLinksFlag = 0 ;"),
        new( 21,  3, "ALTER TABLE `AniDB_Anime` CHANGE COLUMN `DisableExternalLinksFlag` `DisableExternalLinksFlag` int NOT NULL ;"),
        new( 22,  1, "ALTER TABLE `AniDB_File` ADD `FileVersion` int NULL ;"),
        new( 22,  2, "UPDATE AniDB_File SET FileVersion = 1 ;"),
        new( 22,  3, "ALTER TABLE `AniDB_File` CHANGE COLUMN `FileVersion` `FileVersion` int NOT NULL ;"),
        new( 23,  1, "CREATE TABLE RenameScript( RenameScriptID INT NOT NULL AUTO_INCREMENT, ScriptName text character set utf8, Script text character set utf8, IsEnabledOnImport int NOT NULL, PRIMARY KEY (`RenameScriptID`) ) ; "),
        new( 24,  1, "ALTER TABLE `AniDB_File` ADD `IsCensored` int NULL ;"),
        new( 24,  2, "ALTER TABLE `AniDB_File` ADD `IsDeprecated` int NULL ;"),
        new( 24,  3, "ALTER TABLE `AniDB_File` ADD `InternalVersion` int NULL ;"),
        new( 24,  4, "UPDATE AniDB_File SET IsCensored = 0 ;"),
        new( 24,  5, "UPDATE AniDB_File SET IsDeprecated = 0 ;"),
        new( 24,  6, "UPDATE AniDB_File SET InternalVersion = 1 ;"),
        new( 24,  7, "ALTER TABLE `AniDB_File` CHANGE COLUMN `IsCensored` `IsCensored` int NOT NULL ;"),
        new( 24,  8, "ALTER TABLE `AniDB_File` CHANGE COLUMN `IsDeprecated` `IsDeprecated` int NOT NULL ;"),
        new( 24,  9, "ALTER TABLE `AniDB_File` CHANGE COLUMN `InternalVersion` `InternalVersion` int NOT NULL ;"),
        new( 25,  1, "ALTER TABLE `VideoLocal` ADD `IsVariation` int NULL ;"),
        new( 25,  2, "UPDATE VideoLocal SET IsVariation = 0 ;"),
        new( 25,  3, "ALTER TABLE `VideoLocal` CHANGE COLUMN `IsVariation` `IsVariation` int NOT NULL ;"),
        new( 26,  1, "CREATE TABLE AniDB_Recommendation( AniDB_RecommendationID INT NOT NULL AUTO_INCREMENT, AnimeID int NOT NULL, UserID int NOT NULL, RecommendationType int NOT NULL, RecommendationText text character set utf8, PRIMARY KEY (`AniDB_RecommendationID`) ) ; "),
        new( 26,  2, "ALTER TABLE `AniDB_Recommendation` ADD UNIQUE INDEX `UIX_AniDB_Recommendation` (`AnimeID` ASC, `UserID` ASC) ;"),
        new( 27,  1, "update CrossRef_File_Episode SET CrossRefSource=1 WHERE Hash IN (Select Hash from AniDB_File) AND CrossRefSource=2 ;"),
        new( 28,  1, "CREATE TABLE LogMessage( LogMessageID INT NOT NULL AUTO_INCREMENT, LogType text character set utf8, LogContent text character set utf8, LogDate datetime NOT NULL, PRIMARY KEY (`LogMessageID`) ) ; "),
        new( 29,  1, "CREATE TABLE CrossRef_AniDB_TvDBV2( CrossRef_AniDB_TvDBV2ID INT NOT NULL AUTO_INCREMENT, AnimeID int NOT NULL, AniDBStartEpisodeType int NOT NULL, AniDBStartEpisodeNumber int NOT NULL, TvDBID int NOT NULL, TvDBSeasonNumber int NOT NULL, TvDBStartEpisodeNumber int NOT NULL, TvDBTitle text character set utf8, CrossRefSource int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TvDBV2ID`) ) ; "),
        new( 29,  2, "ALTER TABLE `CrossRef_AniDB_TvDBV2` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_TvDBV2` (`AnimeID` ASC, `TvDBID` ASC, `TvDBSeasonNumber` ASC, `TvDBStartEpisodeNumber` ASC, `AniDBStartEpisodeType` ASC, `AniDBStartEpisodeNumber` ASC) ;"),
        new( 29,  3),
        new( 30,  1, "ALTER TABLE `GroupFilter` ADD `Locked` int NULL ;"),
        new( 31,  1, "ALTER TABLE VideoInfo ADD FullInfo varchar(10000) NULL"),
        new( 32,  1, "CREATE TABLE CrossRef_AniDB_TraktV2( CrossRef_AniDB_TraktV2ID INT NOT NULL AUTO_INCREMENT, AnimeID int NOT NULL, AniDBStartEpisodeType int NOT NULL, AniDBStartEpisodeNumber int NOT NULL, TraktID varchar(100) character set utf8, TraktSeasonNumber int NOT NULL, TraktStartEpisodeNumber int NOT NULL, TraktTitle text character set utf8, CrossRefSource int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TraktV2ID`) ) ; "),
        new( 32,  2, "ALTER TABLE `CrossRef_AniDB_TraktV2` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_TraktV2` (`AnimeID` ASC, `TraktSeasonNumber` ASC, `TraktStartEpisodeNumber` ASC, `AniDBStartEpisodeType` ASC, `AniDBStartEpisodeNumber` ASC) ;"),
        new( 32,  3),
        new( 33,  1, "CREATE TABLE `CrossRef_AniDB_Trakt_Episode` ( `CrossRef_AniDB_Trakt_EpisodeID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `AniDBEpisodeID` int NOT NULL, `TraktID` varchar(100) character set utf8, `Season` int NOT NULL, `EpisodeNumber` int NOT NULL, PRIMARY KEY (`CrossRef_AniDB_Trakt_EpisodeID`) ) ; "),
        new( 33,  2, "ALTER TABLE `CrossRef_AniDB_Trakt_Episode` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_Trakt_Episode_AniDBEpisodeID` (`AniDBEpisodeID` ASC) ;"),
        new( 34,  1),
        new( 35,  1, "CREATE TABLE `CustomTag` ( `CustomTagID` INT NOT NULL AUTO_INCREMENT, `TagName` text character set utf8, `TagDescription` text character set utf8, PRIMARY KEY (`CustomTagID`) ) ; "),
        new( 35,  2, "CREATE TABLE `CrossRef_CustomTag` ( `CrossRef_CustomTagID` INT NOT NULL AUTO_INCREMENT, `CustomTagID` int NOT NULL, `CrossRefID` int NOT NULL, `CrossRefType` int NOT NULL, PRIMARY KEY (`CrossRef_CustomTagID`) ) ; "),
        new( 36,  1, $"ALTER DATABASE {ISettingsProvider.Instance.GetSettings().Database.Schema} CHARACTER SET = utf8mb4 COLLATE = utf8mb4_unicode_ci;"),
        new( 37,  1, "ALTER TABLE `CrossRef_AniDB_MAL` DROP INDEX `UIX_CrossRef_AniDB_MAL_AnimeID` ;"),
        new( 37,  2, "ALTER TABLE `CrossRef_AniDB_MAL` DROP INDEX `UIX_CrossRef_AniDB_MAL_Anime` ;"),
        new( 37,  3, "ALTER TABLE `CrossRef_AniDB_MAL` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_MAL_MALID` (`MALID` ASC) ;"),
        new( 37,  4, "ALTER TABLE `CrossRef_AniDB_MAL` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_MAL_Anime` (`AnimeID` ASC, `StartEpisodeType` ASC, `StartEpisodeNumber` ASC) ;"),
        new( 38,  1, "ALTER TABLE AniDB_Anime_Tag ADD Weight int NULL"),
        new( 39,  1, DatabaseFixes.PopulateTagWeight),
        new( 40,  1, "ALTER TABLE Trakt_Episode ADD TraktID int NULL"),
        new( 41,  1),
        new( 42,  1, "drop table `LogMessage`;"),
        new( 43,  1, "ALTER TABLE AnimeSeries ADD DefaultFolder text character set utf8"),
        new( 44,  1, "ALTER TABLE JMMUser ADD PlexUsers text character set utf8"),
        new( 45,  1, "ALTER TABLE `GroupFilter` ADD `FilterType` int NULL ;"),
        new( 45,  2, "UPDATE GroupFilter SET FilterType = 1 ;"),
        new( 45,  3, "ALTER TABLE `GroupFilter` CHANGE COLUMN `FilterType` `FilterType` int NOT NULL ;"),
        new( 45,  4),
        new( 46,  1, "ALTER TABLE `AniDB_Anime` ADD `ContractVersion` int NOT NULL DEFAULT 0"),
        new( 46,  2, "ALTER TABLE `AniDB_Anime` ADD `ContractString` mediumtext character set utf8 NULL"),
        new( 46,  3, "ALTER TABLE `AnimeGroup` ADD `ContractVersion` int NOT NULL DEFAULT 0"),
        new( 46,  4, "ALTER TABLE `AnimeGroup` ADD `ContractString` mediumtext character set utf8 NULL"),
        new( 46,  5, "ALTER TABLE `AnimeGroup_User` ADD `PlexContractVersion` int NOT NULL DEFAULT 0"),
        new( 46,  6, "ALTER TABLE `AnimeGroup_User` ADD `PlexContractString` mediumtext character set utf8 NULL"),
        new( 46,  7, "ALTER TABLE `AnimeGroup_User` ADD `KodiContractVersion` int NOT NULL DEFAULT 0"),
        new( 46,  8, "ALTER TABLE `AnimeGroup_User` ADD `KodiContractString` mediumtext character set utf8 NULL"),
        new( 46,  9, "ALTER TABLE `AnimeSeries` ADD `ContractVersion` int NOT NULL DEFAULT 0"),
        new( 46, 10, "ALTER TABLE `AnimeSeries` ADD `ContractString` mediumtext character set utf8 NULL"),
        new( 46, 11, "ALTER TABLE `AnimeSeries_User` ADD `PlexContractVersion` int NOT NULL DEFAULT 0"),
        new( 46, 12, "ALTER TABLE `AnimeSeries_User` ADD `PlexContractString` mediumtext character set utf8 NULL"),
        new( 46, 13, "ALTER TABLE `AnimeSeries_User` ADD `KodiContractVersion` int NOT NULL DEFAULT 0"),
        new( 46, 14, "ALTER TABLE `AnimeSeries_User` ADD `KodiContractString` mediumtext character set utf8 NULL"),
        new( 46, 15, "ALTER TABLE `GroupFilter` ADD `GroupsIdsVersion` int NOT NULL DEFAULT 0"),
        new( 46, 16, "ALTER TABLE `GroupFilter` ADD `GroupsIdsString` mediumtext character set utf8 NULL"),
        new( 46, 17, "ALTER TABLE `AnimeEpisode_User` ADD `ContractVersion` int NOT NULL DEFAULT 0"),
        new( 46, 18, "ALTER TABLE `AnimeEpisode_User` ADD `ContractString` mediumtext character set utf8 NULL"),
        new( 47,  1, "ALTER TABLE `AnimeEpisode` ADD `PlexContractVersion` int NOT NULL DEFAULT 0"),
        new( 47,  2, "ALTER TABLE `AnimeEpisode` ADD `PlexContractString` mediumtext character set utf8 NULL"),
        new( 47,  3, "ALTER TABLE `VideoLocal` ADD `MediaVersion` int NOT NULL DEFAULT 0"),
        new( 47,  4, "ALTER TABLE `VideoLocal` ADD `MediaString` mediumtext character set utf8 NULL"),
        new( 48,  1, "ALTER TABLE `AnimeSeries_User` DROP COLUMN `KodiContractVersion`"),
        new( 48,  2, "ALTER TABLE `AnimeSeries_User` DROP COLUMN `KodiContractString`"),
        new( 48,  3, "ALTER TABLE `AnimeGroup_User` DROP COLUMN `KodiContractVersion`"),
        new( 48,  4, "ALTER TABLE `AnimeGroup_User` DROP COLUMN `KodiContractString`"),
        new( 49,  1, "ALTER TABLE AnimeSeries ADD LatestEpisodeAirDate datetime NULL"),
        new( 49,  2, "ALTER TABLE AnimeGroup ADD LatestEpisodeAirDate datetime NULL"),
        new( 50,  1, "ALTER TABLE `GroupFilter` ADD `GroupConditionsVersion` int NOT NULL DEFAULT 0"),
        new( 50,  2, "ALTER TABLE `GroupFilter` ADD `GroupConditions` mediumtext character set utf8 NULL"),
        new( 50,  3, "ALTER TABLE `GroupFilter` ADD `ParentGroupFilterID` int NULL"),
        new( 50,  4, "ALTER TABLE `GroupFilter` ADD `InvisibleInClients` int NOT NULL DEFAULT 0"),
        new( 50,  5, "ALTER TABLE `GroupFilter` ADD `SeriesIdsVersion` int NOT NULL DEFAULT 0"),
        new( 50,  6, "ALTER TABLE `GroupFilter` ADD `SeriesIdsString` mediumtext character set utf8 NULL"),
        new( 51,  1, "ALTER TABLE `AniDB_Anime` ADD `ContractBlob` mediumblob NULL"),
        new( 51,  2, "ALTER TABLE `AniDB_Anime` ADD `ContractSize` int NOT NULL DEFAULT 0"),
        new( 51,  3, "ALTER TABLE `AniDB_Anime` DROP COLUMN `ContractString`"),
        new( 51,  4, "ALTER TABLE `VideoLocal` ADD `MediaBlob` mediumblob NULL"),
        new( 51,  5, "ALTER TABLE `VideoLocal` ADD `MediaSize` int NOT NULL DEFAULT 0"),
        new( 51,  6, "ALTER TABLE `VideoLocal` DROP COLUMN `MediaString`"),
        new( 51,  7, "ALTER TABLE `AnimeEpisode` ADD `PlexContractBlob` mediumblob NULL"),
        new( 51,  8, "ALTER TABLE `AnimeEpisode` ADD `PlexContractSize` int NOT NULL DEFAULT 0"),
        new( 51,  9, "ALTER TABLE `AnimeEpisode` DROP COLUMN `PlexContractString`"),
        new( 51, 10, "ALTER TABLE `AnimeEpisode_User` ADD `ContractBlob` mediumblob NULL"),
        new( 51, 11, "ALTER TABLE `AnimeEpisode_User` ADD `ContractSize` int NOT NULL DEFAULT 0"),
        new( 51, 12, "ALTER TABLE `AnimeEpisode_User` DROP COLUMN `ContractString`"),
        new( 51, 13, "ALTER TABLE `AnimeSeries` ADD `ContractBlob` mediumblob NULL"),
        new( 51, 14, "ALTER TABLE `AnimeSeries` ADD `ContractSize` int NOT NULL DEFAULT 0"),
        new( 51, 15, "ALTER TABLE `AnimeSeries` DROP COLUMN `ContractString`"),
        new( 51, 16, "ALTER TABLE `AnimeSeries_User` ADD `PlexContractBlob` mediumblob NULL"),
        new( 51, 17, "ALTER TABLE `AnimeSeries_User` ADD `PlexContractSize` int NOT NULL DEFAULT 0"),
        new( 51, 18, "ALTER TABLE `AnimeSeries_User` DROP COLUMN `PlexContractString`"),
        new( 51, 19, "ALTER TABLE `AnimeGroup_User` ADD `PlexContractBlob` mediumblob NULL"),
        new( 51, 20, "ALTER TABLE `AnimeGroup_User` ADD `PlexContractSize` int NOT NULL DEFAULT 0"),
        new( 51, 21, "ALTER TABLE `AnimeGroup_User` DROP COLUMN `PlexContractString`"),
        new( 51, 22, "ALTER TABLE `AnimeGroup` ADD `ContractBlob` mediumblob NULL"),
        new( 51, 23, "ALTER TABLE `AnimeGroup` ADD `ContractSize` int NOT NULL DEFAULT 0"),
        new( 51, 24, "ALTER TABLE `AnimeGroup` DROP COLUMN `ContractString`"),
        new( 52,  1, "ALTER TABLE `AniDB_Anime` DROP COLUMN `AllCategories`"),
        new( 53,  1, DatabaseFixes.DeleteSeriesUsersWithoutSeries),
        new( 54,  1, "CREATE TABLE `VideoLocal_Place` ( `VideoLocal_Place_ID` INT NOT NULL AUTO_INCREMENT, `VideoLocalID` int NOT NULL, `FilePath` text character set utf8 NOT NULL, `ImportFolderID` int NOT NULL, `ImportFolderType` int NOT NULL, PRIMARY KEY (`VideoLocal_Place_ID`) ) ; "),
        new( 54,  2, "ALTER TABLE `VideoLocal` ADD `FileName` text character set utf8 NOT NULL"),
        new( 54,  3, "ALTER TABLE `VideoLocal` ADD `VideoCodec` varchar(100) NOT NULL DEFAULT ''"),
        new( 54,  4, "ALTER TABLE `VideoLocal` ADD `VideoBitrate` varchar(100) NOT NULL DEFAULT ''"),
        new( 54,  5, "ALTER TABLE `VideoLocal` ADD `VideoBitDepth` varchar(100) NOT NULL DEFAULT ''"),
        new( 54,  6, "ALTER TABLE `VideoLocal` ADD `VideoFrameRate` varchar(100) NOT NULL DEFAULT ''"),
        new( 54,  7, "ALTER TABLE `VideoLocal` ADD `VideoResolution` varchar(100) NOT NULL DEFAULT ''"),
        new( 54,  8, "ALTER TABLE `VideoLocal` ADD `AudioCodec` varchar(100) NOT NULL DEFAULT ''"),
        new( 54,  9, "ALTER TABLE `VideoLocal` ADD `AudioBitrate` varchar(100) NOT NULL DEFAULT ''"),
        new( 54, 10, "ALTER TABLE `VideoLocal` ADD `Duration` bigint NOT NULL DEFAULT 0"),
        new( 54, 11, "INSERT INTO `VideoLocal_Place` (`VideoLocalID`, `FilePath`, `ImportFolderID`, `ImportFolderType`) SELECT `VideoLocalID`, `FilePath`, `ImportFolderID`, 1 as `ImportFolderType` FROM `VideoLocal`"),
        new( 54, 12, "ALTER TABLE `VideoLocal` DROP COLUMN `FilePath`"),
        new( 54, 13, "ALTER TABLE `VideoLocal` DROP COLUMN `ImportFolderID`"),
        new( 54, 14, "CREATE TABLE `CloudAccount` ( `CloudID` INT NOT NULL AUTO_INCREMENT,  `ConnectionString` text character set utf8 NOT NULL,  `Provider` varchar(100) NOT NULL DEFAULT '', `Name` varchar(256) NOT NULL DEFAULT '',  PRIMARY KEY (`CloudID`) ) ; "),
        new( 54, 15, "ALTER TABLE `ImportFolder` ADD `CloudID` int NULL"),
        new( 54, 16, "ALTER TABLE `VideoLocal_User` MODIFY COLUMN `WatchedDate` datetime NULL"),
        new( 54, 17, "ALTER TABLE `VideoLocal_User` ADD `ResumePosition` bigint NOT NULL DEFAULT 0"),
        new( 54, 17, "ALTER TABLE `VideoLocal_User` ADD `ResumePosition` bigint NOT NULL DEFAULT 0"),
        new( 54, 18, "UPDATE `VideoLocal` INNER JOIN `VideoInfo` ON `VideoLocal`.`Hash`=`VideoInfo`.`Hash` SET `VideoLocal`.`FileName`=`VideoInfo`.`FileName`,`VideoLocal`.`VideoCodec`=`VideoInfo`.`VideoCodec`,`VideoLocal`.`VideoBitrate`=`VideoInfo`.`VideoBitrate`,`VideoLocal`.`VideoBitDepth`=`VideoInfo`.`VideoBitDepth`,`VideoLocal`.`VideoFrameRate`=`VideoInfo`.`VideoFrameRate`,`VideoLocal`.`VideoResolution`=`VideoInfo`.`VideoResolution`,`VideoLocal`.`AudioCodec`=`VideoInfo`.`AudioCodec`,`VideoLocal`.`AudioBitrate`=`VideoInfo`.`AudioBitrate`,`VideoLocal`.`Duration`=`VideoInfo`.`Duration`"),
        new( 54, 19, "DROP TABLE `VideoInfo`"),
        new( 55,  1, "ALTER TABLE `VideoLocal` DROP INDEX `UIX_VideoLocal_Hash` ;"),
        new( 55,  2, "ALTER TABLE `VideoLocal` ADD INDEX `IX_VideoLocal_Hash` (`Hash` ASC) ;"),
        new( 56,  1, "CREATE TABLE `AuthTokens` ( `AuthID` INT NOT NULL AUTO_INCREMENT, `UserID` int NOT NULL, `DeviceName` text character set utf8, `Token` text character set utf8, PRIMARY KEY (`AuthID`) ) ; "),
        new( 57,  1, "CREATE TABLE `Scan` ( `ScanID` INT NOT NULL AUTO_INCREMENT, `CreationTime` datetime NOT NULL, `ImportFolders` text character set utf8, `Status` int NOT NULL, PRIMARY KEY (`ScanID`) ) ; "),
        new( 57,  2, "CREATE TABLE `ScanFile` ( `ScanFileID` INT NOT NULL AUTO_INCREMENT, `ScanID` int NOT NULL, `ImportFolderID` int NOT NULL, `VideoLocal_Place_ID` int NOT NULL, `FullName` text character set utf8, `FileSize` bigint NOT NULL, `Status` int NOT NULL, `CheckDate` datetime NULL, `Hash` text character set utf8, `HashResult` text character set utf8 NULL, PRIMARY KEY (`ScanFileID`) ) ; "),
        new( 57,  3, "ALTER TABLE `ScanFile` ADD  INDEX `UIX_ScanFileStatus` (`ScanID` ASC, `Status` ASC, `CheckDate` ASC) ;"),
        new( 58,  1),
        new( 59,  1, "ALTER TABLE `GroupFilter` ADD INDEX `IX_groupfilter_GroupFilterName` (`GroupFilterName`(250));"),
        new( 60,  1),
        new( 61,  1),
        new( 62,  1, "ALTER TABLE JMMUser ADD PlexToken text character set utf8"),
        new( 63,  1, "ALTER TABLE AniDB_File ADD IsChaptered INT NOT NULL DEFAULT -1"),
        new( 64,  1, "ALTER TABLE `CrossRef_File_Episode` ADD INDEX `IX_Xref_Epid` (`episodeid` ASC) ;"),
        new( 64,  2, "ALTER TABLE `CrossRef_Subtitles_AniDB_File` ADD INDEX `IX_Xref_Sub_AniDBFile` (`fileid` ASC) ;"),
        new( 64,  3, "ALTER TABLE `CrossRef_Languages_AniDB_File` ADD INDEX `IX_Xref_Epid` (`fileid` ASC) ;"),
        new( 65,  1, "ALTER TABLE RenameScript ADD RenamerType varchar(255) character set utf8 NOT NULL DEFAULT 'Legacy'"),
        new( 65,  2, "ALTER TABLE RenameScript ADD ExtraData TEXT character set utf8"),
        new( 66,  1, "ALTER TABLE `AniDB_Anime_Character` ADD INDEX `IX_AniDB_Anime_Character_CharID` (`CharID` ASC) ;"),
        new( 67,  1, "ALTER TABLE `TvDB_Episode` ADD `Rating` int NULL"),
        new( 67,  2, "ALTER TABLE `TvDB_Episode` ADD `AirDate` datetime NULL"),
        new( 67,  3, "ALTER TABLE `TvDB_Episode` DROP COLUMN `FirstAired`"),
        new( 67,  4),
        new( 68,  1, "ALTER TABLE `AnimeSeries` ADD `AirsOn` TEXT character set utf8 NULL"),
        new( 69,  1, "DROP TABLE `Trakt_ImageFanart`"),
        new( 69,  2, "DROP TABLE `Trakt_ImagePoster`"),
        new( 70,  1, "CREATE TABLE `AnimeCharacter` ( `CharacterID` INT NOT NULL AUTO_INCREMENT, `AniDBID` INT NOT NULL, `Name` text character set utf8 NOT NULL, `AlternateName` text character set utf8 NULL, `Description` text character set utf8 NULL, `ImagePath` text character set utf8 NULL, PRIMARY KEY (`CharacterID`) )"),
        new( 70,  2, "CREATE TABLE `AnimeStaff` ( `StaffID` INT NOT NULL AUTO_INCREMENT, `AniDBID` INT NOT NULL, `Name` text character set utf8 NOT NULL, `AlternateName` text character set utf8 NULL, `Description` text character set utf8 NULL, `ImagePath` text character set utf8 NULL, PRIMARY KEY (`StaffID`) )"),
        new( 70,  3, "CREATE TABLE `CrossRef_Anime_Staff` ( `CrossRef_Anime_StaffID` INT NOT NULL AUTO_INCREMENT, `AniDB_AnimeID` INT NOT NULL, `StaffID` INT NOT NULL, `Role` text character set utf8 NULL, `RoleID` INT, `RoleType` INT NOT NULL, `Language` text character set utf8 NOT NULL, PRIMARY KEY (`CrossRef_Anime_StaffID`) )"),
        new( 70,  4),
        new( 71,  1, "ALTER TABLE `MovieDB_Movie` ADD `Rating` INT NOT NULL DEFAULT 0"),
        new( 71,  2, "ALTER TABLE `TvDB_Series` ADD `Rating` INT NULL"),
        new( 72,  1, "ALTER TABLE `AniDB_Episode` ADD `Description` text character set utf8 NOT NULL"),
        new( 72,  2),
        new( 73,  1, DatabaseFixes.RefreshAniDBInfoFromXML),
        new( 74,  1),
        new( 74,  2, DatabaseFixes.UpdateAllStats),
        new( 75,  1),
        new( 76,  1, "CREATE TABLE `AniDB_AnimeUpdate` ( `AniDB_AnimeUpdateID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `UpdatedAt` datetime NOT NULL, PRIMARY KEY (`AniDB_AnimeUpdateID`) );"),
        new( 76,  2, "ALTER TABLE `AniDB_AnimeUpdate` ADD INDEX `UIX_AniDB_AnimeUpdate` (`AnimeID` ASC) ;"),
        new( 76,  3, DatabaseFixes.MigrateAniDB_AnimeUpdates),
        new( 77,  1),
        new( 78,  1),
        new( 79,  1),
        new( 80,  1, "ALTER TABLE `CrossRef_AniDB_MAL` DROP INDEX `UIX_CrossRef_AniDB_MAL_Anime` ;"),
        new( 80,  2, "ALTER TABLE `AniDB_Anime` ADD ( `Site_JP` text character set utf8 null, `Site_EN` text character set utf8 null, `Wikipedia_ID` text character set utf8 null, `WikipediaJP_ID` text character set utf8 null, `SyoboiID` INT NULL, `AnisonID` INT NULL, `CrunchyrollID` text character set utf8 null );"),
        new( 80,  3),
        new( 81,  1, "ALTER TABLE `VideoLocal` ADD `MyListID` INT NOT NULL DEFAULT 0"),
        new( 81,  2),
        new( 82,  1, MySQLFixUTF8),
        new( 83,  1, "ALTER TABLE `AniDB_Episode` DROP COLUMN `EnglishName`"),
        new( 83,  2, "ALTER TABLE `AniDB_Episode` DROP COLUMN `RomajiName`"),
        new( 83,  3, "CREATE TABLE `AniDB_Episode_Title` ( `AniDB_Episode_TitleID` INT NOT NULL AUTO_INCREMENT, `AniDB_EpisodeID` int NOT NULL, `Language` varchar(50) character set utf8 NOT NULL, `Title` varchar(500) character set utf8 NOT NULL, PRIMARY KEY (`AniDB_Episode_TitleID`) ) ; "),
        new( 83,  4),
        new( 84,  1, "ALTER TABLE `CrossRef_AniDB_TvDB_Episode` DROP INDEX `UIX_CrossRef_AniDB_TvDB_Episode_AniDBEpisodeID`;"),
        new( 84,  2, "RENAME TABLE `CrossRef_AniDB_TvDB_Episode` TO `CrossRef_AniDB_TvDB_Episode_Override`;"),
        new( 84,  3, "ALTER TABLE `CrossRef_AniDB_TvDB_Episode_Override` DROP COLUMN `AnimeID`"),
        new( 84,  4, "ALTER TABLE `CrossRef_AniDB_TvDB_Episode_Override` CHANGE `CrossRef_AniDB_TvDB_EpisodeID` `CrossRef_AniDB_TvDB_Episode_OverrideID` INT NOT NULL AUTO_INCREMENT;"),
        new( 84,  5, "ALTER TABLE `CrossRef_AniDB_TvDB_Episode_Override` ADD UNIQUE INDEX `UIX_AniDB_TvDB_Episode_Override_AniDBEpisodeID_TvDBEpisodeID` (`AniDBEpisodeID` ASC, `TvDBEpisodeID` ASC);"),
        new( 84,  6, "DROP TABLE `CrossRef_AniDB_TvDB`;"),
        new( 84,  7, "CREATE TABLE `CrossRef_AniDB_TvDB` ( `CrossRef_AniDB_TvDBID` INT NOT NULL AUTO_INCREMENT, `AniDBID` int NOT NULL, `TvDBID` int NOT NULL, `CrossRefSource` INT NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TvDBID`));"),
        new( 84,  8, "ALTER TABLE `CrossRef_AniDB_TvDB` ADD UNIQUE INDEX `UIX_AniDB_TvDB_AniDBID_TvDBID` (`AniDBID` ASC, `TvDBID` ASC);"),
        new( 84,  9, "CREATE TABLE `CrossRef_AniDB_TvDB_Episode` ( `CrossRef_AniDB_TvDB_EpisodeID` INT NOT NULL AUTO_INCREMENT, `AniDBEpisodeID` int NOT NULL, `TvDBEpisodeID` int NOT NULL, `MatchRating` INT NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TvDB_EpisodeID`) );"),
        new( 84, 10, "ALTER TABLE `CrossRef_AniDB_TvDB_Episode` ADD UNIQUE INDEX `UIX_CrossRef_AniDB_TvDB_Episode_AniDBID_TvDBID` ( `AniDBEpisodeID` ASC, `TvDBEpisodeID` ASC);"),
        new( 84, 11),
        new( 85,  1),
        new( 86,  1),
        new( 87,  1, "ALTER TABLE `AniDB_File` CHANGE COLUMN `File_AudioCodec` `File_AudioCodec` VARCHAR(500) NOT NULL;"),
        new( 88,  1, "ALTER TABLE `AnimeSeries` ADD `UpdatedAt` datetime NOT NULL DEFAULT '2000-01-01 00:00:00';"),
        new( 89,  1),
        new( 90,  1, "ALTER TABLE VideoLocal DROP COLUMN VideoCodec, DROP COLUMN VideoBitrate, DROP COLUMN VideoFrameRate, DROP COLUMN VideoResolution, DROP COLUMN AudioCodec, DROP COLUMN AudioBitrate, DROP COLUMN Duration;"),
        new( 91,  1, DropMALIndex),
        new( 92,  1, DropAniDBUniqueIndex),
        new( 93,  1, "CREATE TABLE `AniDB_Anime_Staff` ( `AniDB_Anime_StaffID` INT NOT NULL AUTO_INCREMENT, `AnimeID` int NOT NULL, `CreatorID` int NOT NULL, `CreatorType` varchar(50) NOT NULL, PRIMARY KEY (`AniDB_Anime_StaffID`) );"),
        new( 93,  2, DatabaseFixes.RefreshAniDBInfoFromXML),
        new( 94,  1),
        new( 95,  1, "UPDATE VideoLocal_User SET WatchedDate = NULL WHERE WatchedDate = '1970-01-01 00:00:00';"),
        new( 95,  2, "ALTER TABLE VideoLocal_User ADD WatchedCount INT NOT NULL DEFAULT 0;"),
        new( 95,  3, "ALTER TABLE VideoLocal_User ADD LastUpdated datetime NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP;"),
        new( 95,  4, "UPDATE VideoLocal_User SET WatchedCount = 1, LastUpdated = WatchedDate WHERE WatchedDate IS NOT NULL;"),
        new( 96,  1, "ALTER TABLE AnimeSeries_User ADD LastEpisodeUpdate datetime DEFAULT NULL;"),
        new( 96,  2, DatabaseFixes.FixWatchDates),
        new( 97,  1, "ALTER TABLE AnimeGroup ADD MainAniDBAnimeID INT DEFAULT NULL;"),
        new( 98,  1, "ALTER TABLE AnimeEpisode_User DROP COLUMN ContractSize, DROP COLUMN ContractBlob, DROP COLUMN ContractVersion;"),
        new( 99,  1, "ALTER TABLE `AniDB_File` DROP `File_AudioCodec`, DROP `File_VideoCodec`, DROP `File_VideoResolution`, DROP `File_FileExtension`, DROP `File_LengthSeconds`, DROP `Anime_GroupName`, DROP `Anime_GroupNameShort`, DROP `Episode_Rating`, DROP `Episode_Votes`, DROP `IsWatched`, DROP `WatchedDate`, DROP `CRC`, DROP `MD5`, DROP `SHA1`"),
        new( 99,  2, "UPDATE AniDB_File SET IsChaptered = 0 WHERE IsChaptered = -1; UPDATE AniDB_File SET IsDeprecated = 0 WHERE IsDeprecated = -1; ALTER TABLE `AniDB_File` MODIFY `IsCensored` bit NULL; ALTER TABLE `AniDB_File` MODIFY `IsDeprecated` bit not null; ALTER TABLE `AniDB_File` MODIFY `IsChaptered` bit not null"),
        new( 99,  3, "ALTER TABLE `AniDB_GroupStatus` MODIFY `Rating` decimal(6,2) NULL; UPDATE `AniDB_GroupStatus` SET `Rating` = `Rating` / 100 WHERE `Rating` > 10"),
        new( 99,  4, "ALTER TABLE `AniDB_Character` DROP COLUMN CreatorListRaw;"),
        new( 99,  5, "ALTER TABLE `AniDB_Anime_Character` DROP COLUMN EpisodeListRaw;"),
        new( 99,  6, "ALTER TABLE `AniDB_Anime` DROP COLUMN AwardList;"),
        new( 99,  7, "ALTER TABLE `AniDB_File` DROP COLUMN AnimeID;"),
        new(100,  1, "ALTER TABLE CrossRef_Languages_AniDB_File ADD LanguageName nvarchar(100) NOT NULL DEFAULT '';"),
        new(100,  2, "UPDATE CrossRef_Languages_AniDB_File c INNER JOIN Language l ON l.LanguageID = c.LanguageID SET c.LanguageName = l.LanguageName WHERE c.LanguageName = '';"),
        new(100,  3, "ALTER TABLE CrossRef_Languages_AniDB_File DROP COLUMN LanguageID;"),
        new(100,  4, "ALTER TABLE CrossRef_Subtitles_AniDB_File ADD LanguageName nvarchar(100) NOT NULL DEFAULT '';"),
        new(100,  5, "UPDATE CrossRef_Subtitles_AniDB_File c INNER JOIN Language l ON l.LanguageID = c.LanguageID SET c.LanguageName = l.LanguageName WHERE c.LanguageName = '';"),
        new(100,  6, "ALTER TABLE CrossRef_Subtitles_AniDB_File DROP COLUMN LanguageID;"),
        new(100,  7, "DROP TABLE Language;"),
        new(101,  1, "DROP TABLE AniDB_Anime_Category"),
        new(101,  2, "DROP TABLE AniDB_Anime_Review"),
        new(101,  3, "DROP TABLE AniDB_Category"),
        new(101,  4, "DROP TABLE AniDB_MylistStats"),
        new(101,  5, "DROP TABLE AniDB_Review"),
        new(101,  6, "DROP TABLE CloudAccount"),
        new(101,  7, "DROP TABLE FileFfdshowPreset"),
        new(101,  8, "DROP TABLE CrossRef_AniDB_Trakt"),
        new(101,  9, "DROP TABLE Trakt_Friend"),
        new(101, 10, "ALTER TABLE VideoLocal DROP COLUMN VideoBitDepth;"),
        new(101, 11, "ALTER TABLE AniDB_File ADD INDEX IX_AniDB_File_FileID (FileID);"),
        new(101, 12, "ALTER TABLE CrossRef_File_Episode DROP INDEX IX_Xref_Epid; ALTER TABLE CrossRef_File_Episode ADD INDEX IX_CrossRef_File_Episode_EpisodeID (EpisodeID);"),
        new(101, 13, "ALTER TABLE CrossRef_Languages_AniDB_File DROP INDEX IX_Xref_Epid;"),
        new(101, 14, "ALTER TABLE CrossRef_Subtitles_AniDB_File DROP INDEX IX_Xref_Sub_AniDBFile;"),
        new(101, 15, "ALTER TABLE GroupFilter DROP INDEX IX_groupfilter_GroupFilterName;"),
        new(101, 16, "ALTER TABLE VideoLocal DROP INDEX IX_VideoLocal_Hash; ALTER TABLE VideoLocal ADD UNIQUE INDEX UIX_VideoLocal_Hash (Hash);"),
        new(102,  1, "UPDATE AniDB_File SET File_Source = 'Web' WHERE File_Source = 'www'; UPDATE AniDB_File SET File_Source = 'BluRay' WHERE File_Source = 'Blu-ray'; UPDATE AniDB_File SET File_Source = 'LaserDisc' WHERE File_Source = 'LD'; UPDATE AniDB_File SET File_Source = 'Unknown' WHERE File_Source = 'unknown';"),
        new(103,  1, "ALTER TABLE AniDB_GroupStatus MODIFY GroupName LONGTEXT NULL; ALTER TABLE AniDB_GroupStatus MODIFY EpisodeRange LONGTEXT NULL;"),
        new(104,  1, "ALTER TABLE AniDB_Episode ADD INDEX IX_AniDB_Episode_EpisodeType (EpisodeType);"),
        new(105,  1, "ALTER TABLE AniDB_Episode_Title MODIFY Title TEXT NOT NULL"),
        new(106,  1, "ALTER TABLE VideoLocal ADD DateTimeImported datetime DEFAULT NULL;"),
        new(106,  2, "UPDATE VideoLocal v INNER JOIN CrossRef_File_Episode CRFE on v.Hash = CRFE.Hash SET DateTimeImported = DateTimeCreated;"),
        new(107,  1, "ALTER TABLE AniDB_Tag ADD Verified integer NOT NULL DEFAULT 0;"),
        new(107,  2, "ALTER TABLE AniDB_Tag ADD ParentTagID integer DEFAULT NULL;"),
        new(107,  3, "ALTER TABLE AniDB_Tag ADD TagNameOverride varchar(150) DEFAULT NULL;"),
        new(107,  4, "ALTER TABLE AniDB_Tag ADD LastUpdated datetime NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(107,  5, "ALTER TABLE AniDB_Tag DROP COLUMN Spoiler;"),
        new(107,  6, "ALTER TABLE AniDB_Tag DROP COLUMN LocalSpoiler;"),
        new(107,  7, "ALTER TABLE AniDB_Tag DROP COLUMN TagCount;"),
        new(107,  8, "ALTER TABLE AniDB_Anime_Tag ADD LocalSpoiler integer NOT NULL DEFAULT 0;"),
        new(107,  9, "ALTER TABLE AniDB_Anime_Tag DROP COLUMN Approval;"),
        new(107, 10, DatabaseFixes.FixTagParentIDsAndNameOverrides),
        new(108,  1, "ALTER TABLE AnimeEpisode ADD IsHidden integer NOT NULL DEFAULT 0;"),
        new(108,  2, "ALTER TABLE AnimeSeries_User ADD HiddenUnwatchedEpisodeCount integer NOT NULL DEFAULT 0;"),
        new(109,  1, "UPDATE VideoLocal v INNER JOIN CrossRef_File_Episode CRFE on v.Hash = CRFE.Hash SET DateTimeImported = DateTimeCreated;"),
        new(110,  1, "CREATE TABLE `AniDB_FileUpdate` ( `AniDB_FileUpdateID` INT NOT NULL AUTO_INCREMENT, `FileSize` BIGINT NOT NULL, `Hash` varchar(50) NOT NULL, `HasResponse` BIT NOT NULL, `UpdatedAt` datetime NOT NULL, PRIMARY KEY (`AniDB_FileUpdateID`) );"),
        new(110,  2, "ALTER TABLE `AniDB_FileUpdate` ADD INDEX `IX_AniDB_FileUpdate` (`FileSize` ASC, `Hash` ASC) ;"),
        new(110,  3),
        new(111,  1, "ALTER TABLE AniDB_Anime DROP COLUMN DisableExternalLinksFlag;"),
        new(111,  2, "ALTER TABLE AnimeSeries ADD DisableAutoMatchFlags integer NOT NULL DEFAULT 0;"),
        new(111,  3, "ALTER TABLE `AniDB_Anime` ADD ( `VNDBID` INT NULL, `BangumiID` INT NULL, `LianID` INT NULL, `FunimationID` text character set utf8 null, `HiDiveID` text character set utf8 null );"),
        new(112,  1, "ALTER TABLE AniDB_Anime DROP COLUMN LianID;"),
        new(112,  2, "ALTER TABLE AniDB_Anime DROP COLUMN AnimePlanetID;"),
        new(112,  3, "ALTER TABLE AniDB_Anime DROP COLUMN AnimeNfo;"),
        new(112,  4, "ALTER TABLE AniDB_Anime ADD LainID INT NULL"),
        new(113,  1, DatabaseFixes.FixEpisodeDateTimeUpdated),
        new(114,  1, "ALTER TABLE AnimeSeries ADD HiddenMissingEpisodeCount INT NOT NULL DEFAULT 0;"),
        new(114,  2, "ALTER TABLE AnimeSeries ADD HiddenMissingEpisodeCountGroups INT NOT NULL DEFAULT 0;"),
        new(114,  3, DatabaseFixes.UpdateSeriesWithHiddenEpisodes),
        new(115,  1, "UPDATE AniDB_Anime SET AirDate = NULL, BeginYear = 0 WHERE AirDate = '1970-01-01 00:00:00';"),
        new(116,  1, "ALTER TABLE JMMUser ADD AvatarImageBlob BLOB NULL;"),
        new(116,  2, "ALTER TABLE JMMUser ADD AvatarImageMetadata VARCHAR(128) NULL;"),
        new(117,  1, "ALTER TABLE VideoLocal ADD LastAVDumped datetime;"),
        new(117,  2, "ALTER TABLE VideoLocal ADD LastAVDumpVersion nvarchar(128);"),
        new(118,  1),
        new(118,  2),
        new(119,  1, "CREATE TABLE FilterPreset( FilterPresetID INT NOT NULL AUTO_INCREMENT, ParentFilterPresetID int, Name text NOT NULL, FilterType int NOT NULL, Locked bit NOT NULL, Hidden bit NOT NULL, ApplyAtSeriesLevel bit NOT NULL, Expression longtext, SortingExpression longtext, PRIMARY KEY (`FilterPresetID`) ); "),
        new(119,  2, "ALTER TABLE FilterPreset ADD INDEX IX_FilterPreset_ParentFilterPresetID (ParentFilterPresetID); ALTER TABLE FilterPreset ADD INDEX IX_FilterPreset_Name (Name(255)); ALTER TABLE FilterPreset ADD INDEX IX_FilterPreset_FilterType (FilterType); ALTER TABLE FilterPreset ADD INDEX IX_FilterPreset_LockedHidden (Locked, Hidden);"),
        new(119,  3, "DELETE FROM GroupFilter WHERE FilterType = 2; DELETE FROM GroupFilter WHERE FilterType = 16;"),
        new(119,  4),
        new(119,  5, DatabaseFixes.DropGroupFilter),
        new(120,  1, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeGroup' AND COLUMN_NAME='SortName' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeGroup DROP COLUMN SortName', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  1, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeEpisode' AND COLUMN_NAME='PlexContractVersion' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeEpisode DROP COLUMN PlexContractVersion', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  2, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeEpisode' AND COLUMN_NAME='PlexContractBlob' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeEpisode DROP COLUMN PlexContractBlob', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  3, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeEpisode' AND COLUMN_NAME='PlexContractSize' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeEpisode DROP COLUMN PlexContractSize', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  4, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeGroup_User' AND COLUMN_NAME='PlexContractVersion' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeGroup_User DROP COLUMN PlexContractVersion', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  5, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeGroup_User' AND COLUMN_NAME='PlexContractBlob' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeGroup_User DROP COLUMN PlexContractBlob', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  6, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeGroup_User' AND COLUMN_NAME='PlexContractSize' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeGroup_User DROP COLUMN PlexContractSize', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  7, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeSeries_User' AND COLUMN_NAME='PlexContractVersion' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeSeries_User DROP COLUMN PlexContractVersion', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  8, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeSeries_User' AND COLUMN_NAME='PlexContractBlob' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeSeries_User DROP COLUMN PlexContractBlob', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(121,  9, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='AnimeSeries_User' AND COLUMN_NAME='PlexContractSize' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE AnimeSeries_User DROP COLUMN PlexContractSize', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(122,  1, "ALTER TABLE CommandRequest ADD INDEX IX_CommandRequest_CommandType (CommandType); ALTER TABLE CommandRequest ADD INDEX IX_CommandRequest_Priority_Date (Priority, DateTimeUpdated);"),
        new(123,  1, "DROP TABLE CommandRequest"),
        new(124,  1, "ALTER TABLE `AnimeEpisode` ADD `EpisodeNameOverride` text NULL;"),
        new(125,  1, "DELETE FROM FilterPreset WHERE FilterType IN (16, 24, 32, 40, 64, 72)"),
        new(126,  1, "ALTER TABLE AniDB_Anime DROP COLUMN ContractVersion;ALTER TABLE AniDB_Anime DROP COLUMN ContractBlob;ALTER TABLE AniDB_Anime DROP COLUMN ContractSize;"),
        new(126,  2, "ALTER TABLE AnimeSeries DROP COLUMN ContractVersion;ALTER TABLE AnimeSeries DROP COLUMN ContractBlob;ALTER TABLE AnimeSeries DROP COLUMN ContractSize;"),
        new(126,  3, "ALTER TABLE AnimeGroup DROP COLUMN ContractVersion;ALTER TABLE AnimeGroup DROP COLUMN ContractBlob;ALTER TABLE AnimeGroup DROP COLUMN ContractSize;"),
        new(127,  1, "ALTER TABLE VideoLocal DROP COLUMN MediaSize;"),
        new(128,  1, "CREATE TABLE `AniDB_NotifyQueue` ( `AniDB_NotifyQueueID` INT NOT NULL AUTO_INCREMENT, `Type` int NOT NULL, `ID` int NOT NULL, `AddedAt` datetime NOT NULL, PRIMARY KEY (`AniDB_NotifyQueueID`) ) ; "),
        new(128,  2, "CREATE TABLE `AniDB_Message` ( `AniDB_MessageID` INT NOT NULL AUTO_INCREMENT, `MessageID` int NOT NULL, `FromUserID` int NOT NULL, `FromUserName` varchar(100) character set utf8 NOT NULL, `SentAt` datetime NOT NULL, `FetchedAt` datetime NOT NULL, `Type` int NOT NULL, `Title` text character set utf8 NOT NULL, `Body` text character set utf8 NOT NULL, `Flags` int NOT NULL DEFAULT 0, PRIMARY KEY (`AniDB_MessageID`) ) ;"),
        new(129,  1, "CREATE TABLE `CrossRef_AniDB_TMDB_Episode` ( `CrossRef_AniDB_TMDB_EpisodeID` INT NOT NULL AUTO_INCREMENT, `AnidbAnimeID` INT NOT NULL, `AnidbEpisodeID` INT NOT NULL, `TmdbShowID` INT NOT NULL, `TmdbEpisodeID` INT NOT NULL, `Ordering` INT NOT NULL, `MatchRating` INT NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TMDB_EpisodeID`) );"),
        new(129,  2, "CREATE TABLE `CrossRef_AniDB_TMDB_Movie` ( `CrossRef_AniDB_TMDB_MovieID` INT NOT NULL AUTO_INCREMENT, `AnidbAnimeID` INT NOT NULL, `AnidbEpisodeID` INT NULL, `TmdbMovieID` INT NOT NULL, `Source` INT NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TMDB_MovieID`) );"),
        new(129,  3, "CREATE TABLE `CrossRef_AniDB_TMDB_Show` ( `CrossRef_AniDB_TMDB_ShowID` INT NOT NULL AUTO_INCREMENT, `AnidbAnimeID` INT NOT NULL, `TmdbShowID` INT NOT NULL, `Source` INT NOT NULL, PRIMARY KEY (`CrossRef_AniDB_TMDB_ShowID`) );"),
        new(129,  4, "CREATE TABLE `TMDB_Image` ( `TMDB_ImageID` INT NOT NULL AUTO_INCREMENT, `TmdbMovieID` INT NULL, `TmdbEpisodeID` INT NULL, `TmdbSeasonID` INT NULL, `TmdbShowID` INT NULL, `TmdbCollectionID` INT NULL, `TmdbNetworkID` INT NULL, `TmdbCompanyID` INT NULL, `TmdbPersonID` INT NULL, `ForeignType` INT NOT NULL, `ImageType` INT NOT NULL, `IsEnabled` INT NOT NULL, `Width` INT NOT NULL, `Height` INT NOT NULL, `Language` VARCHAR(32) CHARACTER SET UTF8 NOT NULL, `RemoteFileName` VARCHAR(128) CHARACTER SET UTF8 NOT NULL, `UserRating` decimal(6,2) NOT NULL, `UserVotes` INT NOT NULL, PRIMARY KEY (`TMDB_ImageID`) );"),
        new(129,  5, "CREATE TABLE `AniDB_Anime_PreferredImage` ( `AniDB_Anime_PreferredImageID` INT NOT NULL AUTO_INCREMENT, `AnidbAnimeID` INT NOT NULL, `ImageID` INT NOT NULL, `ImageType` INT NOT NULL, `ImageSource` INT NOT NULL, PRIMARY KEY (`AniDB_Anime_PreferredImageID`) );"),
        new(129,  6, "CREATE TABLE `TMDB_Title` ( `TMDB_TitleID` INT NOT NULL AUTO_INCREMENT, `ParentID` INT NOT NULL, `ParentType` INT NOT NULL, `LanguageCode` VARCHAR(5) CHARACTER SET UTF8 NOT NULL, `CountryCode` VARCHAR(5) CHARACTER SET UTF8 NOT NULL, `Value`  VARCHAR(512) CHARACTER SET UTF8 NOT NULL, PRIMARY KEY (`TMDB_TitleID`) );"),
        new(129,  7, "CREATE TABLE `TMDB_Overview` ( `TMDB_OverviewID` INT NOT NULL AUTO_INCREMENT, `ParentID` INT NOT NULL, `ParentType` INT NOT NULL, `LanguageCode` VARCHAR(5) CHARACTER SET UTF8 NOT NULL, `CountryCode` VARCHAR(5) CHARACTER SET UTF8 NOT NULL, `Value` TEXT CHARACTER SET UTF8 NOT NULL, PRIMARY KEY (`TMDB_OverviewID`) );"),
        new(129,  8, "CREATE TABLE `TMDB_Company` ( `TMDB_CompanyID` INT NOT NULL AUTO_INCREMENT, `TmdbCompanyID` INT NOT NULL, `Name` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `CountryOfOrigin` VARCHAR(3) CHARACTER SET UTF8 NOT NULL, PRIMARY KEY (`TMDB_CompanyID`) );"),
        new(129,  9, "CREATE TABLE `TMDB_Network` ( `TMDB_NetworkID` INT NOT NULL AUTO_INCREMENT, `TmdbNetworkID` INT NOT NULL, `Name` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `CountryOfOrigin` VARCHAR(3) CHARACTER SET UTF8 NOT NULL, PRIMARY KEY (`TMDB_NetworkID`) );"),
        new(129, 10, "CREATE TABLE `TMDB_Person` ( `TMDB_PersonID` INT NOT NULL AUTO_INCREMENT, `TmdbPersonID` INT NOT NULL, `EnglishName` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `EnglishBiography` TEXT CHARACTER SET UTF8 NOT NULL, `Aliases` TEXT CHARACTER SET UTF8 NOT NULL, `Gender` INT NOT NULL, `IsRestricted` BIT NOT NULL, `BirthDay` DATE NULL, `DeathDay` DATE NULL, `PlaceOfBirth` VARCHAR(128) CHARACTER SET UTF8 NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_PersonID`) );"),
        new(129, 11, "CREATE TABLE `TMDB_Movie` ( `TMDB_MovieID` INT NOT NULL AUTO_INCREMENT, `TmdbMovieID` INT NOT NULL, `TmdbCollectionID` INT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `EnglishOverview` TEXT CHARACTER SET UTF8 NOT NULL, `OriginalTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `OriginalLanguageCode` VARCHAR(5) CHARACTER SET UTF8 NOT NULL, `IsRestricted` BIT NOT NULL, `IsVideo` BIT NOT NULL, `Genres` VARCHAR(128) CHARACTER SET UTF8 NOT NULL, `ContentRatings` VARCHAR(128) CHARACTER SET UTF8 NOT NULL, `Runtime` INT NULL, `UserRating` decimal(6,2) NOT NULL, `UserVotes` INT NOT NULL, `ReleasedAt` DATE NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_MovieID`) );"),
        new(129, 12, "CREATE TABLE `TMDB_Movie_Cast` ( `TMDB_Movie_CastID` INT NOT NULL AUTO_INCREMENT, `TmdbMovieID` INT NOT NULL, `TmdbPersonID` INT NOT NULL, `TmdbCreditID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `CharacterName` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`TMDB_Movie_CastID`) );"),
        new(129, 13, "CREATE TABLE `TMDB_Company_Entity` ( `TMDB_Company_EntityID` INT NOT NULL AUTO_INCREMENT, `TmdbCompanyID` INT NOT NULL, `TmdbEntityType` INT NOT NULL, `TmdbEntityID` INT NOT NULL, `Ordering` INT NOT NULL, `ReleasedAt` DATE NULL, PRIMARY KEY (`TMDB_Company_EntityID`) );"),
        new(129, 14, "CREATE TABLE `TMDB_Movie_Crew` ( `TMDB_Movie_CrewID` INT NOT NULL AUTO_INCREMENT, `TmdbMovieID` INT NOT NULL, `TmdbPersonID` INT NOT NULL, `TmdbCreditID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `Job` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `Department` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, PRIMARY KEY (`TMDB_Movie_CrewID`) );"),
        new(129, 15, "CREATE TABLE `TMDB_Show` ( `TMDB_ShowID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `EnglishOverview` TEXT CHARACTER SET UTF8 NOT NULL, `OriginalTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `OriginalLanguageCode` VARCHAR(5) CHARACTER SET UTF8 NOT NULL, `IsRestricted` BIT NOT NULL, `Genres` VARCHAR(128) CHARACTER SET UTF8 NOT NULL, `ContentRatings` VARCHAR(128) CHARACTER SET UTF8 NOT NULL, `EpisodeCount` INT NOT NULL, `SeasonCount` INT NOT NULL, `AlternateOrderingCount` INT NOT NULL, `UserRating` decimal(6,2) NOT NULL, `UserVotes` INT NOT NULL, `FirstAiredAt` DATE, `LastAiredAt` DATE NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_ShowID`) );"),
        new(129, 16, "CREATE TABLE `Tmdb_Show_Network` ( `TMDB_Show_NetworkID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbNetworkID` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`TMDB_Show_NetworkID`) );"),
        new(129, 17, "CREATE TABLE `TMDB_Season` ( `TMDB_SeasonID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbSeasonID` INT NOT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `EnglishOverview` TEXT CHARACTER SET UTF8 NOT NULL, `EpisodeCount` INT NOT NULL, `SeasonNumber` INT NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_SeasonID`) );"),
        new(129, 18, "CREATE TABLE `TMDB_Episode` ( `TMDB_EpisodeID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbSeasonID` INT NOT NULL, `TmdbEpisodeID` INT NOT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, EnglishOverview TEXT CHARACTER SET UTF8 NOT NULL, `SeasonNumber` INT NOT NULL, `EpisodeNumber` INT NOT NULL, `Runtime` INT NULL, `UserRating` decimal(6,2) NOT NULL, `UserVotes` INT NOT NULL, `AiredAt` DATE NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_EpisodeID`) );"),
        new(129, 19, "CREATE TABLE `TMDB_Episode_Cast` ( `TMDB_Episode_CastID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbSeasonID` INT NOT NULL, `TmdbEpisodeID` INT NOT NULL, `TmdbPersonID` INT NOT NULL, `TmdbCreditID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `CharacterName` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `IsGuestRole` BIT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`TMDB_Episode_CastID`) );"),
        new(129, 20, "CREATE TABLE `TMDB_Episode_Crew` ( `TMDB_Episode_CrewID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbSeasonID` INT NOT NULL, `TmdbEpisodeID` INT NOT NULL, `TmdbPersonID` INT NOT NULL, `TmdbCreditID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `Job` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `Department` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, PRIMARY KEY (`TMDB_Episode_CrewID`) );"),
        new(129, 21, "CREATE TABLE `TMDB_AlternateOrdering` ( `TMDB_AlternateOrderingID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbNetworkID` INT NULL, `TmdbEpisodeGroupCollectionID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `EnglishOverview` TEXT CHARACTER SET UTF8 NOT NULL, `EpisodeCount` INT NOT NULL, `SeasonCount` INT NOT NULL, `Type` INT NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_AlternateOrderingID`) );"),
        new(129, 22, "CREATE TABLE `TMDB_AlternateOrdering_Season` ( `TMDB_AlternateOrdering_SeasonID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbEpisodeGroupCollectionID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `TmdbEpisodeGroupID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `SeasonNumber` INT NOT NULL, `EpisodeCount` INT NOT NULL, `IsLocked` BIT NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_AlternateOrdering_SeasonID`) );"),
        new(129, 23, "CREATE TABLE `TMDB_AlternateOrdering_Episode` ( `TMDB_AlternateOrdering_EpisodeID` INT NOT NULL AUTO_INCREMENT, `TmdbShowID` INT NOT NULL, `TmdbEpisodeGroupCollectionID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `TmdbEpisodeGroupID` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `TmdbEpisodeID` INT NOT NULL, `SeasonNumber` INT NOT NULL, `EpisodeNumber` INT NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_AlternateOrdering_EpisodeID`) );"),
        new(129, 24, "CREATE TABLE `TMDB_Collection` ( `TMDB_CollectionID` INT NOT NULL AUTO_INCREMENT, `TmdbCollectionID` INT NOT NULL, `EnglishTitle` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `EnglishOverview` TEXT CHARACTER SET UTF8 NOT NULL, `MovieCount` INT NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`TMDB_CollectionID`) );"),
        new(129, 25, "CREATE TABLE `TMDB_Collection_Movie` ( `TMDB_Collection_MovieID` INT NOT NULL AUTO_INCREMENT, `TmdbCollectionID` INT NOT NULL, `TmdbMovieID` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`TMDB_Collection_MovieID`) );"),
        new(129, 26, "INSERT INTO `CrossRef_AniDB_TMDB_Movie` ( AnidbAnimeID, TmdbMovieID, Source ) SELECT AnimeID, CrossRefID, CrossRefSource FROM `CrossRef_AniDB_Other` WHERE CrossRefType = 1;"),
        new(129, 27, "DROP TABLE `CrossRef_AniDB_Other`;"),
        new(129, 28, "DROP TABLE `MovieDB_Fanart`;"),
        new(129, 29, "DROP TABLE `MovieDB_Movie`;"),
        new(129, 30, "DROP TABLE `MovieDB_Poster`;"),
        new(129, 31, "DROP TABLE `AniDB_Anime_DefaultImage`;"),
        new(129, 32, "CREATE TABLE `AniDB_Episode_PreferredImage` ( `AniDB_Episode_PreferredImageID` INT NOT NULL AUTO_INCREMENT, `AnidbAnimeID` INT NOT NULL, `AnidbEpisodeID` INT NOT NULL, `ImageID` INT NOT NULL, `ImageType` INT NOT NULL, `ImageSource` INT NOT NULL, PRIMARY KEY (`AniDB_Episode_PreferredImageID`) );"),
        new(129, 33),
        new(129, 34, "UPDATE FilterPreset SET Expression = REPLACE(Expression, 'HasTMDbLinkExpression', 'HasTmdbLinkExpression');"),
        new(129, 35, "SET @exist_Check := (SELECT count(1) FROM information_schema.columns WHERE TABLE_NAME='TMDB_Movie' AND COLUMN_NAME='EnglishOvervie' AND TABLE_SCHEMA=database()) ; SET @sqlstmt := IF(@exist_Check>0,'ALTER TABLE TMDB_Movie CHANGE COLUMN `EnglishOvervie` `EnglishOverview` TEXT CHARACTER SET UTF8 NOT NULL', 'SELECT ''''') ; PREPARE stmt FROM @sqlstmt ; EXECUTE stmt ;"),
        new(129, 36, "UPDATE `TMDB_Image` SET `IsEnabled` = 1;"),
        new(130,  1),
        new(131,  1),
        new(131,  2),
        new(132,  1, "ALTER TABLE `TMDB_Show` ADD COLUMN `TvdbShowID` INT NULL DEFAULT NULL;"),
        new(132,  2, "ALTER TABLE `TMDB_Episode` ADD COLUMN `TvdbEpisodeID` INT NULL DEFAULT NULL;"),
        new(132,  3, "ALTER TABLE `TMDB_Movie` ADD COLUMN `ImdbMovieID` INT NULL DEFAULT NULL;"),
        new(132,  4, "ALTER TABLE `TMDB_Movie` DROP COLUMN `ImdbMovieID`;"),
        new(132,  5, "ALTER TABLE `TMDB_Movie` ADD COLUMN `ImdbMovieID` VARCHAR(12) NULL DEFAULT NULL;"),
        new(132,  6, "ALTER TABLE `TMDB_Overview` ADD INDEX `IX_TMDB_Overview` (ParentType, ParentID)"),
        new(132,  7, "ALTER TABLE `TMDB_Title` ADD INDEX `IX_TMDB_Title` (ParentType, ParentID)"),
        new(132,  8, "ALTER TABLE `TMDB_Episode` ADD UNIQUE INDEX `UIX_TMDB_Episode_TmdbEpisodeID` (TmdbEpisodeID)"),
        new(132,  9, "ALTER TABLE `TMDB_Show` ADD UNIQUE INDEX `UIX_TMDB_Show_TmdbShowID` (TmdbShowID)"),
        new(133,  1, "UPDATE CrossRef_AniDB_TMDB_Movie SET AnidbEpisodeID = (SELECT EpisodeID FROM AniDB_Episode WHERE AniDB_Episode.AnimeID = CrossRef_AniDB_TMDB_Movie.AnidbAnimeID ORDER BY EpisodeType, EpisodeNumber LIMIT 1) WHERE AnidbEpisodeID IS NULL AND EXISTS (SELECT 1 FROM AniDB_Episode WHERE AniDB_Episode.AnimeID = CrossRef_AniDB_TMDB_Movie.AnidbAnimeID);"),
        new(133,  2, "DELETE FROM CrossRef_AniDB_TMDB_Movie WHERE AnidbEpisodeID IS NULL;"),
        new(133,  3, "ALTER TABLE CrossRef_AniDB_TMDB_Movie CHANGE COLUMN AnidbEpisodeID AnidbEpisodeID INT NOT NULL DEFAULT 0;"),
        new(134,  1, "ALTER TABLE `TMDB_Movie` ADD COLUMN `PosterPath` VARCHAR(64) NULL DEFAULT NULL;"),
        new(134,  2, "ALTER TABLE `TMDB_Movie` ADD COLUMN `BackdropPath` VARCHAR(64) NULL DEFAULT NULL;"),
        new(134,  3, "ALTER TABLE `TMDB_Show` ADD COLUMN `PosterPath` VARCHAR(64) NULL DEFAULT NULL;"),
        new(134,  4, "ALTER TABLE `TMDB_Show` ADD COLUMN `BackdropPath` VARCHAR(64) NULL DEFAULT NULL;"),
        new(135,  1, "UPDATE FilterPreset SET Expression = REPLACE(Expression, 'MissingTMDbLinkExpression', 'MissingTmdbLinkExpression');"),
        new(136,  1, "CREATE TABLE `AniDB_Creator` (`AniDB_CreatorID` INT NOT NULL AUTO_INCREMENT, `CreatorID` INT NOT NULL, `Name` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `OriginalName` VARCHAR(512) CHARACTER SET UTF8 NULL, `Type` INT NOT NULL DEFAULT 0, `ImagePath` VARCHAR(512) CHARACTER SET UTF8 NULL, `EnglishHomepageUrl` VARCHAR(512) CHARACTER SET UTF8 NULL, `JapaneseHomepageUrl` VARCHAR(512) CHARACTER SET UTF8 NULL, `EnglishWikiUrl` VARCHAR(512) CHARACTER SET UTF8 NULL, `JapaneseWikiUrl` VARCHAR(512) CHARACTER SET UTF8 NULL, `LastUpdatedAt` DATETIME NOT NULL DEFAULT '2000-01-01 00:00:00', PRIMARY KEY (`AniDB_CreatorID`) );"),
        new(136,  2, "CREATE TABLE `AniDB_Character_Creator` (`AniDB_Character_CreatorID` INT NOT NULL AUTO_INCREMENT, `CharacterID` INT NOT NULL, `CreatorID` INT NOT NULL, PRIMARY KEY (`AniDB_Character_CreatorID`) );"),
        new(136,  3, "CREATE UNIQUE INDEX `UIX_AniDB_Creator_CreatorID` ON `AniDB_Creator`(`CreatorID`);"),
        new(136,  4, "CREATE INDEX `UIX_AniDB_Character_Creator_CreatorID` ON `AniDB_Character_Creator`(`CreatorID`);"),
        new(136,  5, "CREATE INDEX `UIX_AniDB_Character_Creator_CharacterID` ON `AniDB_Character_Creator`(`CharacterID`);"),
        new(136,  6, "CREATE UNIQUE INDEX `UIX_AniDB_Character_Creator_CharacterID_CreatorID` ON `AniDB_Character_Creator`(`CharacterID`, `CreatorID`);"),
        new(136,  7, "INSERT INTO `AniDB_Creator` (`CreatorID`, `Name`, `ImagePath`) SELECT `SeiyuuID`, `SeiyuuName`, `PicName` FROM `AniDB_Seiyuu`;"),
        new(136,  8, "INSERT INTO `AniDB_Character_Creator` (`CharacterID`, `CreatorID`) SELECT `CharID`, `SeiyuuID` FROM `AniDB_Character_Seiyuu`;"),
        new(136,  9, "DROP TABLE IF EXISTS `AniDB_Seiyuu`"),
        new(136, 10, "DROP TABLE IF EXISTS `AniDB_Character_Seiyuu`"),
        new(137,  1, "ALTER TABLE `TMDB_Show` ADD COLUMN `PreferredAlternateOrderingID`  VARCHAR(64) CHARACTER SET UTF8 NULL DEFAULT NULL;"),
        new(138,  1, "ALTER TABLE `TMDB_Show` CHANGE COLUMN `ContentRatings` `ContentRatings` VARCHAR(512) CHARACTER SET UTF8 NOT NULL"),
        new(138,  2, "ALTER TABLE `TMDB_Movie` CHANGE COLUMN `ContentRatings` `ContentRatings` VARCHAR(512) CHARACTER SET UTF8 NOT NULL"),
        new(139,  1, "DROP TABLE TvDB_Episode;"),
        new(139,  2, "DROP TABLE TvDB_Series;"),
        new(139,  3, "DROP TABLE TvDB_ImageFanart;"),
        new(139,  4, "DROP TABLE TvDB_ImagePoster;"),
        new(139,  5, "DROP TABLE TvDB_ImageWideBanner;"),
        new(139,  6, "DROP TABLE CrossRef_AniDB_TvDB;"),
        new(139,  7, "DROP TABLE CrossRef_AniDB_TvDB_Episode;"),
        new(139,  8, "DROP TABLE CrossRef_AniDB_TvDB_Episode_Override;"),
        new(139,  9, "ALTER TABLE Trakt_Show DROP COLUMN TvDB_ID;"),
        new(139, 10, "ALTER TABLE Trakt_Show ADD COLUMN TmdbShowID INT NULL;"),
        new(139, 11, DatabaseFixes.CleanupAfterRemovingTvDB),
        new(139, 12, DatabaseFixes.ClearQuartzQueue),
        new(140,  1),
        new(141,  1, "ALTER TABLE `TMDB_Movie` ADD COLUMN `Keywords` VARCHAR(512) NULL DEFAULT NULL;"),
        new(141,  2, "ALTER TABLE `TMDB_Movie` ADD COLUMN `ProductionCountries` VARCHAR(32) NULL DEFAULT NULL;"),
        new(141,  3, "ALTER TABLE `TMDB_Show` ADD COLUMN `Keywords` VARCHAR(512) NULL DEFAULT NULL;"),
        new(141,  4, "ALTER TABLE `TMDB_Show` ADD COLUMN `ProductionCountries` VARCHAR(32) NULL DEFAULT NULL;"),
        new(142,  1, "ALTER TABLE `AniDB_Anime_Relation` ADD INDEX `IX_AniDB_Anime_Relation_RelatedAnimeID` (`RelatedAnimeID` ASC);"),
        new(143,  1, "ALTER TABLE `TMDB_Movie` CHANGE COLUMN `ProductionCountries` `ProductionCountries` VARCHAR(255) NULL;"),
        new(143,  2, "ALTER TABLE `TMDB_Show` CHANGE COLUMN `ProductionCountries` `ProductionCountries` VARCHAR(255) NULL;"),
        new(144,  1, "CREATE INDEX IX_TMDB_Episode_TmdbSeasonID ON TMDB_Episode(TmdbSeasonID);"),
        new(144,  2, "CREATE INDEX IX_TMDB_Episode_TmdbShowID ON TMDB_Episode(TmdbShowID);"),
        new(145,  1, "ALTER TABLE `TMDB_Episode` ADD COLUMN `IsHidden` int NOT NULL DEFAULT 0;"),
        new(145,  2, "ALTER TABLE `TMDB_Season` ADD COLUMN `HiddenEpisodeCount` int NOT NULL DEFAULT 0;"),
        new(145,  3, "ALTER TABLE `TMDB_Show` ADD COLUMN `HiddenEpisodeCount` int NOT NULL DEFAULT 0;"),
        new(145,  4, "ALTER TABLE `TMDB_AlternateOrdering_Season` ADD COLUMN `HiddenEpisodeCount` int NOT NULL DEFAULT 0;"),
        new(145,  5, "ALTER TABLE `TMDB_AlternateOrdering` ADD COLUMN `HiddenEpisodeCount` int NOT NULL DEFAULT 0;"),
        new(146,  1, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbAnimeID ON CrossRef_AniDB_TMDB_Episode(AnidbAnimeID);"),
        new(146,  2, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbAnimeID_TmdbShowID ON CrossRef_AniDB_TMDB_Episode(AnidbAnimeID, TmdbShowID);"),
        new(146,  3, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbEpisodeID ON CrossRef_AniDB_TMDB_Episode(AnidbEpisodeID);"),
        new(146,  4, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbEpisodeID_TmdbEpisodeID ON CrossRef_AniDB_TMDB_Episode(AnidbEpisodeID, TmdbEpisodeID);"),
        new(146,  5, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_TmdbEpisodeID ON CrossRef_AniDB_TMDB_Episode(TmdbEpisodeID);"),
        new(146,  6, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_TmdbShowID ON CrossRef_AniDB_TMDB_Episode(TmdbShowID);"),
        new(146,  7, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_AnidbAnimeID ON CrossRef_AniDB_TMDB_Movie(AnidbAnimeID);"),
        new(146,  8, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_AnidbEpisodeID ON CrossRef_AniDB_TMDB_Movie(AnidbEpisodeID);"),
        new(146,  9, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_AnidbEpisodeID_TmdbMovieID ON CrossRef_AniDB_TMDB_Movie(AnidbEpisodeID, TmdbMovieID);"),
        new(146, 10, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_TmdbMovieID ON CrossRef_AniDB_TMDB_Movie(TmdbMovieID);"),
        new(146, 11, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Show_AnidbAnimeID ON CrossRef_AniDB_TMDB_Show(AnidbAnimeID);"),
        new(146, 12, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Show_AnidbAnimeID_TmdbShowID ON CrossRef_AniDB_TMDB_Show(AnidbAnimeID, TmdbShowID);"),
        new(146, 13, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Show_TmdbShowID ON CrossRef_AniDB_TMDB_Show(TmdbShowID);"),
        new(146, 14, "CREATE UNIQUE INDEX UIX_TMDB_AlternateOrdering_Season_TmdbEpisodeGroupID ON TMDB_AlternateOrdering_Season(TmdbEpisodeGroupID);"),
        new(146, 15, "CREATE INDEX IX_TMDB_AlternateOrdering_Season_TmdbEpisodeGroupCollectionID ON TMDB_AlternateOrdering_Season(TmdbEpisodeGroupCollectionID);"),
        new(146, 16, "CREATE INDEX IX_TMDB_AlternateOrdering_Season_TmdbShowID ON TMDB_AlternateOrdering_Season(TmdbShowID);"),
        new(146, 17, "CREATE UNIQUE INDEX UIX_TMDB_AlternateOrdering_TmdbEpisodeGroupCollectionID ON TMDB_AlternateOrdering(TmdbEpisodeGroupCollectionID);"),
        // Index name max length is 64.
        new(146, 18, "CREATE INDEX IX_TMDB_AlternateOrdering_TmdbEpisodeGroupCollection_TmdbShow ON TMDB_AlternateOrdering(TmdbEpisodeGroupCollectionID, TmdbShowID);"),
        new(146, 19, "CREATE INDEX IX_TMDB_AlternateOrdering_TmdbShowID ON TMDB_AlternateOrdering(TmdbShowID);"),
        new(146, 20, "CREATE UNIQUE INDEX UIX_TMDB_Collection_TmdbCollectionID ON TMDB_Collection(TmdbCollectionID);"),
        new(146, 21, "CREATE INDEX IX_TMDB_Collection_Movie_TmdbCollectionID ON TMDB_Collection_Movie(TmdbCollectionID);"),
        new(146, 22, "CREATE INDEX IX_TMDB_Collection_Movie_TmdbMovieID ON TMDB_Collection_Movie(TmdbMovieID);"),
        new(146, 23, "CREATE INDEX IX_TMDB_Company_Entity_TmdbCompanyID ON TMDB_Company_Entity(TmdbCompanyID);"),
        new(146, 24, "CREATE INDEX IX_TMDB_Company_Entity_TmdbEntityType_TmdbEntityID ON TMDB_Company_Entity(TmdbEntityType, TmdbEntityID);"),
        new(146, 25, "CREATE INDEX IX_TMDB_Company_TmdbCompanyID ON TMDB_Company(TmdbCompanyID);"),
        new(146, 26, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbEpisodeID ON TMDB_Episode_Cast(TmdbEpisodeID);"),
        new(146, 27, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbPersonID ON TMDB_Episode_Cast(TmdbPersonID);"),
        new(146, 28, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbSeasonID ON TMDB_Episode_Cast(TmdbSeasonID);"),
        new(146, 29, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbShowID ON TMDB_Episode_Cast(TmdbShowID);"),
        new(146, 30, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbEpisodeID ON TMDB_Episode_Crew(TmdbEpisodeID);"),
        new(146, 31, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbPersonID ON TMDB_Episode_Crew(TmdbPersonID);"),
        new(146, 32, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbSeasonID ON TMDB_Episode_Crew(TmdbSeasonID);"),
        new(146, 33, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbShowID ON TMDB_Episode_Crew(TmdbShowID);"),
        new(146, 34, "CREATE INDEX IX_TMDB_Movie_Cast_TmdbMovieID ON TMDB_Movie_Cast(TmdbMovieID);"),
        new(146, 35, "CREATE INDEX IX_TMDB_Movie_Cast_TmdbPersonID ON TMDB_Movie_Cast(TmdbPersonID);"),
        new(146, 36, "CREATE INDEX IX_TMDB_Movie_Crew_TmdbMovieID ON TMDB_Movie_Crew(TmdbMovieID);"),
        new(146, 37, "CREATE INDEX IX_TMDB_Movie_Crew_TmdbPersonID ON TMDB_Movie_Crew(TmdbPersonID);"),
        new(146, 38, "CREATE UNIQUE INDEX UIX_TMDB_Movie_TmdbMovieID ON TMDB_Movie(TmdbMovieID);"),
        new(146, 39, "CREATE INDEX IX_TMDB_Movie_TmdbCollectionID ON TMDB_Movie(TmdbCollectionID);"),
        new(146, 40, "CREATE INDEX IX_TMDB_Person_TmdbPersonID ON TMDB_Person(TmdbPersonID);"),
        new(146, 41, "CREATE UNIQUE INDEX UIX_TMDB_Season_TmdbSeasonID ON TMDB_Season(TmdbSeasonID);"),
        new(146, 42, "CREATE INDEX IX_TMDB_Season_TmdbShowID ON TMDB_Season(TmdbShowID);"),
        new(146, 43, "CREATE UNIQUE INDEX UIX_TMDB_Network_TmdbNetworkID ON TMDB_Network(TmdbNetworkID);"),
        new(147,  1, "DROP TABLE IF EXISTS AnimeStaff;"),
        new(147,  2, "DROP TABLE IF EXISTS CrossRef_Anime_Staff;"),
        new(147,  3, "DROP TABLE IF EXISTS AniDB_Character;"),
        new(147,  4, "DROP TABLE IF EXISTS AniDB_Anime_Staff;"),
        new(147,  5, "DROP TABLE IF EXISTS AniDB_Anime_Character;"),
        new(147,  6, "DROP TABLE IF EXISTS AniDB_Character_Creator;"),
        // One character's name is 502 characters long, so 512 it is. Blame Gintama.
        new(147,  7, "CREATE TABLE `AniDB_Character` (`AniDB_CharacterID` INT NOT NULL AUTO_INCREMENT, `CharacterID` INT NOT NULL, `Name` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `OriginalName` VARCHAR(512) CHARACTER SET UTF8 NOT NULL, `Description` TEXT CHARACTER SET UTF8 NOT NULL, `ImagePath` VARCHAR(20) CHARACTER SET UTF8 NOT NULL, Gender INT NOT NULL, PRIMARY KEY (`AniDB_CharacterID`));"),
        new(147,  8, "CREATE TABLE `AniDB_Anime_Staff` (`AniDB_Anime_StaffID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `CreatorID` INT NOT NULL, `Role` VARCHAR(64) CHARACTER SET UTF8 NOT NULL, `RoleType` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`AniDB_Anime_StaffID`));"),
        new(147,  9, "CREATE TABLE `AniDB_Anime_Character` (`AniDB_Anime_CharacterID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `CharacterID` INT NOT NULL, `Appearance` VARCHAR(20) CHARACTER SET UTF8 NOT NULL, `AppearanceType` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`AniDB_Anime_CharacterID`));"),
        new(147, 10, "CREATE TABLE `AniDB_Anime_Character_Creator` (`AniDB_Anime_Character_CreatorID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `CharacterID` INT NOT NULL, `CreatorID` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`AniDB_Anime_Character_CreatorID`));"),
        new(147, 11, "CREATE INDEX IX_AniDB_Anime_Staff_CreatorID ON AniDB_Anime_Staff(CreatorID);"),
        new(147, 12),
        new(148,  1, "ALTER TABLE `AniDB_Character` ADD `Type` int NOT NULL DEFAULT 0;"),
        new(148,  2, "ALTER TABLE `AniDB_Character` ADD `LastUpdated` datetime NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(148,  3, DatabaseFixes.RecreateAnimeCharactersAndCreators),
        new(149, 1, MySQLFixUTF8MB4),
        new(149, 2, SetDefaultCollationToUTF8MB4),
        new(150,  1, "CREATE TABLE `TMDB_Image_Entity` (`TMDB_Image_EntityID` INT NOT NULL AUTO_INCREMENT, `TmdbEntityID` INT NULL, `TmdbEntityType` INT NOT NULL, `ImageType` INT NOT NULL, `RemoteFileName` VARCHAR(128) NOT NULL, `Ordering` INT NOT NULL, `ReleasedAt` DATE NULL, PRIMARY KEY (`TMDB_Image_EntityID`));"),
        new(150,  2, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbMovieID`;"),
        new(150,  3, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbEpisodeID`;"),
        new(150,  4, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbSeasonID`;"),
        new(150,  5, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbShowID`;"),
        new(150,  6, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbCollectionID`;"),
        new(150,  7, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbNetworkID`;"),
        new(150,  8, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbCompanyID`;"),
        new(150,  9, "ALTER TABLE `TMDB_Image` DROP COLUMN `TmdbPersonID`;"),
        new(150, 10, "ALTER TABLE `TMDB_Image` DROP COLUMN `ForeignType`;"),
        new(150, 11, "ALTER TABLE `TMDB_Image` DROP COLUMN `ImageType`;"),
        new(150, 12, DatabaseFixes.ScheduleTmdbImageUpdates),
        new(151,  1, "ALTER TABLE `TMDB_Season` ADD COLUMN `PosterPath` VARCHAR(64) NULL DEFAULT NULL;"),
        new(151,  2, "ALTER TABLE `TMDB_Episode` ADD COLUMN `ThumbnailPath` VARCHAR(64) NULL DEFAULT NULL;"),
        new(152,  1),
        new(152,  2),
        new(153,  1, "DROP TABLE IF EXISTS DuplicateFile;"),
        new(153,  2, "DROP TABLE IF EXISTS AnimeCharacter;"),
        new(154,  1, "ALTER TABLE `TMDB_Show` MODIFY COLUMN `Keywords` LONGTEXT NULL;"),
        new(154,  2, "ALTER TABLE `TMDB_Movie` MODIFY COLUMN `Keywords` LONGTEXT NULL;"),
        new(155,  1, "RENAME TABLE `Tmdb_Show_Network` TO `TMDB_Show_Network_TMP`; RENAME TABLE `TMDB_Show_Network_TMP` TO `TMDB_Show_Network`;"),
        new(156,  1, "ALTER TABLE `CrossRef_AniDB_TMDB_Movie` ADD COLUMN `MatchRating` INT NOT NULL DEFAULT 1;"),
        new(156,  2, "UPDATE `CrossRef_AniDB_TMDB_Movie` SET `MatchRating` = 5 WHERE `Source` = 0;"),
        new(156,  3, "ALTER TABLE `CrossRef_AniDB_TMDB_Movie` DROP COLUMN `Source`;"),
        new(156,  4, "ALTER TABLE `CrossRef_AniDB_TMDB_Show` ADD COLUMN `MatchRating` INT NOT NULL DEFAULT 1;"),
        new(156,  5, "UPDATE `CrossRef_AniDB_TMDB_Show` SET `MatchRating` = 5 WHERE `Source` = 0;"),
        new(156,  6, "ALTER TABLE `CrossRef_AniDB_TMDB_Show` DROP COLUMN `Source`;"),
        new(157,  1, "DROP TABLE IF EXISTS CrossRef_AniDB_Trakt_Episode;"),
        new(157,  2, "DROP TABLE IF EXISTS CrossRef_AniDB_TraktV2;"),
        new(157,  3, "DROP TABLE IF EXISTS Trakt_Episode;"),
        new(157,  4, "DROP TABLE IF EXISTS Trakt_Show;"),
        new(157,  5, "DROP TABLE IF EXISTS Trakt_Season;"),
        new(157,  6, DatabaseFixes.ClearQuartzQueue),
        new(158,  1, "CREATE TABLE `StoredReleaseInfo` (`StoredReleaseInfoID` INT NOT NULL AUTO_INCREMENT, `ED2K` VARCHAR(40) NOT NULL, `FileSize` BIGINT NOT NULL, `ID` VARCHAR(128), `ProviderName` VARCHAR(128) NOT NULL, `ReleaseURI` VARCHAR(1024), `Version` INT NOT NULL, `ProvidedFileSize` BIGINT, `Comment` VARCHAR(1024), `OriginalFilename` VARCHAR(1024), `IsCensored` INT, `IsChaptered` INT, `IsCreditless` INT, `IsCorrupted` INT NOT NULL, `Source` INT NOT NULL, `GroupID` VARCHAR(128), `GroupSource` VARCHAR(128), `GroupName` VARCHAR(128), `GroupShortName` VARCHAR(128), `Hashes` TEXT NULL, `AudioLanguages` VARCHAR(512), `SubtitleLanguages` VARCHAR(512), `CrossReferences` TEXT NOT NULL, `Metadata` TEXT NULL, `ReleasedAt` DATE, `LastUpdatedAt` DATETIME NOT NULL, `CreatedAt` DATETIME NOT NULL, PRIMARY KEY (`StoredReleaseInfoID`));"),
        new(158,  2, "CREATE TABLE `StoredReleaseInfo_MatchAttempt` (`StoredReleaseInfo_MatchAttemptID` INT NOT NULL AUTO_INCREMENT, `AttemptProviderNames` VARCHAR(1024) NOT NULL, `ProviderName` VARCHAR(128), `ProviderID` VARCHAR(40), `ED2K` VARCHAR(40) NOT NULL, `FileSize` BIGINT NOT NULL, `AttemptStartedAt` DATETIME NOT NULL, `AttemptEndedAt` DATETIME NOT NULL, PRIMARY KEY (`StoredReleaseInfo_MatchAttemptID`));"),
        new(158,  3, "CREATE TABLE `VideoLocal_HashDigest` (`VideoLocal_HashDigestID` INT NOT NULL AUTO_INCREMENT, `VideoLocalID` INT NOT NULL, `Type` VARCHAR(32) NOT NULL, `Value` TEXT NOT NULL, `Metadata` TEXT, PRIMARY KEY (`VideoLocal_HashDigestID`));"),
        new(158,  4, DatabaseFixes.MoveAnidbFileDataToReleaseInfoFormat),
        new(158,  5, "ALTER TABLE `ImportFolder` DROP COLUMN `ImportFolderType`;"),
        new(158,  6, "ALTER TABLE `VideoLocal_Place` DROP COLUMN `ImportFolderType`;"),
        new(159,  1, "CREATE TABLE `StoredRelocationPipe` (`StoredRelocationPipeID` INT NOT NULL AUTO_INCREMENT, `ProviderID` VARCHAR(40) NOT NULL, `Name` VARCHAR(128) NOT NULL, `Configuration` BLOB, PRIMARY KEY (`StoredRelocationPipeID`));"),
        new(159,  2, "CREATE INDEX IX_StoredRelocationPipe_ProviderID ON StoredRelocationPipe(ProviderID);"),
        new(159,  3, "CREATE INDEX IX_StoredRelocationPipe_Name ON StoredRelocationPipe(Name);"),
        new(159,  4, DatabaseFixes.MigrateRenamers),
        new(159,  5, "DROP TABLE IF EXISTS `CrossRef_AniDB_Trakt_Episode`;"),
        new(159,  6, "DROP TABLE IF EXISTS `AniDB_Recommendation`;"),
        new(159,  7, "UPDATE CrossRef_AniDB_TMDB_Show SET MatchRating = 0 WHERE MatchRating = 6;"),
        new(159,  8, "UPDATE CrossRef_AniDB_TMDB_Episode SET MatchRating = 0 WHERE MatchRating = 6;"),
        new(159,  9, "UPDATE CrossRef_AniDB_TMDB_Movie SET MatchRating = 0 WHERE MatchRating = 6;"),
        new(159, 10, "ALTER TABLE `AnimeSeries_User` ADD COLUMN `AbsoluteUserRating` INT;"),
        new(159, 11, "ALTER TABLE `AnimeSeries_User` ADD COLUMN `UserRatingVoteType` INT;"),
        new(159, 12, "ALTER TABLE `AnimeSeries_User` ADD COLUMN `IsFavorite` INT NOT NULL DEFAULT 0;"),
        new(159, 13, "ALTER TABLE `AnimeSeries_User` ADD COLUMN `LastVideoUpdate` datetime;"),
        new(159, 14, "ALTER TABLE `AnimeSeries_User` ADD COLUMN `LastUpdated` datetime NOT NULL DEFAULT '0001-01-01 00:00:00';"),
        new(159, 15, "ALTER TABLE `AnimeSeries_User` ADD COLUMN `UserTags` TEXT NOT NULL;"),
        new(159, 16, "ALTER TABLE `AnimeEpisode_User` ADD COLUMN `AbsoluteUserRating` INT;"),
        new(159, 17, "ALTER TABLE `AnimeEpisode_User` ADD COLUMN `IsFavorite` INT NOT NULL DEFAULT 0;"),
        new(159, 18, "ALTER TABLE `AnimeEpisode_User` ADD COLUMN `LastUpdated` datetime NOT NULL DEFAULT '0001-01-01 00:00:00';"),
        new(159, 19, "ALTER TABLE `AnimeEpisode_User` ADD COLUMN `UserTags` TEXT NOT NULL;"),
        new(159, 20),
        new(159, 21, DatabaseFixes.RefreshAnimeSeriesUserStats),
        new(159, 22, "ALTER TABLE `TMDB_Person` ADD COLUMN `LastOrphanedAt` DATETIME;"),
        new(159, 23, "ALTER TABLE `TMDB_Network` ADD COLUMN `LastOrphanedAt` DATETIME;"),
        new(160,  1, "DELETE FROM AnimeSeries_User WHERE AbsoluteUserRating = 0;"),
        new(160,  2, "DELETE FROM AnimeEpisode_User WHERE AbsoluteUserRating = 0;"),
        new(161,  1, "ALTER TABLE `CrossRef_AniDB_MAL` DROP COLUMN `MALTitle`;"),
        new(161,  2, "ALTER TABLE `CrossRef_AniDB_MAL` DROP COLUMN `StartEpisodeType`;"),
        new(161,  3, "ALTER TABLE `CrossRef_AniDB_MAL` DROP COLUMN `StartEpisodeNumber`;"),
        new(161,  4, "ALTER TABLE `CrossRef_AniDB_MAL` DROP COLUMN `CrossRefSource`;"),
        new(161,  5, "ALTER TABLE `AnimeGroup_User` DROP COLUMN `IsFave`;"),
        new(161,  6),
        new(162,  1, @"CREATE TABLE `ShokoImage` (`ID` CHAR(36) NOT NULL, `LocalID` INT NOT NULL, `PrimaryID` VARCHAR(36) NOT NULL, `ResourceID` VARCHAR(128) NOT NULL, `LanguageCode` VARCHAR(8), `CountryCode` VARCHAR(8), `Width` INT, `Height` INT, `ContentType` VARCHAR(64) NOT NULL, `DownloadAttempts` TINYINT UNSIGNED NOT NULL DEFAULT 0, `Source` TINYINT UNSIGNED NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`ID`));"),
        new(162,  2, @"CREATE TABLE `ShokoImage_Entity` (`ID` INT NOT NULL AUTO_INCREMENT, `ImageID` VARCHAR(36) NOT NULL, `PrimaryImageID` VARCHAR(36) NOT NULL, `ImageType` TINYINT NOT NULL, `ImageSource` TINYINT UNSIGNED NOT NULL, `EntitySource` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `EntitySeasonNumber` INT, `EntityEpisodeNumber` INT, `EntityReleasedAt` DATE, `IsEnabled` TINYINT NOT NULL DEFAULT 1, `IsDesired` TINYINT NOT NULL DEFAULT 1, `IsPreferred` TINYINT NOT NULL DEFAULT 0, `Ordering` INT NOT NULL DEFAULT 0, `Rating` decimal(6,2), `RatingVotes` INT, `Source` TINYINT UNSIGNED NOT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`ID`));"),
        new(162,  3, DatabaseFixes.MigrateToUnifiedImages),
        new(162,  4, DatabaseFixes.ScheduleTmdbImageUpdates),
        new(163,  1, DatabaseFixes.MigrateAnidbVotes),
        new(163,  2, "DROP TABLE IF EXISTS CrossRef_AniDB_TvDBV2;"),
        new(164,  1, "ALTER TABLE JMMUser DROP COLUMN IsTraktUser;"),
        new(165,  1, "CREATE TABLE `StoredRelocationPreset` (`StoredRelocationPresetID` INT NOT NULL AUTO_INCREMENT, `ProviderID` VARCHAR(40) NOT NULL, `Name` VARCHAR(128) NOT NULL, `Configuration` BLOB, `IsDefault` TINYINT NOT NULL DEFAULT 0, PRIMARY KEY (`StoredRelocationPresetID`));"),
        new(165,  2, "CREATE INDEX `IX_StoredRelocationPreset_ProviderID` ON `StoredRelocationPreset`(`ProviderID`);"),
        new(165,  3, "CREATE INDEX `IX_StoredRelocationPreset_Name` ON `StoredRelocationPreset`(`Name`);"),
        new(165,  4, "INSERT INTO `StoredRelocationPreset` (`StoredRelocationPresetID`, `ProviderID`, `Name`, `Configuration`, `IsDefault`) SELECT `StoredRelocationPipeID`, `ProviderID`, `Name`, `Configuration`, 0 FROM `StoredRelocationPipe`;"),
        new(165,  5, "DROP TABLE `StoredRelocationPipe`;"),
        new(165,  6, DatabaseFixes.SetDefaultRenamer),
        new(166,  1),
        new(167,  1, "ALTER TABLE `VideoLocal_User` ADD `LastVideoStreamIndex` INT NULL;"),
        new(167,  2, "ALTER TABLE `VideoLocal_User` ADD `LastAudioStreamIndex` INT NULL;"),
        new(167,  3, "ALTER TABLE `VideoLocal_User` ADD `LastSubtitleStreamIndex` INT NULL;"),
        new(167,  4, "ALTER TABLE `VideoLocal_User` ADD `ClientData` TEXT NULL;"),
        new(168,  1, "ALTER TABLE `StoredReleaseInfo_MatchAttempt` ADD COLUMN `AttemptCount` INT NOT NULL DEFAULT 1"),
        new(169,  1, "ALTER TABLE `StoredReleaseInfo` ADD COLUMN `IsPublic` TINYINT(1) NULL"),
        new(169,  2, "ALTER TABLE `StoredReleaseInfo` ADD COLUMN `PreventRescan` TINYINT(1) NOT NULL DEFAULT 0"),
        new(169,  3, "UPDATE `StoredReleaseInfo` SET `IsPublic` = 1 WHERE `ProviderName` = 'AniDB' OR `ProviderName` LIKE 'AniDB+%' OR `ProviderName` LIKE '%+AniDB' OR `ProviderName` LIKE '%+AniDB+%'"),
        new(170,  1, "UPDATE `VideoLocal` SET `Hash` = UPPER(`Hash`)"),
        new(170,  2, "UPDATE `FileNameHash` SET `Hash` = UPPER(`Hash`)"),
        new(170,  3, "UPDATE `CrossRef_File_Episode` SET `Hash` = UPPER(`Hash`) WHERE `Hash` IS NOT NULL"),
        new(170,  4, "UPDATE `StoredReleaseInfo` SET `ED2K` = UPPER(`ED2K`)"),
        new(170,  5, "UPDATE `StoredReleaseInfo_MatchAttempt` SET `ED2K` = UPPER(`ED2K`)"),
        new(170,  6, "UPDATE `VideoLocal_HashDigest` SET `Type` = UPPER(`Type`)"),
        new(170,  7, "UPDATE `VideoLocal_HashDigest` SET `Value` = UPPER(`Value`) WHERE `Type` IN ('ED2K','CRC32','MD5','SHA1','SHA256','SHA512')"),
        new(170,  8, "ALTER TABLE `VideoLocal` MODIFY COLUMN `Hash` VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170,  9, "ALTER TABLE `VideoLocal_Place` MODIFY COLUMN `FilePath` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 10, "ALTER TABLE `ImportFolder` MODIFY COLUMN `ImportFolderLocation` VARCHAR(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 11, "ALTER TABLE `AuthTokens` MODIFY COLUMN `Token` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin"),
        new(170, 12, "ALTER TABLE `FileNameHash` MODIFY COLUMN `Hash` VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 13, "ALTER TABLE `FileNameHash` MODIFY COLUMN `FileName` VARCHAR(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 14, "ALTER TABLE `CrossRef_File_Episode` MODIFY COLUMN `Hash` VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL"),
        new(170, 15, "ALTER TABLE `CrossRef_File_Episode` MODIFY COLUMN `FileName` VARCHAR(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 16, "ALTER TABLE `StoredReleaseInfo` MODIFY COLUMN `ED2K` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 17, "ALTER TABLE `StoredReleaseInfo` MODIFY COLUMN `ReleaseURI` VARCHAR(1024) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL"),
        new(170, 18, "ALTER TABLE `StoredReleaseInfo_MatchAttempt` MODIFY COLUMN `ED2K` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 19, "ALTER TABLE `VideoLocal_HashDigest` MODIFY COLUMN `Type` VARCHAR(32) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(170, 20, "ALTER TABLE `VideoLocal_HashDigest` MODIFY COLUMN `Value` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL"),
        new(171,  1, "ALTER TABLE `AniDB_Anime` ADD COLUMN `AirDate_new` varchar(10) NULL, ADD COLUMN `EndDate_new` varchar(10) NULL"),
        new(171,  2, "UPDATE `AniDB_Anime` SET AirDate_new = DATE_FORMAT(AirDate, '%Y-%m-%d'), EndDate_new = DATE_FORMAT(EndDate, '%Y-%m-%d')"),
        new(171,  3, "ALTER TABLE `AniDB_Anime` DROP COLUMN AirDate, DROP COLUMN EndDate"),
        new(171,  4, "ALTER TABLE `AniDB_Anime` CHANGE AirDate_new AirDate varchar(10) NULL, CHANGE EndDate_new EndDate varchar(10) NULL"),
        new(172,  1, "ALTER TABLE `AuthTokens` ADD COLUMN `ExpiresAt` DATETIME NULL"),
        new(173,  1, "UPDATE ShokoImage_Entity SET PrimaryImageID = ImageID WHERE PrimaryImageID IS NULL OR PrimaryImageID = '00000000-0000-0000-0000-000000000000'"),
        new(174,  1, "ALTER TABLE `AnimeGroup_User` ADD COLUMN `UserTags` TEXT NULL"),
        new(174,  2, "ALTER TABLE `AnimeGroup_User` ADD COLUMN `LastUpdated` DATETIME NULL"),
        new(175,  1, "ALTER TABLE `StoredReleaseInfo_MatchAttempt` ADD COLUMN `IsCompleted` TINYINT(1) NOT NULL DEFAULT 0"),
        new(175,  2, "UPDATE `StoredReleaseInfo_MatchAttempt` SET `IsCompleted` = 1 WHERE `ProviderID` IS NOT NULL OR `AttemptStartedAt` != `AttemptEndedAt`"),
        new(175,  3, "ALTER TABLE `StoredReleaseInfo` ADD COLUMN `DeferToNext` TINYINT(1) NOT NULL DEFAULT 0"),
        new(176,  1, """
                     UPDATE `StoredReleaseInfo` sri
                     SET sri.`CrossReferences` = (
                         SELECT JSON_ARRAYAGG(
                             JSON_OBJECT(
                                 'ProviderIDs', CASE
                                     WHEN CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbAnimeID')) AS UNSIGNED) > 0
                                     THEN JSON_OBJECT(
                                         'AniDB_Episode', CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbEpisodeID')) AS CHAR),
                                         'AniDB_Anime', CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbAnimeID')) AS CHAR))
                                     ELSE JSON_OBJECT(
                                         'AniDB_Episode', CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbEpisodeID')) AS CHAR))
                                 END,
                                 'PercentageStart', JSON_EXTRACT(x.val, '$.PercentageStart') + 0,
                                 'PercentageEnd', JSON_EXTRACT(x.val, '$.PercentageEnd') + 0
                             )
                         )
                         FROM JSON_TABLE(sri.`CrossReferences`, '$[*]' COLUMNS (val JSON PATH '$')) AS x
                     )
                     WHERE sri.`CrossReferences` LIKE '%AnidbEpisodeID%'
                     """),
        new(177,  1, "ALTER TABLE `CrossRef_File_Episode` DROP COLUMN `FileName`"),
        new(178,  1, "CREATE INDEX `IX_AniDB_Episode_EpisodeType_AirDate` ON `AniDB_Episode`(`EpisodeType`, `AirDate`);"),
        new(178,  2, "CREATE INDEX `IX_AnimeEpisode_IsHidden_AniDB_EpisodeID` ON `AnimeEpisode`(`IsHidden`, `AniDB_EpisodeID`);"),
        new(178,  3, "CREATE INDEX `IX_StoredReleaseInfo_ED2K` ON `StoredReleaseInfo`(`ED2K`);"),
        new(178,  4, "CREATE INDEX `IX_AniDB_Episode_AnimeID_EpisodeType` ON `AniDB_Episode`(`AnimeID`, `EpisodeType`);"),
        new(179,  1, "ALTER TABLE `ShokoImage` ADD COLUMN `IsAvailable` TINYINT(1) NOT NULL DEFAULT 0;"),
        new(179,  2),
        new(180,  1, "ALTER TABLE `TMDB_Person` ADD COLUMN `ImdbPersonID` VARCHAR(12) NULL DEFAULT NULL;"),
        new(181,  1, "ALTER TABLE `AniDB_Anime_Relation` ADD COLUMN `Verified` TINYINT(1) NOT NULL DEFAULT 1;"),
        new(181,  2, "UPDATE `AniDB_Anime_Relation` SET `Verified` = 0 WHERE `RelationType` IN ('alternative setting', 'alternative version');"),
        new(182,  1, "ALTER TABLE `TMDB_Show` MODIFY COLUMN `Genres` LONGTEXT NOT NULL;"),
        new(182,  2, "ALTER TABLE `TMDB_Movie` MODIFY COLUMN `Genres` LONGTEXT NOT NULL;"),
        // Re-run of the 176.1 CrossReferences fixup: some databases still carry
        // StoredReleaseInfo rows in the legacy flat shape (e.g. restored from a
        // backup taken before 176.1 first ran), which desync AnidbEpisodeID from
        // the ProviderIDs-based lookup every current reader expects.
        new(183,  1, """
                     UPDATE `StoredReleaseInfo` sri
                     SET sri.`CrossReferences` = (
                         SELECT JSON_ARRAYAGG(
                             JSON_OBJECT(
                                 'ProviderIDs', CASE
                                     WHEN CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbAnimeID')) AS UNSIGNED) > 0
                                     THEN JSON_OBJECT(
                                         'AniDB_Episode', CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbEpisodeID')) AS CHAR),
                                         'AniDB_Anime', CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbAnimeID')) AS CHAR))
                                     ELSE JSON_OBJECT(
                                         'AniDB_Episode', CAST(JSON_UNQUOTE(JSON_EXTRACT(x.val, '$.AnidbEpisodeID')) AS CHAR))
                                 END,
                                 'PercentageStart', JSON_EXTRACT(x.val, '$.PercentageStart') + 0,
                                 'PercentageEnd', JSON_EXTRACT(x.val, '$.PercentageEnd') + 0
                             )
                         )
                         FROM JSON_TABLE(sri.`CrossReferences`, '$[*]' COLUMNS (val JSON PATH '$')) AS x
                     )
                     WHERE sri.`CrossReferences` LIKE '%AnidbEpisodeID%'
                     """),
        new(184,  1, "ALTER TABLE `VideoLocal` DROP COLUMN `MyListID`;"),

        // These back non-nullable model properties, so a null could never have been read into one.
        // Rows are filled first, since a stored null would fail the alter.
        // Lost when `MySQLFixUTF8` and `MySQLFixUTF8MB4` rebuilt every text column with `MODIFY`,
        // which replaces the whole definition and drops anything left unstated. For the same reason
        // each `MODIFY` has to restate the collation the column already has: the ten that v170 made
        // `utf8mb4_bin` — hashes, paths and tokens, compared case-sensitively — keep it here.
        new(185,  1, "UPDATE `AniDB_Anime` SET `AllTags` = '' WHERE `AllTags` IS NULL; ALTER TABLE `AniDB_Anime` MODIFY COLUMN `AllTags` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  2, "UPDATE `AniDB_Anime` SET `AllTitles` = '' WHERE `AllTitles` IS NULL; ALTER TABLE `AniDB_Anime` MODIFY COLUMN `AllTitles` varchar(1500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  3, "UPDATE `AniDB_Anime` SET `Description` = '' WHERE `Description` IS NULL; ALTER TABLE `AniDB_Anime` MODIFY COLUMN `Description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  4, "UPDATE `AniDB_Anime` SET `MainTitle` = '' WHERE `MainTitle` IS NULL; ALTER TABLE `AniDB_Anime` MODIFY COLUMN `MainTitle` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  5, "UPDATE `AniDB_Anime_Character` SET `Appearance` = '' WHERE `Appearance` IS NULL; ALTER TABLE `AniDB_Anime_Character` MODIFY COLUMN `Appearance` varchar(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  6, "UPDATE `AniDB_Anime_Relation` SET `RelationType` = '' WHERE `RelationType` IS NULL; ALTER TABLE `AniDB_Anime_Relation` MODIFY COLUMN `RelationType` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  7, "UPDATE `AniDB_Anime_Staff` SET `Role` = '' WHERE `Role` IS NULL; ALTER TABLE `AniDB_Anime_Staff` MODIFY COLUMN `Role` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  8, "UPDATE `AniDB_Anime_Title` SET `Language` = '' WHERE `Language` IS NULL; ALTER TABLE `AniDB_Anime_Title` MODIFY COLUMN `Language` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185,  9, "UPDATE `AniDB_Anime_Title` SET `Title` = '' WHERE `Title` IS NULL; ALTER TABLE `AniDB_Anime_Title` MODIFY COLUMN `Title` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 10, "UPDATE `AniDB_Anime_Title` SET `TitleType` = '' WHERE `TitleType` IS NULL; ALTER TABLE `AniDB_Anime_Title` MODIFY COLUMN `TitleType` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 11, "UPDATE `AniDB_Character` SET `Description` = '' WHERE `Description` IS NULL; ALTER TABLE `AniDB_Character` MODIFY COLUMN `Description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 12, "UPDATE `AniDB_Character` SET `ImagePath` = '' WHERE `ImagePath` IS NULL; ALTER TABLE `AniDB_Character` MODIFY COLUMN `ImagePath` varchar(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 13, "UPDATE `AniDB_Character` SET `Name` = '' WHERE `Name` IS NULL; ALTER TABLE `AniDB_Character` MODIFY COLUMN `Name` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 14, "UPDATE `AniDB_Character` SET `OriginalName` = '' WHERE `OriginalName` IS NULL; ALTER TABLE `AniDB_Character` MODIFY COLUMN `OriginalName` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 15, "UPDATE `AniDB_Creator` SET `Name` = '' WHERE `Name` IS NULL; ALTER TABLE `AniDB_Creator` MODIFY COLUMN `Name` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 16, "UPDATE `AniDB_Episode` SET `Description` = '' WHERE `Description` IS NULL; ALTER TABLE `AniDB_Episode` MODIFY COLUMN `Description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 17, "UPDATE `AniDB_Episode_Title` SET `Language` = '' WHERE `Language` IS NULL; ALTER TABLE `AniDB_Episode_Title` MODIFY COLUMN `Language` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 18, "UPDATE `AniDB_GroupStatus` SET `EpisodeRange` = '' WHERE `EpisodeRange` IS NULL; ALTER TABLE `AniDB_GroupStatus` MODIFY COLUMN `EpisodeRange` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 19, "UPDATE `AniDB_GroupStatus` SET `GroupName` = '' WHERE `GroupName` IS NULL; ALTER TABLE `AniDB_GroupStatus` MODIFY COLUMN `GroupName` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 20, "UPDATE `AniDB_GroupStatus` SET `Rating` = 0 WHERE `Rating` IS NULL; ALTER TABLE `AniDB_GroupStatus` MODIFY COLUMN `Rating` decimal(6,2) NOT NULL;"),
        new(185, 21, "UPDATE `AniDB_Message` SET `Body` = '' WHERE `Body` IS NULL; ALTER TABLE `AniDB_Message` MODIFY COLUMN `Body` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 22, "UPDATE `AniDB_Message` SET `FromUserName` = '' WHERE `FromUserName` IS NULL; ALTER TABLE `AniDB_Message` MODIFY COLUMN `FromUserName` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 23, "UPDATE `AniDB_Message` SET `Title` = '' WHERE `Title` IS NULL; ALTER TABLE `AniDB_Message` MODIFY COLUMN `Title` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 24, "UPDATE `AniDB_Tag` SET `TagDescription` = '' WHERE `TagDescription` IS NULL; ALTER TABLE `AniDB_Tag` MODIFY COLUMN `TagDescription` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 25, "UPDATE `AniDB_Tag` SET `TagName` = '' WHERE `TagName` IS NULL; ALTER TABLE `AniDB_Tag` MODIFY COLUMN `TagName` varchar(150) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 26, "UPDATE `AnimeGroup` SET `GroupName` = '' WHERE `GroupName` IS NULL; ALTER TABLE `AnimeGroup` MODIFY COLUMN `GroupName` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 27, "UPDATE `AuthTokens` SET `DeviceName` = '' WHERE `DeviceName` IS NULL; ALTER TABLE `AuthTokens` MODIFY COLUMN `DeviceName` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 28, "UPDATE `AuthTokens` SET `Token` = '' WHERE `Token` IS NULL; ALTER TABLE `AuthTokens` MODIFY COLUMN `Token` text CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 29, "UPDATE `FileNameHash` SET `FileName` = '' WHERE `FileName` IS NULL; ALTER TABLE `FileNameHash` MODIFY COLUMN `FileName` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 30, "UPDATE `FileNameHash` SET `Hash` = '' WHERE `Hash` IS NULL; ALTER TABLE `FileNameHash` MODIFY COLUMN `Hash` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 31, "UPDATE `ImportFolder` SET `ImportFolderLocation` = '' WHERE `ImportFolderLocation` IS NULL; ALTER TABLE `ImportFolder` MODIFY COLUMN `ImportFolderLocation` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 32, "UPDATE `ImportFolder` SET `ImportFolderName` = '' WHERE `ImportFolderName` IS NULL; ALTER TABLE `ImportFolder` MODIFY COLUMN `ImportFolderName` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 33, "UPDATE `Scan` SET `ImportFolders` = '' WHERE `ImportFolders` IS NULL; ALTER TABLE `Scan` MODIFY COLUMN `ImportFolders` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 34, "UPDATE `ScanFile` SET `FullName` = '' WHERE `FullName` IS NULL; ALTER TABLE `ScanFile` MODIFY COLUMN `FullName` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 35, "UPDATE `ScanFile` SET `Hash` = '' WHERE `Hash` IS NULL; ALTER TABLE `ScanFile` MODIFY COLUMN `Hash` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 36, "UPDATE `ScheduledUpdate` SET `UpdateDetails` = '' WHERE `UpdateDetails` IS NULL; ALTER TABLE `ScheduledUpdate` MODIFY COLUMN `UpdateDetails` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 37, "UPDATE `StoredReleaseInfo` SET `ED2K` = '' WHERE `ED2K` IS NULL; ALTER TABLE `StoredReleaseInfo` MODIFY COLUMN `ED2K` varchar(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 38, "UPDATE `StoredReleaseInfo_MatchAttempt` SET `ED2K` = '' WHERE `ED2K` IS NULL; ALTER TABLE `StoredReleaseInfo_MatchAttempt` MODIFY COLUMN `ED2K` varchar(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 39, "UPDATE `TMDB_AlternateOrdering` SET `EnglishOverview` = '' WHERE `EnglishOverview` IS NULL; ALTER TABLE `TMDB_AlternateOrdering` MODIFY COLUMN `EnglishOverview` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 40, "UPDATE `TMDB_AlternateOrdering` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_AlternateOrdering` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 41, "UPDATE `TMDB_AlternateOrdering` SET `TmdbEpisodeGroupCollectionID` = '' WHERE `TmdbEpisodeGroupCollectionID` IS NULL; ALTER TABLE `TMDB_AlternateOrdering` MODIFY COLUMN `TmdbEpisodeGroupCollectionID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 42, "UPDATE `TMDB_AlternateOrdering_Episode` SET `TmdbEpisodeGroupCollectionID` = '' WHERE `TmdbEpisodeGroupCollectionID` IS NULL; ALTER TABLE `TMDB_AlternateOrdering_Episode` MODIFY COLUMN `TmdbEpisodeGroupCollectionID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 43, "UPDATE `TMDB_AlternateOrdering_Episode` SET `TmdbEpisodeGroupID` = '' WHERE `TmdbEpisodeGroupID` IS NULL; ALTER TABLE `TMDB_AlternateOrdering_Episode` MODIFY COLUMN `TmdbEpisodeGroupID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 44, "UPDATE `TMDB_AlternateOrdering_Season` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_AlternateOrdering_Season` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 45, "UPDATE `TMDB_AlternateOrdering_Season` SET `TmdbEpisodeGroupCollectionID` = '' WHERE `TmdbEpisodeGroupCollectionID` IS NULL; ALTER TABLE `TMDB_AlternateOrdering_Season` MODIFY COLUMN `TmdbEpisodeGroupCollectionID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 46, "UPDATE `TMDB_AlternateOrdering_Season` SET `TmdbEpisodeGroupID` = '' WHERE `TmdbEpisodeGroupID` IS NULL; ALTER TABLE `TMDB_AlternateOrdering_Season` MODIFY COLUMN `TmdbEpisodeGroupID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 47, "UPDATE `TMDB_Collection` SET `EnglishOverview` = '' WHERE `EnglishOverview` IS NULL; ALTER TABLE `TMDB_Collection` MODIFY COLUMN `EnglishOverview` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 48, "UPDATE `TMDB_Collection` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_Collection` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 49, "UPDATE `TMDB_Company` SET `CountryOfOrigin` = '' WHERE `CountryOfOrigin` IS NULL; ALTER TABLE `TMDB_Company` MODIFY COLUMN `CountryOfOrigin` varchar(3) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 50, "UPDATE `TMDB_Company` SET `Name` = '' WHERE `Name` IS NULL; ALTER TABLE `TMDB_Company` MODIFY COLUMN `Name` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 51, "UPDATE `TMDB_Episode` SET `EnglishOverview` = '' WHERE `EnglishOverview` IS NULL; ALTER TABLE `TMDB_Episode` MODIFY COLUMN `EnglishOverview` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 52, "UPDATE `TMDB_Episode` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_Episode` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 53, "UPDATE `TMDB_Episode_Cast` SET `CharacterName` = '' WHERE `CharacterName` IS NULL; ALTER TABLE `TMDB_Episode_Cast` MODIFY COLUMN `CharacterName` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 54, "UPDATE `TMDB_Episode_Cast` SET `TmdbCreditID` = '' WHERE `TmdbCreditID` IS NULL; ALTER TABLE `TMDB_Episode_Cast` MODIFY COLUMN `TmdbCreditID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 55, "UPDATE `TMDB_Episode_Crew` SET `Department` = '' WHERE `Department` IS NULL; ALTER TABLE `TMDB_Episode_Crew` MODIFY COLUMN `Department` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 56, "UPDATE `TMDB_Episode_Crew` SET `Job` = '' WHERE `Job` IS NULL; ALTER TABLE `TMDB_Episode_Crew` MODIFY COLUMN `Job` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 57, "UPDATE `TMDB_Episode_Crew` SET `TmdbCreditID` = '' WHERE `TmdbCreditID` IS NULL; ALTER TABLE `TMDB_Episode_Crew` MODIFY COLUMN `TmdbCreditID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 58, "UPDATE `TMDB_Movie` SET `ContentRatings` = '' WHERE `ContentRatings` IS NULL; ALTER TABLE `TMDB_Movie` MODIFY COLUMN `ContentRatings` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 59, "UPDATE `TMDB_Movie` SET `EnglishOverview` = '' WHERE `EnglishOverview` IS NULL; ALTER TABLE `TMDB_Movie` MODIFY COLUMN `EnglishOverview` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 60, "UPDATE `TMDB_Movie` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_Movie` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 61, "UPDATE `TMDB_Movie` SET `OriginalLanguageCode` = '' WHERE `OriginalLanguageCode` IS NULL; ALTER TABLE `TMDB_Movie` MODIFY COLUMN `OriginalLanguageCode` varchar(5) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 62, "UPDATE `TMDB_Movie` SET `OriginalTitle` = '' WHERE `OriginalTitle` IS NULL; ALTER TABLE `TMDB_Movie` MODIFY COLUMN `OriginalTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 63, "UPDATE `TMDB_Movie_Cast` SET `CharacterName` = '' WHERE `CharacterName` IS NULL; ALTER TABLE `TMDB_Movie_Cast` MODIFY COLUMN `CharacterName` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 64, "UPDATE `TMDB_Movie_Cast` SET `TmdbCreditID` = '' WHERE `TmdbCreditID` IS NULL; ALTER TABLE `TMDB_Movie_Cast` MODIFY COLUMN `TmdbCreditID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 65, "UPDATE `TMDB_Movie_Crew` SET `Department` = '' WHERE `Department` IS NULL; ALTER TABLE `TMDB_Movie_Crew` MODIFY COLUMN `Department` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 66, "UPDATE `TMDB_Movie_Crew` SET `Job` = '' WHERE `Job` IS NULL; ALTER TABLE `TMDB_Movie_Crew` MODIFY COLUMN `Job` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 67, "UPDATE `TMDB_Movie_Crew` SET `TmdbCreditID` = '' WHERE `TmdbCreditID` IS NULL; ALTER TABLE `TMDB_Movie_Crew` MODIFY COLUMN `TmdbCreditID` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 68, "UPDATE `TMDB_Network` SET `CountryOfOrigin` = '' WHERE `CountryOfOrigin` IS NULL; ALTER TABLE `TMDB_Network` MODIFY COLUMN `CountryOfOrigin` varchar(3) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 69, "UPDATE `TMDB_Network` SET `Name` = '' WHERE `Name` IS NULL; ALTER TABLE `TMDB_Network` MODIFY COLUMN `Name` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 70, "UPDATE `TMDB_Overview` SET `CountryCode` = '' WHERE `CountryCode` IS NULL; ALTER TABLE `TMDB_Overview` MODIFY COLUMN `CountryCode` varchar(5) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 71, "UPDATE `TMDB_Overview` SET `LanguageCode` = '' WHERE `LanguageCode` IS NULL; ALTER TABLE `TMDB_Overview` MODIFY COLUMN `LanguageCode` varchar(5) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 72, "UPDATE `TMDB_Overview` SET `Value` = '' WHERE `Value` IS NULL; ALTER TABLE `TMDB_Overview` MODIFY COLUMN `Value` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 73, "UPDATE `TMDB_Person` SET `Aliases` = '' WHERE `Aliases` IS NULL; ALTER TABLE `TMDB_Person` MODIFY COLUMN `Aliases` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 74, "UPDATE `TMDB_Person` SET `EnglishBiography` = '' WHERE `EnglishBiography` IS NULL; ALTER TABLE `TMDB_Person` MODIFY COLUMN `EnglishBiography` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 75, "UPDATE `TMDB_Person` SET `EnglishName` = '' WHERE `EnglishName` IS NULL; ALTER TABLE `TMDB_Person` MODIFY COLUMN `EnglishName` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 76, "UPDATE `TMDB_Season` SET `EnglishOverview` = '' WHERE `EnglishOverview` IS NULL; ALTER TABLE `TMDB_Season` MODIFY COLUMN `EnglishOverview` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 77, "UPDATE `TMDB_Season` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_Season` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 78, "UPDATE `TMDB_Show` SET `ContentRatings` = '' WHERE `ContentRatings` IS NULL; ALTER TABLE `TMDB_Show` MODIFY COLUMN `ContentRatings` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 79, "UPDATE `TMDB_Show` SET `EnglishOverview` = '' WHERE `EnglishOverview` IS NULL; ALTER TABLE `TMDB_Show` MODIFY COLUMN `EnglishOverview` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 80, "UPDATE `TMDB_Show` SET `EnglishTitle` = '' WHERE `EnglishTitle` IS NULL; ALTER TABLE `TMDB_Show` MODIFY COLUMN `EnglishTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 81, "UPDATE `TMDB_Show` SET `OriginalLanguageCode` = '' WHERE `OriginalLanguageCode` IS NULL; ALTER TABLE `TMDB_Show` MODIFY COLUMN `OriginalLanguageCode` varchar(5) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 82, "UPDATE `TMDB_Show` SET `OriginalTitle` = '' WHERE `OriginalTitle` IS NULL; ALTER TABLE `TMDB_Show` MODIFY COLUMN `OriginalTitle` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 83, "UPDATE `TMDB_Title` SET `CountryCode` = '' WHERE `CountryCode` IS NULL; ALTER TABLE `TMDB_Title` MODIFY COLUMN `CountryCode` varchar(5) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 84, "UPDATE `TMDB_Title` SET `LanguageCode` = '' WHERE `LanguageCode` IS NULL; ALTER TABLE `TMDB_Title` MODIFY COLUMN `LanguageCode` varchar(5) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 85, "UPDATE `TMDB_Title` SET `Value` = '' WHERE `Value` IS NULL; ALTER TABLE `TMDB_Title` MODIFY COLUMN `Value` varchar(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 86, "UPDATE `VideoLocal` SET `FileName` = '' WHERE `FileName` IS NULL; ALTER TABLE `VideoLocal` MODIFY COLUMN `FileName` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 87, "UPDATE `VideoLocal` SET `Hash` = '' WHERE `Hash` IS NULL; ALTER TABLE `VideoLocal` MODIFY COLUMN `Hash` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 88, "UPDATE `VideoLocal_HashDigest` SET `Type` = '' WHERE `Type` IS NULL; ALTER TABLE `VideoLocal_HashDigest` MODIFY COLUMN `Type` varchar(32) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 89, "UPDATE `VideoLocal_HashDigest` SET `Value` = '' WHERE `Value` IS NULL; ALTER TABLE `VideoLocal_HashDigest` MODIFY COLUMN `Value` text CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(185, 90, "UPDATE `VideoLocal_Place` SET `FilePath` = '' WHERE `FilePath` IS NULL; ALTER TABLE `VideoLocal_Place` MODIFY COLUMN `FilePath` text CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),

        // Only damaged when the database was created outside Shoko: it then keeps the server's
        // default collation, so `MySQLFixUTF8MB4` finds these too. Shoko's own `CREATE DATABASE`
        // already uses utf8mb4_unicode_ci and leaves them alone.
        new(185, 91, "UPDATE `AniDB_Episode` SET `Rating` = '' WHERE `Rating` IS NULL; ALTER TABLE `AniDB_Episode` MODIFY COLUMN `Rating` varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 92, "UPDATE `AniDB_Episode` SET `Votes` = '' WHERE `Votes` IS NULL; ALTER TABLE `AniDB_Episode` MODIFY COLUMN `Votes` varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 93, "UPDATE `AnimeEpisode_User` SET `UserTags` = '' WHERE `UserTags` IS NULL; ALTER TABLE `AnimeEpisode_User` MODIFY COLUMN `UserTags` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 94, "UPDATE `AnimeSeries_User` SET `UserTags` = '' WHERE `UserTags` IS NULL; ALTER TABLE `AnimeSeries_User` MODIFY COLUMN `UserTags` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 95, "UPDATE `Versions` SET `VersionType` = '' WHERE `VersionType` IS NULL; ALTER TABLE `Versions` MODIFY COLUMN `VersionType` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(185, 96, "UPDATE `Versions` SET `VersionValue` = '' WHERE `VersionValue` IS NULL; ALTER TABLE `Versions` MODIFY COLUMN `VersionValue` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),

        // Widths SQL Server already declares and MySQL left as `text`, either from the start or from
        // `MySQLFixUTF8` widening everything it touched. Nothing longer can have reached these on
        // SQL Server, so the bound is what the data already is; each value is trimmed to it first,
        // since anything longer would fail the alter.
        new(186,  1, "UPDATE `AniDB_Anime_Relation` SET `RelationType` = LEFT(`RelationType`, 100) WHERE CHAR_LENGTH(`RelationType`) > 100; ALTER TABLE `AniDB_Anime_Relation` MODIFY COLUMN `RelationType` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(186,  2, "UPDATE `AnimeEpisode` SET `EpisodeNameOverride` = LEFT(`EpisodeNameOverride`, 500) WHERE CHAR_LENGTH(`EpisodeNameOverride`) > 500; ALTER TABLE `AnimeEpisode` MODIFY COLUMN `EpisodeNameOverride` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        // `AirsOn` is a `DayOfWeek`, which Fluent NHibernate stores by name: `Wednesday` is the longest at nine.
        new(186,  3, "UPDATE `AnimeSeries` SET `AirsOn` = LEFT(`AirsOn`, 10) WHERE CHAR_LENGTH(`AirsOn`) > 10; ALTER TABLE `AnimeSeries` MODIFY COLUMN `AirsOn` varchar(10) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(186,  4, "UPDATE `AnimeSeries` SET `SeriesNameOverride` = LEFT(`SeriesNameOverride`, 500) WHERE CHAR_LENGTH(`SeriesNameOverride`) > 500; ALTER TABLE `AnimeSeries` MODIFY COLUMN `SeriesNameOverride` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(186,  5, "UPDATE `CustomTag` SET `TagName` = LEFT(`TagName`, 500) WHERE CHAR_LENGTH(`TagName`) > 500; ALTER TABLE `CustomTag` MODIFY COLUMN `TagName` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        // The index has to go first: its 255-character prefix no longer fits the column, and a bounded
        // column does not need one.
        new(186,  6, "UPDATE `FilterPreset` SET `Name` = LEFT(`Name`, 250) WHERE CHAR_LENGTH(`Name`) > 250; ALTER TABLE `FilterPreset` DROP INDEX `IX_FilterPreset_Name`; ALTER TABLE `FilterPreset` MODIFY COLUMN `Name` varchar(250) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL; ALTER TABLE `FilterPreset` ADD INDEX `IX_FilterPreset_Name` (`Name`);"),
        new(186,  7, "UPDATE `ScanFile` SET `Hash` = LEFT(`Hash`, 100) WHERE CHAR_LENGTH(`Hash`) > 100; ALTER TABLE `ScanFile` MODIFY COLUMN `Hash` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(186,  8, "UPDATE `ScanFile` SET `HashResult` = LEFT(`HashResult`, 100) WHERE CHAR_LENGTH(`HashResult`) > 100; ALTER TABLE `ScanFile` MODIFY COLUMN `HashResult` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(187,  1),
        new(187,  2),
        new(187,  3),
        new(187,  4),
        new(187,  5),
        new(187,  6),
        new(187,  7),
        new(187,  8),
        new(187,  9),
        new(187, 10),
        new(187, 11),
        new(187, 12),
        new(187, 13),
        new(187, 14),
        new(187, 15),
        new(187, 16),
        new(187, 17),
        new(187, 18),
        new(187, 19),
        new(187, 20),
        new(187, 21),
        new(187, 22),
        new(187, 23),
        new(187, 24),
        new(187, 25),
        new(187, 26),
        new(187, 27),
        new(187, 28),
        new(187, 29),
        new(187, 30),
        new(187, 31),
        new(187, 32),
        new(187, 33),
        new(187, 34),
        new(187, 35),
        new(187, 36),
        new(187, 37),
        new(187, 38),
        new(187, 39),
        new(187, 40),
        new(187, 41),
        new(188,  1, "CREATE TABLE `AiringSchedule` ( `AiringScheduleID` INT NOT NULL AUTO_INCREMENT, `ProviderID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `ProviderName` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `SeriesSource` TINYINT UNSIGNED NOT NULL, `SeriesID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `SeasonID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Key` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `ChannelID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, `Tracks` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `FirstEpisodeNumber` INT NULL, `LastEpisodeNumber` INT NULL, `IsFinished` BIT NOT NULL, `TimeZoneID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, `Url` VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`AiringScheduleID`) );"),
        new(188,  2, "CREATE TABLE `EpisodeAiring` ( `EpisodeAiringID` INT NOT NULL AUTO_INCREMENT, `AiringScheduleID` INT NOT NULL, `Key` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `EpisodeSource` TINYINT UNSIGNED NOT NULL, `EpisodeID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Url` VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, `AiredAt` DATETIME NULL, `OriginalAiredAt` DATETIME NULL, `IsDelayed` BIT NOT NULL, `LinkedToID` INT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`EpisodeAiringID`) );"),
        new(188,  3, "CREATE TABLE `AiringChannel` ( `AiringChannelID` INT NOT NULL AUTO_INCREMENT, `ChannelID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Name` VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `NormalizedName` VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Type` TINYINT UNSIGNED NOT NULL, `Aliases` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `CreatedAt` DATETIME NOT NULL, PRIMARY KEY (`AiringChannelID`) );"),
        new(188,  4, "CREATE UNIQUE INDEX `UIX_AiringSchedule_Provider_Series_Season_Key` ON `AiringSchedule`(`ProviderID`, `SeriesSource`, `SeriesID`, `SeasonID`, `Key`);"),
        new(188,  5, "CREATE INDEX `IX_AiringSchedule_ProviderID` ON `AiringSchedule`(`ProviderID`);"),
        new(188,  6, "CREATE INDEX `IX_AiringSchedule_SeriesSource_SeriesID` ON `AiringSchedule`(`SeriesSource`, `SeriesID`);"),
        new(188,  7, "CREATE INDEX `IX_AiringSchedule_ChannelID` ON `AiringSchedule`(`ChannelID`);"),
        new(188,  8, "CREATE UNIQUE INDEX `UIX_EpisodeAiring_AiringScheduleID_Key` ON `EpisodeAiring`(`AiringScheduleID`, `Key`);"),
        new(188,  9, "CREATE INDEX `IX_EpisodeAiring_EpisodeSource_EpisodeID` ON `EpisodeAiring`(`EpisodeSource`, `EpisodeID`);"),
        new(188, 10, "CREATE INDEX `IX_EpisodeAiring_LinkedToID` ON `EpisodeAiring`(`LinkedToID`);"),
        new(188, 11, "CREATE UNIQUE INDEX `UIX_AiringChannel_ChannelID` ON `AiringChannel`(`ChannelID`);"),
        new(188, 12, "CREATE INDEX `IX_AiringChannel_Type_NormalizedName` ON `AiringChannel`(`Type`, `NormalizedName`);"),
        new(188, 13),
        new(189,  1, "CREATE TABLE `AiringScheduleSweepState` ( `AiringScheduleSweepStateID` INT NOT NULL AUTO_INCREMENT, `ProviderID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Cursor` VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, `LastRunAt` DATETIME NOT NULL, `LastOutcome` TINYINT UNSIGNED NOT NULL, `NoProgressCount` INT NOT NULL, PRIMARY KEY (`AiringScheduleSweepStateID`) );"),
        new(189,  2, "CREATE UNIQUE INDEX `UIX_AiringScheduleSweepState_ProviderID` ON `AiringScheduleSweepState`(`ProviderID`);"),
        new(190,  1, "ALTER TABLE `AniDB_Anime_Similar` ADD COLUMN `Ordering` INT NOT NULL DEFAULT 0;"),
        new(190,  2, DatabaseFixes.PopulateSimilarAnimeOrdering),
        new(191,  1, "CREATE TABLE `TMDB_Suggestion` ( `TMDB_SuggestionID` INT NOT NULL AUTO_INCREMENT, `TmdbEntityType` INT NOT NULL, `TmdbEntityID` INT NOT NULL, `SuggestedTmdbEntityID` INT NOT NULL, `Kind` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`TMDB_SuggestionID`) );"),
        new(191,  2, "CREATE UNIQUE INDEX `UIX_TMDB_Suggestion_Entity_Suggested_Kind` ON `TMDB_Suggestion`(`TmdbEntityType`, `TmdbEntityID`, `SuggestedTmdbEntityID`, `Kind`);"),
        new(191,  3, "CREATE INDEX `IX_TMDB_Suggestion_SuggestedTmdbEntityID` ON `TMDB_Suggestion`(`TmdbEntityType`, `SuggestedTmdbEntityID`);"),
        new(192,  1),
        new(192,  2),
        new(192,  3),
        new(193,  1, "ALTER TABLE `AnimeEpisode_User` DROP COLUMN `PlayedCount`, DROP COLUMN `StoppedCount`;"),
        new(193,  2, "ALTER TABLE `AnimeSeries_User` DROP COLUMN `PlayedCount`, DROP COLUMN `StoppedCount`;"),
        new(193,  3, "ALTER TABLE `AnimeGroup_User` DROP COLUMN `PlayedCount`, DROP COLUMN `StoppedCount`;"),
        new(193,  4, "DROP TABLE `ScanFile`;"),
        new(193,  5, "DROP TABLE `Scan`;"),
        new(193,  6, "DROP TABLE `Playlist`;"),
        new(193,  7, "ALTER TABLE `StoredReleaseInfo` ADD COLUMN `IsDeprecated` INT NOT NULL DEFAULT 0;"),
        new(193,  8, "UPDATE `StoredReleaseInfo` SET `IsDeprecated` = 1, `IsCorrupted` = 0 WHERE `IsCorrupted` <> 0 AND (`ProviderName` = 'AniDB' OR `ProviderName` LIKE 'AniDB+%' OR `ProviderName` LIKE '%+AniDB');"),
        new(194,  1, "DROP TABLE IF EXISTS `CrossRef_AniDB_Anilist_Episode`;"),
        new(194,  2, "DROP TABLE IF EXISTS `CrossRef_AniDB_Anilist_Anime`;"),
        new(194,  3, "DROP TABLE IF EXISTS `Anilist_Anime_Suggestion`;"),
        new(194,  4, "DROP TABLE IF EXISTS `Anilist_Anime_ExternalLink`;"),
        new(194,  5, "DROP TABLE IF EXISTS `Anilist_Anime_Relation`;"),
        new(194,  6, "DROP TABLE IF EXISTS `Anilist_Anime_Staff`;"),
        new(194,  7, "DROP TABLE IF EXISTS `Anilist_Anime_Character_Creator`;"),
        new(194,  8, "DROP TABLE IF EXISTS `Anilist_Anime_Character`;"),
        new(194,  9, "DROP TABLE IF EXISTS `Anilist_Creator`;"),
        new(194, 10, "DROP TABLE IF EXISTS `Anilist_Character`;"),
        new(194, 11, "DROP TABLE IF EXISTS `Anilist_Anime_Studio`;"),
        new(194, 12, "DROP TABLE IF EXISTS `Anilist_Studio`;"),
        new(194, 13, "DROP TABLE IF EXISTS `Anilist_Anime_Tag`;"),
        new(194, 14, "DROP TABLE IF EXISTS `Anilist_Tag`;"),
        new(194, 15, "DROP TABLE IF EXISTS `Anilist_Episode`;"),
        new(194, 16, "DROP TABLE IF EXISTS `Anilist_Anime`;"),
        new(194, 17, "ALTER TABLE `AnimeSeries` ADD `DisabledAutoMatchSources` text NULL;"),
        new(194, 18, "UPDATE `AnimeSeries` SET `DisabledAutoMatchSources` = CONCAT('[', SUBSTRING(CONCAT((CASE WHEN `DisableAutoMatchFlags` & 4 <> 0 THEN ',\"tmdb\"' ELSE '' END), (CASE WHEN `DisableAutoMatchFlags` & 32 <> 0 THEN ',\"anilist\"' ELSE '' END)), 2), ']') WHERE (`DisableAutoMatchFlags` & 36) <> 0;"),
        new(194, 19, "CREATE TABLE `CrossRef_AniDB_Metadata_Series` (`CrossRef_AniDB_Metadata_SeriesID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `AnidbAnimeID` INT NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `MatchRating` INT NOT NULL DEFAULT 0, `Ordering` INT NOT NULL DEFAULT 0, `WrittenBy` VARCHAR(36) NULL, `ProviderType` TINYINT UNSIGNED NOT NULL DEFAULT 2, PRIMARY KEY (`CrossRef_AniDB_Metadata_SeriesID`));"),
        new(194, 20, "CREATE INDEX `IX_CrossRef_AniDB_Metadata_Series_AnidbAnimeID` ON `CrossRef_AniDB_Metadata_Series`(`AnidbAnimeID`, `Source`);"),
        new(194, 21, "CREATE UNIQUE INDEX `UIX_CrossRef_AniDB_Metadata_Series_Link` ON `CrossRef_AniDB_Metadata_Series`(`Source`, `AnidbAnimeID`, `ProviderID`, `ProviderType`);"),
        new(194, 22, "CREATE UNIQUE INDEX `UIX_CrossRef_AniDB_Metadata_Series_Ordering` ON `CrossRef_AniDB_Metadata_Series`(`Source`, `AnidbAnimeID`, `Ordering`);"),
        new(194, 23, "INSERT INTO `CrossRef_AniDB_Metadata_Series` (`Source`, `AnidbAnimeID`, `ProviderID`, `MatchRating`, `Ordering`) SELECT 1, x.`AnidbAnimeID`, CAST(x.`TmdbShowID` AS CHAR), x.`MatchRating`, (SELECT COUNT(*) FROM `CrossRef_AniDB_TMDB_Show` y WHERE y.`AnidbAnimeID` = x.`AnidbAnimeID` AND y.`TmdbShowID` <> 0 AND y.`CrossRef_AniDB_TMDB_ShowID` < x.`CrossRef_AniDB_TMDB_ShowID` AND NOT EXISTS (SELECT 1 FROM `CrossRef_AniDB_TMDB_Show` w WHERE w.`AnidbAnimeID` = y.`AnidbAnimeID` AND w.`TmdbShowID` = y.`TmdbShowID` AND w.`CrossRef_AniDB_TMDB_ShowID` < y.`CrossRef_AniDB_TMDB_ShowID`)) FROM `CrossRef_AniDB_TMDB_Show` x WHERE x.`TmdbShowID` <> 0 AND NOT EXISTS (SELECT 1 FROM `CrossRef_AniDB_TMDB_Show` z WHERE z.`AnidbAnimeID` = x.`AnidbAnimeID` AND z.`TmdbShowID` = x.`TmdbShowID` AND z.`CrossRef_AniDB_TMDB_ShowID` < x.`CrossRef_AniDB_TMDB_ShowID`);"),
        new(194, 24, "CREATE TABLE `CrossRef_AniDB_Metadata_Movie` (`CrossRef_AniDB_Metadata_MovieID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `AnidbAnimeID` INT NOT NULL, `AnidbEpisodeID` INT NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `MatchRating` INT NOT NULL DEFAULT 0, `Ordering` INT NOT NULL DEFAULT 0, `WrittenBy` VARCHAR(36) NULL, PRIMARY KEY (`CrossRef_AniDB_Metadata_MovieID`));"),
        new(194, 25, "CREATE INDEX `IX_CrossRef_AniDB_Metadata_Movie_AnidbAnimeID` ON `CrossRef_AniDB_Metadata_Movie`(`AnidbAnimeID`, `Source`);"),
        new(194, 26, "CREATE INDEX `IX_CrossRef_AniDB_Metadata_Movie_AnidbEpisodeID` ON `CrossRef_AniDB_Metadata_Movie`(`AnidbEpisodeID`, `Source`);"),
        new(194, 27, "CREATE UNIQUE INDEX `UIX_CrossRef_AniDB_Metadata_Movie_Link` ON `CrossRef_AniDB_Metadata_Movie`(`Source`, `AnidbAnimeID`, `AnidbEpisodeID`, `ProviderID`);"),
        new(194, 28, "CREATE UNIQUE INDEX `UIX_CrossRef_AniDB_Metadata_Movie_Ordering` ON `CrossRef_AniDB_Metadata_Movie`(`Source`, `AnidbAnimeID`, `AnidbEpisodeID`, `Ordering`);"),
        new(194, 29, "INSERT INTO `CrossRef_AniDB_Metadata_Movie` (`Source`, `AnidbAnimeID`, `AnidbEpisodeID`, `ProviderID`, `MatchRating`, `Ordering`) SELECT 1, x.`AnidbAnimeID`, x.`AnidbEpisodeID`, CAST(x.`TmdbMovieID` AS CHAR), x.`MatchRating`, (SELECT COUNT(*) FROM `CrossRef_AniDB_TMDB_Movie` y WHERE y.`AnidbAnimeID` = x.`AnidbAnimeID` AND y.`AnidbEpisodeID` = x.`AnidbEpisodeID` AND y.`TmdbMovieID` <> 0 AND y.`CrossRef_AniDB_TMDB_MovieID` < x.`CrossRef_AniDB_TMDB_MovieID` AND NOT EXISTS (SELECT 1 FROM `CrossRef_AniDB_TMDB_Movie` w WHERE w.`AnidbAnimeID` = y.`AnidbAnimeID` AND w.`AnidbEpisodeID` = y.`AnidbEpisodeID` AND w.`TmdbMovieID` = y.`TmdbMovieID` AND w.`CrossRef_AniDB_TMDB_MovieID` < y.`CrossRef_AniDB_TMDB_MovieID`)) FROM `CrossRef_AniDB_TMDB_Movie` x WHERE x.`TmdbMovieID` <> 0 AND NOT EXISTS (SELECT 1 FROM `CrossRef_AniDB_TMDB_Movie` z WHERE z.`AnidbAnimeID` = x.`AnidbAnimeID` AND z.`AnidbEpisodeID` = x.`AnidbEpisodeID` AND z.`TmdbMovieID` = x.`TmdbMovieID` AND z.`CrossRef_AniDB_TMDB_MovieID` < x.`CrossRef_AniDB_TMDB_MovieID`);"),
        new(194, 30, "CREATE TABLE `CrossRef_AniDB_Metadata_Episode` (`CrossRef_AniDB_Metadata_EpisodeID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `AnidbAnimeID` INT NOT NULL, `AnidbEpisodeID` INT NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `ProviderParentID` VARCHAR(128) NOT NULL DEFAULT '', `MatchRating` INT NOT NULL DEFAULT 0, `Ordering` INT NOT NULL DEFAULT 0, `WrittenBy` VARCHAR(36) NULL, `ProviderSeasonID` VARCHAR(128) NULL, `SeasonNumber` INT NULL, `EpisodeNumber` INT NULL, PRIMARY KEY (`CrossRef_AniDB_Metadata_EpisodeID`));"),
        new(194, 31, "CREATE INDEX `IX_CrossRef_AniDB_Metadata_Episode_AnidbAnimeID` ON `CrossRef_AniDB_Metadata_Episode`(`AnidbAnimeID`, `Source`);"),
        new(194, 32, "CREATE INDEX `IX_CrossRef_AniDB_Metadata_Episode_AnidbEpisodeID` ON `CrossRef_AniDB_Metadata_Episode`(`AnidbEpisodeID`, `Source`);"),
        new(194, 33, "CREATE UNIQUE INDEX `UIX_CrossRef_AniDB_Metadata_Episode_Link` ON `CrossRef_AniDB_Metadata_Episode`(`Source`, `AnidbAnimeID`, `AnidbEpisodeID`, `ProviderID`);"),
        new(194, 34, "CREATE UNIQUE INDEX `UIX_CrossRef_AniDB_Metadata_Episode_Ordering` ON `CrossRef_AniDB_Metadata_Episode`(`Source`, `AnidbAnimeID`, `AnidbEpisodeID`, `Ordering`);"),
        new(194, 35, "INSERT INTO `CrossRef_AniDB_Metadata_Episode` (`Source`, `AnidbAnimeID`, `AnidbEpisodeID`, `ProviderID`, `ProviderParentID`, `MatchRating`, `Ordering`) SELECT 1, x.`AnidbAnimeID`, x.`AnidbEpisodeID`, CASE WHEN x.`TmdbEpisodeID` = 0 THEN '' ELSE CAST(x.`TmdbEpisodeID` AS CHAR) END, CASE WHEN x.`TmdbShowID` = 0 THEN '' ELSE CAST(x.`TmdbShowID` AS CHAR) END, x.`MatchRating`, (SELECT COUNT(*) FROM `CrossRef_AniDB_TMDB_Episode` y WHERE y.`AnidbAnimeID` = x.`AnidbAnimeID` AND y.`AnidbEpisodeID` = x.`AnidbEpisodeID` AND (y.`Ordering` < x.`Ordering` OR (y.`Ordering` = x.`Ordering` AND y.`CrossRef_AniDB_TMDB_EpisodeID` < x.`CrossRef_AniDB_TMDB_EpisodeID`)) AND NOT EXISTS (SELECT 1 FROM `CrossRef_AniDB_TMDB_Episode` w WHERE w.`AnidbAnimeID` = y.`AnidbAnimeID` AND w.`AnidbEpisodeID` = y.`AnidbEpisodeID` AND w.`TmdbEpisodeID` = y.`TmdbEpisodeID` AND (w.`Ordering` < y.`Ordering` OR (w.`Ordering` = y.`Ordering` AND w.`CrossRef_AniDB_TMDB_EpisodeID` < y.`CrossRef_AniDB_TMDB_EpisodeID`)))) FROM `CrossRef_AniDB_TMDB_Episode` x WHERE NOT EXISTS (SELECT 1 FROM `CrossRef_AniDB_TMDB_Episode` z WHERE z.`AnidbAnimeID` = x.`AnidbAnimeID` AND z.`AnidbEpisodeID` = x.`AnidbEpisodeID` AND z.`TmdbEpisodeID` = x.`TmdbEpisodeID` AND (z.`Ordering` < x.`Ordering` OR (z.`Ordering` = x.`Ordering` AND z.`CrossRef_AniDB_TMDB_EpisodeID` < x.`CrossRef_AniDB_TMDB_EpisodeID`)));"),
        new(194, 36, "CREATE TABLE `Metadata_Creator` (`Metadata_CreatorID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `Name` TEXT NOT NULL, `OriginalName` TEXT NULL, `Description` TEXT NULL, `Type` TINYINT UNSIGNED NOT NULL, `BirthDay` VARCHAR(10) NULL, `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00', `LastUpdatedAt` DATETIME NOT NULL, `Gender` INT NOT NULL DEFAULT 0, `Resources` TEXT NULL, `LastOrphanedAt` DATETIME NULL, `DeathDay` VARCHAR(10) NULL, PRIMARY KEY (`Metadata_CreatorID`));"),
        new(194, 37, "CREATE UNIQUE INDEX `UIX_Metadata_Creator_ProviderID` ON `Metadata_Creator`(`Source`, `ProviderID`);"),
        new(194, 38, "CREATE TABLE `Metadata_Character` (`Metadata_CharacterID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `Name` TEXT NOT NULL, `OriginalName` TEXT NULL, `Description` TEXT NULL, `Type` TINYINT UNSIGNED NOT NULL, `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00', `LastUpdatedAt` DATETIME NOT NULL, `Gender` INT NOT NULL DEFAULT 0, `BirthDay` VARCHAR(10) NULL, `Resources` TEXT NULL, `LastOrphanedAt` DATETIME NULL, PRIMARY KEY (`Metadata_CharacterID`));"),
        new(194, 39, "CREATE UNIQUE INDEX `UIX_Metadata_Character_ProviderID` ON `Metadata_Character`(`Source`, `ProviderID`);"),
        new(194, 40, "CREATE TABLE `Metadata_Cast` (`Metadata_CastID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `CreatorID` INT NULL, `CharacterID` INT NULL, `Name` TEXT NOT NULL, `RoleType` TINYINT UNSIGNED NOT NULL, `LanguageCode` VARCHAR(32) NULL, `Ordering` INT NOT NULL, `RoleNotes` TEXT NULL, `DubGroup` TEXT NULL, PRIMARY KEY (`Metadata_CastID`));"),
        new(194, 41, "CREATE INDEX `IX_Metadata_Cast_Entry` ON `Metadata_Cast`(`Source`, `EntityType`, `EntityID`);"),
        new(194, 42, "CREATE INDEX `IX_Metadata_Cast_CreatorID` ON `Metadata_Cast`(`CreatorID`);"),
        new(194, 43, "CREATE INDEX `IX_Metadata_Cast_CharacterID` ON `Metadata_Cast`(`CharacterID`);"),
        new(194, 44, "CREATE TABLE `Metadata_Crew` (`Metadata_CrewID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `CreatorID` INT NOT NULL, `Name` TEXT NOT NULL, `RoleType` TINYINT UNSIGNED NOT NULL, `LanguageCode` VARCHAR(32) NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_CrewID`));"),
        new(194, 45, "CREATE INDEX `IX_Metadata_Crew_Entry` ON `Metadata_Crew`(`Source`, `EntityType`, `EntityID`);"),
        new(194, 46, "CREATE INDEX `IX_Metadata_Crew_CreatorID` ON `Metadata_Crew`(`CreatorID`);"),
        new(194, 47, "CREATE TABLE `Metadata_Tag` (`Metadata_TagID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `Name` TEXT NOT NULL, `Description` TEXT NOT NULL, `Kind` TINYINT UNSIGNED NOT NULL, `Category` TEXT NULL, `IsSpoiler` BIT NOT NULL, `IsRestricted` BIT NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`Metadata_TagID`));"),
        new(194, 48, "CREATE UNIQUE INDEX `UIX_Metadata_Tag_ProviderID` ON `Metadata_Tag`(`Source`, `ProviderID`);"),
        new(194, 49, "CREATE TABLE `Metadata_Tag_Entry` (`Metadata_Tag_EntryID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `TagID` INT NOT NULL, `Weight` INT NULL, `IsSpoiler` BIT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_Tag_EntryID`));"),
        new(194, 50, "CREATE UNIQUE INDEX `UIX_Metadata_Tag_Entry_Link` ON `Metadata_Tag_Entry`(`Source`, `EntityType`, `EntityID`, `TagID`);"),
        new(194, 51, "CREATE INDEX `IX_Metadata_Tag_Entry_TagID` ON `Metadata_Tag_Entry`(`TagID`);"),
        new(194, 52, "CREATE TABLE `Metadata_Studio` (`Metadata_StudioID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `Name` TEXT NOT NULL, `OriginalName` TEXT NULL, `LastUpdatedAt` DATETIME NOT NULL, `LastOrphanedAt` DATETIME NULL, PRIMARY KEY (`Metadata_StudioID`));"),
        new(194, 53, "CREATE UNIQUE INDEX `UIX_Metadata_Studio_ProviderID` ON `Metadata_Studio`(`Source`, `ProviderID`);"),
        new(194, 54, "CREATE TABLE `Metadata_Studio_Entry` (`Metadata_Studio_EntryID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `StudioID` INT NOT NULL, `StudioType` TINYINT UNSIGNED NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_Studio_EntryID`));"),
        new(194, 55, "CREATE UNIQUE INDEX `UIX_Metadata_Studio_Entry_Link` ON `Metadata_Studio_Entry`(`Source`, `EntityType`, `EntityID`, `StudioID`, `StudioType`);"),
        new(194, 56, "CREATE INDEX `IX_Metadata_Studio_Entry_StudioID` ON `Metadata_Studio_Entry`(`StudioID`);"),
        new(194, 57, "CREATE TABLE `Metadata_Relation` (`Metadata_RelationID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `BaseType` TINYINT UNSIGNED NOT NULL, `BaseID` VARCHAR(128) NOT NULL, `RelatedType` TINYINT UNSIGNED NOT NULL, `RelatedID` VARCHAR(128) NOT NULL, `RelationType` TINYINT UNSIGNED NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_RelationID`));"),
        new(194, 58, "CREATE UNIQUE INDEX `UIX_Metadata_Relation_Link` ON `Metadata_Relation`(`Source`, `BaseType`, `BaseID`, `RelatedType`, `RelatedID`, `RelationType`);"),
        new(194, 59, "CREATE INDEX `IX_Metadata_Relation_Related` ON `Metadata_Relation`(`Source`, `RelatedType`, `RelatedID`);"),
        new(194, 60, "CREATE TABLE `Metadata_Suggestion` (`Metadata_SuggestionID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `BaseType` TINYINT UNSIGNED NOT NULL, `BaseID` VARCHAR(128) NOT NULL, `SuggestedType` TINYINT UNSIGNED NOT NULL, `SuggestedID` VARCHAR(128) NOT NULL, `Kind` INT NOT NULL, `Ranking` INT NULL, `ApprovalRating` DECIMAL(6,2) NULL, `Votes` INT NULL, `Score` INT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_SuggestionID`));"),
        new(194, 61, "CREATE UNIQUE INDEX `UIX_Metadata_Suggestion_Link` ON `Metadata_Suggestion`(`Source`, `BaseType`, `BaseID`, `SuggestedType`, `SuggestedID`, `Kind`);"),
        new(194, 62, "CREATE INDEX `IX_Metadata_Suggestion_Suggested` ON `Metadata_Suggestion`(`Source`, `SuggestedType`, `SuggestedID`);"),
        new(194, 63, "DELETE FROM `EpisodeAiring` WHERE `AiringScheduleID` IN (SELECT `AiringScheduleID` FROM `AiringSchedule` WHERE `ProviderID` = '281c9311-6a19-5915-90b5-0e59b3d19c45');"),
        new(194, 64, "DELETE FROM `AiringSchedule` WHERE `ProviderID` = '281c9311-6a19-5915-90b5-0e59b3d19c45';"),
        new(194, 65, "DELETE FROM `AiringScheduleSweepState` WHERE `ProviderID` = '281c9311-6a19-5915-90b5-0e59b3d19c45';"),
        new(194, 66, DatabaseFixes.MoveImagesToSourceValueFolders),
        new(194, 67, DatabaseFixes.PopulateImageAvailability),
        new(194, 68, "UPDATE `ShokoImage_Entity` SET `EntityType` = 15 WHERE `EntitySource` = 255 AND `EntityType` = 8;"),
        new(194, 69, "UPDATE `ShokoImage_Entity` SET `EntitySource` = 255 WHERE `EntitySource` = 0 AND `EntityType` = 3 AND `EntityID` LIKE '%:%:%';"),
        new(194, 70, "UPDATE `ShokoImage_Entity` SET `EntityType` = 3 WHERE `EntitySource` = 0 AND `EntityType` = 0 AND `EntityID` LIKE '%:%:%';"),
        new(194, 71, DatabaseFixes.MoveImageCrossReferencesToEntityIDs),
        new(194, 72, "CREATE TABLE `Metadata_Series` (`Metadata_SeriesID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `Type` INT NOT NULL, `AirDate` VARCHAR(10) NULL, `EndDate` VARCHAR(10) NULL, `Rating` DECIMAL(6,2) NOT NULL, `RatingVotes` INT NOT NULL, `IsRestricted` BIT NOT NULL, `ReleaseStatus` INT NOT NULL, `SourceMaterial` INT NOT NULL, `OriginalLanguageCode` VARCHAR(32) NULL, `Popularity` DOUBLE NULL, `FavoriteCount` INT NULL, `Resources` TEXT NULL, `CrossSourceIDs` TEXT NULL, `LastUpdatedAt` DATETIME NOT NULL, `PreferredOrderingID` VARCHAR(256) NULL, PRIMARY KEY (`Metadata_SeriesID`));"),
        new(194, 73, "CREATE UNIQUE INDEX `UIX_Metadata_Series_ProviderID` ON `Metadata_Series`(`Source`, `ProviderID`);"),
        new(194, 74, "CREATE TABLE `Metadata_Season` (`Metadata_SeasonID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `SeriesID` VARCHAR(128) NOT NULL, `SeasonNumber` INT NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`Metadata_SeasonID`));"),
        new(194, 75, "CREATE UNIQUE INDEX `UIX_Metadata_Season_ProviderID` ON `Metadata_Season`(`Source`, `ProviderID`);"),
        new(194, 76, "CREATE INDEX `IX_Metadata_Season_SeriesID` ON `Metadata_Season`(`Source`, `SeriesID`);"),
        new(194, 77, "CREATE TABLE `Metadata_Episode` (`Metadata_EpisodeID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `SeriesID` VARCHAR(128) NOT NULL, `SeasonID` VARCHAR(128) NULL, `SeasonNumber` INT NULL, `EpisodeNumber` INT NOT NULL, `Type` INT NOT NULL, `Rating` DECIMAL(6,2) NOT NULL, `RatingVotes` INT NOT NULL, `Runtime` INT NOT NULL, `AirDate` DATE NULL, `AirDateWithTime` DATETIME NULL, `LastUpdatedAt` DATETIME NOT NULL, `Resources` TEXT NULL, `CrossSourceIDs` TEXT NULL, `IsHidden` BIT NOT NULL DEFAULT 0, PRIMARY KEY (`Metadata_EpisodeID`));"),
        new(194, 78, "CREATE UNIQUE INDEX `UIX_Metadata_Episode_ProviderID` ON `Metadata_Episode`(`Source`, `ProviderID`);"),
        new(194, 79, "CREATE INDEX `IX_Metadata_Episode_SeriesID` ON `Metadata_Episode`(`Source`, `SeriesID`);"),
        new(194, 80, "CREATE INDEX `IX_Metadata_Episode_SeasonID` ON `Metadata_Episode`(`Source`, `SeasonID`);"),
        new(194, 81, "CREATE TABLE `Metadata_Movie` (`Metadata_MovieID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `ReleasedAt` DATE NULL, `IsRestricted` BIT NOT NULL, `IsVideo` BIT NOT NULL, `Rating` DECIMAL(6,2) NOT NULL, `RatingVotes` INT NOT NULL, `Resources` TEXT NULL, `CrossSourceIDs` TEXT NULL, `LastUpdatedAt` DATETIME NOT NULL, `OriginalLanguageCode` VARCHAR(32) NULL, PRIMARY KEY (`Metadata_MovieID`));"),
        new(194, 82, "CREATE UNIQUE INDEX `UIX_Metadata_Movie_ProviderID` ON `Metadata_Movie`(`Source`, `ProviderID`);"),
        new(194, 83, "CREATE TABLE `Metadata_Collection` (`Metadata_CollectionID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`Metadata_CollectionID`));"),
        new(194, 84, "CREATE UNIQUE INDEX `UIX_Metadata_Collection_ProviderID` ON `Metadata_Collection`(`Source`, `ProviderID`);"),
        new(194, 85, "CREATE TABLE `Metadata_Collection_Member` (`Metadata_Collection_MemberID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `CollectionID` VARCHAR(128) NOT NULL, `MemberType` TINYINT UNSIGNED NOT NULL, `MemberID` VARCHAR(128) NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_Collection_MemberID`));"),
        new(194, 86, "CREATE UNIQUE INDEX `UIX_Metadata_Collection_Member_Link` ON `Metadata_Collection_Member`(`Source`, `CollectionID`, `MemberType`, `MemberID`);"),
        new(194, 87, "CREATE INDEX `IX_Metadata_Collection_Member_Member` ON `Metadata_Collection_Member`(`Source`, `MemberType`, `MemberID`);"),
        new(194, 88, "CREATE TABLE `Metadata_Refresh` (`Metadata_RefreshID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `LastRefreshedAt` DATETIME NOT NULL, PRIMARY KEY (`Metadata_RefreshID`));"),
        new(194, 89, "CREATE UNIQUE INDEX `UIX_Metadata_Refresh_Entry` ON `Metadata_Refresh`(`Source`, `EntityType`, `ProviderID`);"),
        new(194, 90, "CREATE TABLE `Metadata_Ordering` (`Metadata_OrderingID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `SeriesSource` TINYINT UNSIGNED NOT NULL, `SeriesID` VARCHAR(128) NOT NULL, `Type` INT NOT NULL, `Name` TEXT NOT NULL, `Description` TEXT NULL, `CreatedAt` DATETIME NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`Metadata_OrderingID`));"),
        new(194, 91, "CREATE UNIQUE INDEX `UIX_Metadata_Ordering_ProviderID` ON `Metadata_Ordering`(`Source`, `ProviderID`);"),
        new(194, 92, "CREATE INDEX `IX_Metadata_Ordering_SeriesID` ON `Metadata_Ordering`(`SeriesSource`, `SeriesID`);"),
        new(194, 93, "CREATE TABLE `Metadata_Ordering_Group` (`Metadata_Ordering_GroupID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `OrderingID` VARCHAR(128) NOT NULL, `Position` INT NOT NULL, `Name` TEXT NOT NULL, `Description` TEXT NULL, `IsSpecial` BIT NOT NULL DEFAULT 0, PRIMARY KEY (`Metadata_Ordering_GroupID`));"),
        new(194, 94, "CREATE UNIQUE INDEX `UIX_Metadata_Ordering_Group_ProviderID` ON `Metadata_Ordering_Group`(`Source`, `ProviderID`);"),
        new(194, 95, "CREATE INDEX `IX_Metadata_Ordering_Group_OrderingID` ON `Metadata_Ordering_Group`(`Source`, `OrderingID`);"),
        new(194, 96, "CREATE TABLE `Metadata_Ordering_Entry` (`Metadata_Ordering_EntryID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `OrderingID` VARCHAR(128) NOT NULL, `GroupID` VARCHAR(128) NOT NULL, `Position` INT NOT NULL, `EpisodeSource` TINYINT UNSIGNED NOT NULL, `EpisodeID` VARCHAR(128) NOT NULL, PRIMARY KEY (`Metadata_Ordering_EntryID`));"),
        new(194, 97, "CREATE INDEX `IX_Metadata_Ordering_Entry_OrderingID` ON `Metadata_Ordering_Entry`(`Source`, `OrderingID`);"),
        new(194, 98, "CREATE INDEX `IX_Metadata_Ordering_Entry_EpisodeID` ON `Metadata_Ordering_Entry`(`EpisodeSource`, `EpisodeID`);"),
        new(194, 99, "ALTER TABLE `AnimeSeries` ADD COLUMN `PreferredOrderingID` VARCHAR(256) NULL;"),
        new(194, 100, "ALTER TABLE `AniDB_Anime` ADD COLUMN `PreferredOrderingID` VARCHAR(256) NULL;"),
        new(194, 101, "ALTER TABLE `AniDB_Episode` ADD COLUMN `IsHidden` BIT NOT NULL DEFAULT 0;"),
        new(194, 102, "ALTER TABLE `TMDB_Show` ADD COLUMN `PreferredOrderingID` VARCHAR(256) NULL;"),
        new(194, 103, "UPDATE `TMDB_Show` SET `PreferredOrderingID` = CONCAT('tmdb://ordering/', `PreferredAlternateOrderingID`) WHERE `PreferredAlternateOrderingID` <> '' AND CAST(`PreferredAlternateOrderingID` AS BINARY) <> CAST(`TmdbShowID` AS BINARY);"),
        new(194, 104, "ALTER TABLE `TMDB_Show` DROP COLUMN `PreferredAlternateOrderingID`;"),
        new(194, 105, "CREATE TABLE `Metadata_ContentRating` (`Metadata_ContentRatingID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `CountryCode` VARCHAR(32) NOT NULL, `LanguageCode` VARCHAR(32) NOT NULL, `Rating` VARCHAR(128) NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_ContentRatingID`));"),
        new(194, 106, "CREATE UNIQUE INDEX `UIX_Metadata_ContentRating_Country` ON `Metadata_ContentRating`(`Source`, `EntityType`, `EntityID`, `CountryCode`);"),
        new(194, 107, "CREATE TABLE `Metadata_Network` (`Metadata_NetworkID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `ProviderID` VARCHAR(128) NOT NULL, `Name` TEXT NOT NULL, `LastUpdatedAt` DATETIME NOT NULL, `LastOrphanedAt` DATETIME NULL, PRIMARY KEY (`Metadata_NetworkID`));"),
        new(194, 108, "CREATE UNIQUE INDEX `UIX_Metadata_Network_ProviderID` ON `Metadata_Network`(`Source`, `ProviderID`);"),
        new(194, 109, "CREATE TABLE `Metadata_Network_Entry` (`Metadata_Network_EntryID` INT NOT NULL AUTO_INCREMENT, `Source` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `NetworkID` INT NOT NULL, `Ordering` INT NOT NULL, PRIMARY KEY (`Metadata_Network_EntryID`));"),
        new(194, 110, "CREATE UNIQUE INDEX `UIX_Metadata_Network_Entry_Link` ON `Metadata_Network_Entry`(`Source`, `EntityType`, `EntityID`, `NetworkID`);"),
        new(194, 111, "CREATE INDEX `IX_Metadata_Network_Entry_NetworkID` ON `Metadata_Network_Entry`(`NetworkID`);"),
        new(194, 112, "UPDATE `StoredReleaseInfo` SET `IsDeprecated` = 1, `IsCorrupted` = 0 WHERE `IsCorrupted` <> 0 AND `ProviderName` LIKE '%+AniDB+%';"),
        new(194, 113, "CREATE TABLE `Metadata_Title` (`Metadata_TitleID` INT NOT NULL AUTO_INCREMENT, `EntitySource` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `Source` TINYINT UNSIGNED NOT NULL, `Language` VARCHAR(32) NOT NULL, `LanguageCode` VARCHAR(32) NOT NULL, `CountryCode` VARCHAR(32) NULL, `ScriptCode` VARCHAR(8) NULL, `TitleType` TINYINT UNSIGNED NOT NULL, `Value` LONGTEXT NOT NULL, `IsEnabled` BIT NOT NULL, `Preference` TINYINT UNSIGNED NOT NULL, `Ordering` INT NOT NULL, `ReferenceID` INT NULL, PRIMARY KEY (`Metadata_TitleID`));"),
        new(194, 114, "CREATE TABLE `Metadata_Overview` (`Metadata_OverviewID` INT NOT NULL AUTO_INCREMENT, `EntitySource` TINYINT UNSIGNED NOT NULL, `EntityType` TINYINT UNSIGNED NOT NULL, `EntityID` VARCHAR(128) NOT NULL, `Source` TINYINT UNSIGNED NOT NULL, `Language` VARCHAR(32) NOT NULL, `LanguageCode` VARCHAR(32) NOT NULL, `CountryCode` VARCHAR(32) NULL, `ScriptCode` VARCHAR(8) NULL, `Value` LONGTEXT NOT NULL, `IsEnabled` BIT NOT NULL, `Preference` TINYINT UNSIGNED NOT NULL, `Ordering` INT NOT NULL, `ReferenceID` INT NULL, PRIMARY KEY (`Metadata_OverviewID`));"),
        new(194, 115, "ALTER TABLE `TMDB_Show` ADD COLUMN `EnglishTitleListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 116, "ALTER TABLE `TMDB_Show` ADD COLUMN `EnglishOverviewListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 117, "ALTER TABLE `TMDB_Season` ADD COLUMN `EnglishTitleListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 118, "ALTER TABLE `TMDB_Season` ADD COLUMN `EnglishOverviewListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 119, "ALTER TABLE `TMDB_Episode` ADD COLUMN `EnglishTitleListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 120, "ALTER TABLE `TMDB_Episode` ADD COLUMN `EnglishOverviewListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 121, "ALTER TABLE `TMDB_Movie` ADD COLUMN `EnglishTitleListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 122, "ALTER TABLE `TMDB_Movie` ADD COLUMN `EnglishOverviewListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 123, "ALTER TABLE `TMDB_Collection` ADD COLUMN `EnglishTitleListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 124, "ALTER TABLE `TMDB_Collection` ADD COLUMN `EnglishOverviewListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 125, "ALTER TABLE `TMDB_Person` ADD COLUMN `EnglishOverviewListed` BIT NOT NULL DEFAULT 0;"),
        new(194, 126, DatabaseFixes.MigrateTmdbTitles),
        new(194, 127, DatabaseFixes.MigrateTmdbOverviews),
        new(194, 128, DatabaseFixes.MigrateTmdbPersonAliases),
        new(194, 129, DatabaseFixes.MigrateAnidbAnimeTitles),
        new(194, 130, DatabaseFixes.MigrateAnidbEpisodeTitles),
        new(194, 131, DatabaseFixes.MigrateAnidbTagOverrides),
        new(194, 132, DatabaseFixes.MigrateShokoTexts),
        new(194, 133, "DROP TABLE `AniDB_Anime_Title`;"),
        new(194, 134, "DROP TABLE `AniDB_Episode_Title`;"),
        new(194, 135, "DROP TABLE `TMDB_Title`;"),
        new(194, 136, "DROP TABLE `TMDB_Overview`;"),
        new(194, 137, "DROP TABLE `CrossRef_AniDB_TMDB_Show`;"),
        new(194, 138, "DROP TABLE `CrossRef_AniDB_TMDB_Movie`;"),
        new(194, 139, "DROP TABLE `CrossRef_AniDB_TMDB_Episode`;"),
        new(194, 140, "ALTER TABLE `AniDB_Anime` DROP COLUMN `AllTitles`;"),
        new(194, 141, "ALTER TABLE `AniDB_Tag` DROP COLUMN `TagNameOverride`;"),
        new(194, 142, "ALTER TABLE `TMDB_Person` DROP COLUMN `Aliases`;"),
        new(194, 143, "ALTER TABLE `AnimeSeries` DROP COLUMN `SeriesNameOverride`;"),
        new(194, 144, "ALTER TABLE `AnimeEpisode` DROP COLUMN `EpisodeNameOverride`;"),
        new(194, 145, "ALTER TABLE `AnimeGroup` DROP COLUMN `GroupName`;"),
        new(194, 146, "ALTER TABLE `AnimeGroup` DROP COLUMN `Description`;"),
        new(194, 147, "ALTER TABLE `AnimeGroup` DROP COLUMN `IsManuallyNamed`;"),
        new(194, 148, "ALTER TABLE `AnimeGroup` DROP COLUMN `OverrideDescription`;"),
        new(194, 149, "CREATE TABLE `AniDB_Resource` (`AniDB_ResourceID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `EpisodeID` INT NULL, `ResourceType` INT NOT NULL, `Ordering` INT NOT NULL, `Identifiers` LONGTEXT NOT NULL, `Urls` LONGTEXT NOT NULL, PRIMARY KEY (`AniDB_ResourceID`));"),
        new(194, 150, "CREATE INDEX `IX_AniDB_Resource_AnimeID` ON `AniDB_Resource`(`AnimeID`);"),
        new(194, 151, "CREATE INDEX `IX_AniDB_Resource_EpisodeID` ON `AniDB_Resource`(`EpisodeID`);"),
        new(194, 152, "ALTER TABLE `AniDB_Anime` DROP COLUMN `ANNID`;"),
        new(194, 153, "ALTER TABLE `AniDB_Anime` DROP COLUMN `AllCinemaID`;"),
        new(194, 154, "ALTER TABLE `AniDB_Anime` DROP COLUMN `AnisonID`;"),
        new(194, 155, "ALTER TABLE `AniDB_Anime` DROP COLUMN `SyoboiID`;"),
        new(194, 156, "ALTER TABLE `AniDB_Anime` DROP COLUMN `VNDBID`;"),
        new(194, 157, "ALTER TABLE `AniDB_Anime` DROP COLUMN `BangumiID`;"),
        new(194, 158, "ALTER TABLE `AniDB_Anime` DROP COLUMN `LainID`;"),
        new(194, 159, "ALTER TABLE `AniDB_Anime` DROP COLUMN `Site_JP`;"),
        new(194, 160, "ALTER TABLE `AniDB_Anime` DROP COLUMN `Site_EN`;"),
        new(194, 161, "ALTER TABLE `AniDB_Anime` DROP COLUMN `Wikipedia_ID`;"),
        new(194, 162, "ALTER TABLE `AniDB_Anime` DROP COLUMN `WikipediaJP_ID`;"),
        new(194, 163, "ALTER TABLE `AniDB_Anime` DROP COLUMN `CrunchyrollID`;"),
        new(194, 164, "ALTER TABLE `AniDB_Anime` DROP COLUMN `FunimationID`;"),
        new(194, 165, "ALTER TABLE `AniDB_Anime` DROP COLUMN `HiDiveID`;"),
        new(194, 166, DatabaseFixes.PopulateAnidbResources),
        new(194, 167, "CREATE TABLE `ScheduledAction` ( `ScheduledActionID` INT NOT NULL AUTO_INCREMENT, `ActionID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Triggers` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, `LastRunAt` DATETIME NULL, `CreatedAt` DATETIME NOT NULL, PRIMARY KEY (`ScheduledActionID`) );"),
        new(194, 168, "CREATE UNIQUE INDEX `UIX_ScheduledAction_ActionID` ON `ScheduledAction`(`ActionID`);"),
        new(194, 169, "ALTER TABLE `EpisodeAiring` ADD COLUMN `Kind` TINYINT UNSIGNED NOT NULL DEFAULT 0;"),
        new(194, 170, "ALTER TABLE `ScheduledAction` ADD COLUMN `LastScheduledRunAt` DATETIME NULL;"),
        // Whether a stored last run came from a trigger or by hand is not known, so every one
        // is taken as a trigger's.
        new(194, 171, "UPDATE `ScheduledAction` SET `LastScheduledRunAt` = `LastRunAt`;"),
        new(194, 172, "CREATE INDEX `IX_FileNameHash_Hash` ON `FileNameHash`(`Hash`);"),
        // TMDB's episode groups are read by episode for every episode's orderings, which
        // without an index meant a full scan each time.
        new(194, 173, "CREATE INDEX `IX_TMDB_AlternateOrdering_Episode_TmdbEpisodeID` ON `TMDB_AlternateOrdering_Episode`(`TmdbEpisodeID`);"),
        new(194, 174, "CREATE INDEX `IX_TMDB_AlternateOrdering_Episode_TmdbShowID` ON `TMDB_AlternateOrdering_Episode`(`TmdbShowID`);"),
        new(194, 175, "CREATE INDEX `IX_TMDB_AlternateOrdering_Episode_TmdbEpisodeGroupID` ON `TMDB_AlternateOrdering_Episode`(`TmdbEpisodeGroupID`);"),
        new(194, 176, "CREATE INDEX `IX_TMDB_AlternateOrdering_Episode_TmdbEpisodeGroupCollectionID` ON `TMDB_AlternateOrdering_Episode`(`TmdbEpisodeGroupCollectionID`);"),
        // Clears what interrupted purges left of unlinked entries, and has the orphan purge
        // refresh the linked ones soon after start.
        new(194, 177, DatabaseFixes.PurgeMetadataLeftovers),
        new(194, 178, "ALTER TABLE `Metadata_Episode` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 179, "ALTER TABLE `Metadata_Network` ADD COLUMN `CountryOfOrigin` TEXT NULL;"),
        // A network a user's ordering names before its source wrote it is a stub,
        // never written by its source.
        new(194, 180, "ALTER TABLE `Metadata_Network` MODIFY `LastUpdatedAt` DATETIME NULL;"),
        new(194, 181, "ALTER TABLE `Metadata_Series` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 182, "ALTER TABLE `Metadata_Movie` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 183, "ALTER TABLE `Metadata_Suggestion` ADD COLUMN `ApprovalVotes` INT NULL;"),
        // A stored entry's creation date. Every existing row has a last update,
        // as the column is not nullable, so it stands in for the creation date.
        new(194, 184, "ALTER TABLE `Metadata_Series` ADD COLUMN `CreatedAt` DATETIME NULL;"),
        new(194, 185, "UPDATE `Metadata_Series` SET `CreatedAt` = `LastUpdatedAt`;"),
        new(194, 186, "ALTER TABLE `Metadata_Series` MODIFY `CreatedAt` DATETIME NOT NULL;"),
        new(194, 187, "ALTER TABLE `Metadata_Season` ADD COLUMN `CreatedAt` DATETIME NULL;"),
        new(194, 188, "UPDATE `Metadata_Season` SET `CreatedAt` = `LastUpdatedAt`;"),
        new(194, 189, "ALTER TABLE `Metadata_Season` MODIFY `CreatedAt` DATETIME NOT NULL;"),
        new(194, 190, "ALTER TABLE `Metadata_Episode` ADD COLUMN `CreatedAt` DATETIME NULL;"),
        new(194, 191, "UPDATE `Metadata_Episode` SET `CreatedAt` = `LastUpdatedAt`;"),
        new(194, 192, "ALTER TABLE `Metadata_Episode` MODIFY `CreatedAt` DATETIME NOT NULL;"),
        new(194, 193, "ALTER TABLE `Metadata_Movie` ADD COLUMN `CreatedAt` DATETIME NULL;"),
        new(194, 194, "UPDATE `Metadata_Movie` SET `CreatedAt` = `LastUpdatedAt`;"),
        new(194, 195, "ALTER TABLE `Metadata_Movie` MODIFY `CreatedAt` DATETIME NOT NULL;"),
        new(194, 196, "ALTER TABLE `Metadata_Collection` ADD COLUMN `CreatedAt` DATETIME NULL;"),
        new(194, 197, "UPDATE `Metadata_Collection` SET `CreatedAt` = `LastUpdatedAt`;"),
        new(194, 198, "ALTER TABLE `Metadata_Collection` MODIFY `CreatedAt` DATETIME NOT NULL;"),
        new(194, 199, "ALTER TABLE `Metadata_Movie` ADD COLUMN `Runtime` INT NULL;"),
        new(194, 200, "ALTER TABLE `Metadata_Studio` ADD COLUMN `CountryOfOrigin` TEXT NULL;"),
        new(194, 201, "ALTER TABLE `Metadata_Creator` ADD COLUMN `IsRestricted` BIT NOT NULL DEFAULT 0;"),
        new(194, 202, "ALTER TABLE `Metadata_Creator` ADD COLUMN `ExtraData` TEXT NULL;"),
        // When an AniDB anime or episode was first stored. The epoch marks the rows
        // stored before the column, which the fix after fills from what is known.
        new(194, 203, "ALTER TABLE `AniDB_Anime` ADD COLUMN `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(194, 204, "ALTER TABLE `AniDB_Episode` ADD COLUMN `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(194, 205, DatabaseFixes.BackfillAnidbCreationDates),
        // A creator, character or studio a credit or link names before its source
        // wrote it is a stub, never written by its source.
        new(194, 206, "ALTER TABLE `Metadata_Creator` MODIFY `LastUpdatedAt` DATETIME NULL;"),
        new(194, 207, "ALTER TABLE `Metadata_Character` MODIFY `LastUpdatedAt` DATETIME NULL;"),
        new(194, 208, "ALTER TABLE `Metadata_Studio` MODIFY `LastUpdatedAt` DATETIME NULL;"),
        // When the core last refreshed an entry of a plugin source, now kept on the entry's own row: a
        // series, movie or collection after a full refresh, a person, studio or network after every
        // attempt. The times move over from Metadata_Refresh; those of no stored entry go with it.
        new(194, 209, "ALTER TABLE `Metadata_Series` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 210, "ALTER TABLE `Metadata_Movie` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 211, "ALTER TABLE `Metadata_Collection` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 212, "ALTER TABLE `Metadata_Creator` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 213, "ALTER TABLE `Metadata_Character` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 214, "ALTER TABLE `Metadata_Studio` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 215, "ALTER TABLE `Metadata_Network` ADD COLUMN `LastRefreshedAt` DATETIME NULL;"),
        new(194, 216, "UPDATE `Metadata_Series` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Series`.`Source` AND r.`EntityType` = 2 AND r.`ProviderID` = `Metadata_Series`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 217, "UPDATE `Metadata_Movie` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Movie`.`Source` AND r.`EntityType` = 5 AND r.`ProviderID` = `Metadata_Movie`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 218, "UPDATE `Metadata_Collection` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Collection`.`Source` AND r.`EntityType` = 1 AND r.`ProviderID` = `Metadata_Collection`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 219, "UPDATE `Metadata_Creator` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Creator`.`Source` AND r.`EntityType` = 9 AND r.`ProviderID` = `Metadata_Creator`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 220, "UPDATE `Metadata_Character` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Character`.`Source` AND r.`EntityType` = 10 AND r.`ProviderID` = `Metadata_Character`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 221, "UPDATE `Metadata_Studio` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Studio`.`Source` AND r.`EntityType` = 7 AND r.`ProviderID` = `Metadata_Studio`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 222, "UPDATE `Metadata_Network` SET `LastRefreshedAt` = (SELECT r.`LastRefreshedAt` FROM `Metadata_Refresh` r WHERE r.`Source` = `Metadata_Network`.`Source` AND r.`EntityType` = 8 AND r.`ProviderID` = `Metadata_Network`.`ProviderID` COLLATE utf8mb4_unicode_ci);"),
        new(194, 223, "DROP TABLE `Metadata_Refresh`;"),
        new(194, 224, DatabaseFixes.MoveWebAOMPresetsToPlugin),
        // A country may be rated more than once, and every entry with images gets extra data, which pins
        // its default images.
        new(194, 225, "DROP INDEX `UIX_Metadata_ContentRating_Country` ON `Metadata_ContentRating`;"),
        new(194, 226, "CREATE INDEX `IX_Metadata_ContentRating_Entry` ON `Metadata_ContentRating`(`Source`, `EntityType`, `EntityID`);"),
        new(194, 227, "ALTER TABLE `Metadata_Season` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 228, "ALTER TABLE `Metadata_Collection` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 229, "ALTER TABLE `Metadata_Character` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 230, "ALTER TABLE `Metadata_Studio` ADD COLUMN `ExtraData` TEXT NULL;"),
        new(194, 231, "ALTER TABLE `Metadata_Network` ADD COLUMN `ExtraData` TEXT NULL;"),
        // TMDB moves out of the core: its shows, seasons, episodes, movies, collections, people,
        // companies, networks, credits, orderings, suggestions and default texts are copied into the
        // shared tables under the same IDs, show and season credits are gathered from the episodes',
        // choices naming a show's default ordering take the default ordering ID of other sources, and
        // the episode links record the numbers TMDB's tables gave them.
        new(194, 232, DatabaseFixes.CopyTmdbShows),
        new(194, 233, DatabaseFixes.CopyTmdbSeasons),
        new(194, 234, DatabaseFixes.CopyTmdbEpisodes),
        new(194, 235, DatabaseFixes.CopyTmdbMovies),
        new(194, 236, DatabaseFixes.CopyTmdbCollections),
        new(194, 237, DatabaseFixes.CopyTmdbCollectionMovies),
        new(194, 238, DatabaseFixes.CopyTmdbContentRatings),
        new(194, 239, DatabaseFixes.CopyTmdbTags),
        new(194, 240, DatabaseFixes.CopyTmdbPeople),
        new(194, 241, DatabaseFixes.CopyTmdbCompanies),
        new(194, 242, DatabaseFixes.CopyTmdbCompanyLinks),
        new(194, 243, DatabaseFixes.CopyTmdbNetworks),
        new(194, 244, DatabaseFixes.CopyTmdbShowNetworks),
        new(194, 245, DatabaseFixes.CopyTmdbEpisodeCast),
        new(194, 246, DatabaseFixes.CopyTmdbEpisodeCrew),
        new(194, 247, DatabaseFixes.CopyTmdbMovieCast),
        new(194, 248, DatabaseFixes.CopyTmdbMovieCrew),
        new(194, 249, DatabaseFixes.AggregateTmdbShowCast),
        new(194, 250, DatabaseFixes.AggregateTmdbShowCrew),
        new(194, 251, DatabaseFixes.CopyTmdbOrderings),
        new(194, 252, DatabaseFixes.CopyTmdbOrderingGroups),
        new(194, 253, DatabaseFixes.CopyTmdbOrderingEpisodes),
        new(194, 254, DatabaseFixes.CopyTmdbOrderingNetworks),
        new(194, 255, DatabaseFixes.CopyTmdbSuggestions),
        new(194, 256, DatabaseFixes.CopyTmdbDefaultTitles),
        new(194, 257, DatabaseFixes.CopyTmdbDefaultOverviews),
        new(194, 258, DatabaseFixes.RewriteTmdbDefaultOrderingIDs),
        new(194, 259, DatabaseFixes.FillTmdbEpisodeLinkNumbers),
        new(194, 260, DatabaseFixes.CopyTmdbDefaultImages),
        // TMDB's own tables go once everything in them is in the shared ones.
        new(194, 261, "DROP TABLE TMDB_AlternateOrdering_Episode;"),
        new(194, 262, "DROP TABLE TMDB_AlternateOrdering_Season;"),
        new(194, 263, "DROP TABLE TMDB_AlternateOrdering;"),
        new(194, 264, "DROP TABLE TMDB_Collection_Movie;"),
        new(194, 265, "DROP TABLE TMDB_Collection;"),
        new(194, 266, "DROP TABLE TMDB_Company_Entity;"),
        new(194, 267, "DROP TABLE TMDB_Company;"),
        new(194, 268, "DROP TABLE TMDB_Episode_Cast;"),
        new(194, 269, "DROP TABLE TMDB_Episode_Crew;"),
        new(194, 270, "DROP TABLE TMDB_Movie_Cast;"),
        new(194, 271, "DROP TABLE TMDB_Movie_Crew;"),
        new(194, 272, "DROP TABLE TMDB_Show_Network;"),
        new(194, 273, "DROP TABLE TMDB_Network;"),
        new(194, 274, "DROP TABLE TMDB_Suggestion;"),
        new(194, 275, "DROP TABLE TMDB_Episode;"),
        new(194, 276, "DROP TABLE TMDB_Season;"),
        new(194, 277, "DROP TABLE TMDB_Movie;"),
        new(194, 278, "DROP TABLE TMDB_Show;"),
        new(194, 279, "DROP TABLE TMDB_Person;"),
        // When an AniDB or stored character or creator was first saved. Rows saved before the
        // column take their last update; a creator or stub never fetched keeps the epoch.
        new(194, 280, "ALTER TABLE `AniDB_Character` ADD COLUMN `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(194, 281, "ALTER TABLE `AniDB_Creator` ADD COLUMN `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(194, 282, AddMetadata_CharacterCreatedAt),
        new(194, 283, AddMetadata_CreatorCreatedAt),
        new(194, 284, "UPDATE `AniDB_Character` SET `CreatedAt` = `LastUpdated`;"),
        new(194, 285, "UPDATE `AniDB_Creator` SET `CreatedAt` = `LastUpdatedAt` WHERE `LastUpdatedAt` > '1970-01-01 00:00:00';"),
        new(194, 286, "UPDATE `Metadata_Character` SET `CreatedAt` = `LastUpdatedAt` WHERE `CreatedAt` = '1970-01-01 00:00:00' AND `LastUpdatedAt` IS NOT NULL;"),
        new(194, 287, "UPDATE `Metadata_Creator` SET `CreatedAt` = `LastUpdatedAt` WHERE `CreatedAt` = '1970-01-01 00:00:00' AND `LastUpdatedAt` IS NOT NULL;"),
        new(194, 288, DatabaseFixes.RemoveTmdbGenericSeasonTitles),
        new(194, 289, DatabaseFixes.AddOrderingGroupSeasonNumber),
        new(194, 290, DatabaseFixes.FixAnidbTitleLanguageCodeCasing),
        new(194, 291, DatabaseFixes.RemoveGenericTitles),
        new(194, 292, DatabaseFixes.CopyOrderingTexts),
        new(194, 293, "ALTER TABLE `Metadata_Ordering` DROP COLUMN `Name`;"),
        new(194, 294, "ALTER TABLE `Metadata_Ordering` DROP COLUMN `Description`;"),
        new(194, 295, "ALTER TABLE `Metadata_Ordering_Group` DROP COLUMN `Name`;"),
        new(194, 296, "ALTER TABLE `Metadata_Ordering_Group` DROP COLUMN `Description`;"),
        new(194, 297, "ALTER TABLE `AniDB_Episode` MODIFY `AirDate` INT NULL;"),
        new(194, 298, "UPDATE `AniDB_Episode` SET `AirDate` = NULL WHERE `AirDate` = 0;"),
        new(194, 299, DatabaseFixes.RestoreAnidbPlaceholderAirDates),
        new(194, 300, "ALTER TABLE `AiringChannel` ADD `CountryCode` VARCHAR(2) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(194, 301, DatabaseFixes.KeyAiringChannelsByCountry),
        new(194, 302, "CREATE TABLE `AniDB_Anime_StartSeasonOverride` ( `AniDB_Anime_StartSeasonOverrideID` INT NOT NULL AUTO_INCREMENT, `AnimeID` INT NOT NULL, `Year` INT NOT NULL, `Season` TINYINT UNSIGNED NOT NULL, `UserID` INT NULL, `CreatedAt` DATETIME NOT NULL, `UpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`AniDB_Anime_StartSeasonOverrideID`) );"),
        new(194, 303, "CREATE UNIQUE INDEX `UIX_AniDB_Anime_StartSeasonOverride_AnimeID` ON `AniDB_Anime_StartSeasonOverride`(`AnimeID`);"),
        new(194, 304, "ALTER TABLE `AiringChannel` ADD COLUMN `IsHidden` BIT NOT NULL DEFAULT 0;"),
        new(194, 305, DatabaseFixes.RestoreAnidbAnimeDates),
        new(194, 306, "UPDATE `AiringSchedule` SET `FirstEpisodeNumber` = 1 WHERE `FirstEpisodeNumber` IS NULL;"),
        new(194, 307, "ALTER TABLE `AiringSchedule` MODIFY `FirstEpisodeNumber` INT NOT NULL;"),
        new(194, 308, "ALTER TABLE `EpisodeAiring` ADD COLUMN `SequenceNumber` INT NULL;"),
        new(194, 309, "ALTER TABLE `EpisodeAiring` MODIFY `EpisodeSource` TINYINT UNSIGNED NULL;"),
        new(194, 310, "ALTER TABLE `EpisodeAiring` MODIFY `EpisodeID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(194, 311, "CREATE INDEX `IX_EpisodeAiring_AiringScheduleID_SequenceNumber` ON `EpisodeAiring`(`AiringScheduleID`, `SequenceNumber`);"),
        new(194, 312, DatabaseFixes.AssignEpisodeAiringSequenceNumbers),
        new(195,   1, DatabaseFixes.RepairExternalSubtitleLanguages),
        new(195,   2, DatabaseFixes.RepairRegionTaggedStreamLanguages),
        new(196,   1, "DELETE FROM `ShokoImage_Entity` WHERE `ID` IN (SELECT `ID` FROM (SELECT `ID`, ROW_NUMBER() OVER (PARTITION BY `EntitySource`, `EntityType`, `EntityID`, `ImageID`, `ImageType`, `Source` ORDER BY `IsPreferred` DESC, `ID`) AS `RowNumber` FROM `ShokoImage_Entity`) AS `Ranked` WHERE `RowNumber` > 1);"),
        new(196,   2, "CREATE UNIQUE INDEX `UIX_ShokoImage_Entity_Entity_Image` ON `ShokoImage_Entity`(`EntitySource`, `EntityType`, `EntityID`, `ImageID`, `ImageType`, `Source`);"),
        new(197,   1, "ALTER TABLE `JMMUser` DROP COLUMN `CanEditServerSettings`;"),
        new(197,   2, "CREATE TABLE `UserConfiguration` ( `UserConfigurationID` INT NOT NULL AUTO_INCREMENT, `JMMUserID` INT NOT NULL, `ConfigurationID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `PluginID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `Configuration` MEDIUMTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL, `UpdatedAt` DATETIME NOT NULL, PRIMARY KEY (`UserConfigurationID`) );"),
        new(197,   3, "CREATE UNIQUE INDEX `UIX_UserConfiguration_JMMUserID_ConfigurationID` ON `UserConfiguration`(`JMMUserID`, `ConfigurationID`);"),
        new(198,   1, "ALTER TABLE `AiringSchedule` MODIFY COLUMN `SeriesID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `SeasonID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `Key` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,   2, "ALTER TABLE `EpisodeAiring` MODIFY COLUMN `Key` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `EpisodeID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(198,   3, "ALTER TABLE `AniDB_Anime` MODIFY COLUMN `PreferredOrderingID` VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(198,   4, "ALTER TABLE `AnimeSeries` MODIFY COLUMN `PreferredOrderingID` VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(198,   5, "ALTER TABLE `CrossRef_AniDB_Metadata_Series` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,   6, "ALTER TABLE `CrossRef_AniDB_Metadata_Movie` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,   7, "ALTER TABLE `CrossRef_AniDB_Metadata_Episode` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `ProviderParentID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '', MODIFY COLUMN `ProviderSeasonID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(198,   8, "ALTER TABLE `Metadata_Cast` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,   9, "ALTER TABLE `Metadata_Character` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  10, "ALTER TABLE `Metadata_Collection` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  11, "ALTER TABLE `Metadata_Collection_Member` MODIFY COLUMN `CollectionID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `MemberID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  12, "ALTER TABLE `Metadata_ContentRating` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  13, "ALTER TABLE `Metadata_Creator` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  14, "ALTER TABLE `Metadata_Crew` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  15, "ALTER TABLE `Metadata_Episode` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `SeriesID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `SeasonID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(198,  16, "ALTER TABLE `Metadata_Movie` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  17, "ALTER TABLE `Metadata_Network` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  18, "ALTER TABLE `Metadata_Network_Entry` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  19, "ALTER TABLE `Metadata_Ordering` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `SeriesID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  20, "ALTER TABLE `Metadata_Ordering_Entry` MODIFY COLUMN `OrderingID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `GroupID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `EpisodeID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  21, "ALTER TABLE `Metadata_Ordering_Group` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `OrderingID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  22, "ALTER TABLE `Metadata_Overview` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  23, "ALTER TABLE `Metadata_Relation` MODIFY COLUMN `BaseID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `RelatedID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  24, "ALTER TABLE `Metadata_Season` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `SeriesID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  25, "ALTER TABLE `Metadata_Series` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `PreferredOrderingID` VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(198,  26, "ALTER TABLE `Metadata_Studio` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  27, "ALTER TABLE `Metadata_Studio_Entry` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  28, "ALTER TABLE `Metadata_Suggestion` MODIFY COLUMN `BaseID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, MODIFY COLUMN `SuggestedID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  29, "ALTER TABLE `Metadata_Tag` MODIFY COLUMN `ProviderID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  30, "ALTER TABLE `Metadata_Tag_Entry` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  31, "ALTER TABLE `Metadata_Title` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  32, "ALTER TABLE `ShokoImage` MODIFY COLUMN `ResourceID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  33, "ALTER TABLE `ShokoImage_Entity` MODIFY COLUMN `EntityID` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(198,  34, "ALTER TABLE `UserConfiguration` MODIFY COLUMN `ConfigurationID` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;"),
        new(199,   1, DatabaseFixes.RepairRegionTaggedStreamLanguages),
        new(200,   1, DatabaseFixes.CopyPeopleTexts),
        new(200,   2, "ALTER TABLE `Metadata_Creator` DROP COLUMN `Name`;"),
        new(200,   3, "ALTER TABLE `Metadata_Creator` DROP COLUMN `OriginalName`;"),
        new(200,   4, "ALTER TABLE `Metadata_Creator` DROP COLUMN `Description`;"),
        new(200,   5, "ALTER TABLE `Metadata_Character` DROP COLUMN `Name`;"),
        new(200,   6, "ALTER TABLE `Metadata_Character` DROP COLUMN `OriginalName`;"),
        new(200,   7, "ALTER TABLE `Metadata_Character` DROP COLUMN `Description`;"),
        new(201,   1, "ALTER TABLE `StoredReleaseInfo` MODIFY COLUMN `AudioLanguages` VARCHAR(1024) NULL;"),
        new(201,   2, "ALTER TABLE `StoredReleaseInfo` MODIFY COLUMN `SubtitleLanguages` VARCHAR(1024) NULL;"),
        new(202,   1, DatabaseFixes.MigrateStoredFilterParameters),
        new(203,   1, "ALTER TABLE `ScheduledAction` ADD COLUMN `PluginID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(204,   1, "ALTER TABLE `AiringScheduleSweepState` ADD COLUMN `SweepID` VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"),
        new(204,   2, "ALTER TABLE `AiringScheduleSweepState` ADD COLUMN `SweepStartedAt` DATETIME NULL;"),
        new(204,   3, "ALTER TABLE `AiringScheduleSweepState` ADD COLUMN `ChunkIndex` INT NOT NULL DEFAULT 0;"),
        new(205,   1, """
                       UPDATE `StoredReleaseInfo` sri
                       SET sri.`CrossReferences` = (
                           SELECT JSON_ARRAYAGG(
                               JSON_OBJECT(
                                   'IDs', CASE
                                       WHEN x.episode > 0 AND x.anime > 0
                                       THEN JSON_ARRAY(CONCAT('anidb://episode/', x.episode), CONCAT('anidb://series/', x.anime))
                                       WHEN x.episode > 0
                                       THEN JSON_ARRAY(CONCAT('anidb://episode/', x.episode))
                                       WHEN x.anime > 0
                                       THEN JSON_ARRAY(CONCAT('anidb://series/', x.anime))
                                       ELSE JSON_ARRAY()
                                   END,
                                   'PercentageStart', JSON_EXTRACT(x.val, '$.PercentageStart') + 0,
                                   'PercentageEnd', JSON_EXTRACT(x.val, '$.PercentageEnd') + 0
                               )
                           )
                           FROM JSON_TABLE(sri.`CrossReferences`, '$[*]' COLUMNS (
                               val JSON PATH '$',
                               episode BIGINT PATH '$.ProviderIDs.AniDB_Episode' NULL ON EMPTY NULL ON ERROR,
                               anime BIGINT PATH '$.ProviderIDs.AniDB_Anime' NULL ON EMPTY NULL ON ERROR
                           )) AS x
                       )
                       WHERE sri.`CrossReferences` LIKE '%"ProviderIDs"%'
                       """),
        new(205,   2, "ALTER TABLE `VideoLocal_User` DROP COLUMN `ClientData`;"),
        new(205,   3, "ALTER TABLE `VideoLocal_User` ADD COLUMN `UserTags` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL;"),
        new(205,   4, "ALTER TABLE `Metadata_Season` ADD COLUMN `Resources` TEXT NULL;"),
        new(206,   1, DatabaseFixes.EnsureNoOrphanedGroupsOrSeries),
        new(207,   1, "ALTER TABLE `ImportFolder` ADD COLUMN `IsNetworkShare` INT NULL;"),
        new(207,   2, "RENAME TABLE `ImportFolder` TO `ShokoManagedFolder`;"),
        new(207,   3, "ALTER TABLE `ShokoManagedFolder` RENAME COLUMN `ImportFolderID` TO `ID`;"),
        new(207,   4, "ALTER TABLE `ShokoManagedFolder` RENAME COLUMN `ImportFolderName` TO `Name`;"),
        new(207,   5, "ALTER TABLE `ShokoManagedFolder` RENAME COLUMN `ImportFolderLocation` TO `Path`;"),
        new(207,   6, "ALTER TABLE `VideoLocal_Place` RENAME COLUMN `VideoLocal_Place_ID` TO `ID`;"),
        new(207,   7, "ALTER TABLE `VideoLocal_Place` RENAME COLUMN `VideoLocalID` TO `VideoID`;"),
        new(207,   8, "ALTER TABLE `VideoLocal_Place` RENAME COLUMN `ImportFolderID` TO `ManagedFolderID`;"),
        new(207,   9, "ALTER TABLE `VideoLocal_Place` RENAME COLUMN `FilePath` TO `RelativePath`;"),
        new(207,  10, "ALTER TABLE `AniDB_Tag` RENAME COLUMN `TagName` TO `TagNameSource`;"),
        new(207,  11, "RENAME TABLE `JMMUser` TO `ShokoUser`;"),
        new(207,  12, "ALTER TABLE `ShokoUser` RENAME COLUMN `JMMUserID` TO `ID`;"),
        new(207,  13, "ALTER TABLE `AnimeEpisode_User` RENAME COLUMN `JMMUserID` TO `UserID`;"),
        new(207,  14, "ALTER TABLE `AnimeSeries_User` RENAME COLUMN `JMMUserID` TO `UserID`;"),
        new(207,  15, "ALTER TABLE `AnimeGroup_User` RENAME COLUMN `JMMUserID` TO `UserID`;"),
        new(207,  16, "ALTER TABLE `VideoLocal_User` RENAME COLUMN `JMMUserID` TO `UserID`;"),
        new(207,  17, "ALTER TABLE `UserConfiguration` RENAME COLUMN `JMMUserID` TO `UserID`;"),
        new(207,  18, "ALTER TABLE `UserConfiguration` RENAME INDEX `UIX_UserConfiguration_JMMUserID_ConfigurationID` TO `UIX_UserConfiguration_UserID_ConfigurationID`;"),
        new(208,   1, "ALTER TABLE `AuthTokens` ADD COLUMN `CreatedAt` DATETIME NULL;"),
        new(208,   2, "ALTER TABLE `AuthTokens` ADD COLUMN `LastUsedAt` DATETIME NULL;"),
        new(209,   1, "ALTER TABLE `VideoLocal_Place` ADD COLUMN `IsKept` BIT NOT NULL DEFAULT 0;"),
        new(209,   2, "ALTER TABLE `VideoLocal_Place` ADD COLUMN `PrimaryLocationID` INT NOT NULL DEFAULT 0;"),
        new(209,   3, "ALTER TABLE `VideoLocal_Place` ADD COLUMN `IsSymbolicLink` BIT NOT NULL DEFAULT 0;"),
        new(209,   4, "ALTER TABLE `VideoLocal_Place` ADD COLUMN `SymbolicLinkTarget` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(209,   5, "UPDATE `VideoLocal_Place` SET `PrimaryLocationID` = `ID`;"),
        new(209,   6, "CREATE INDEX `IX_VideoLocal_Place_PrimaryLocationID` ON `VideoLocal_Place`(`PrimaryLocationID`);"),
        new(209,   7, DatabaseFixes.RepairVideoFileGroups),
        new(210,   1, "ALTER TABLE `Metadata_Ordering` ADD COLUMN `IsSourceDefault` BIT NOT NULL DEFAULT 0;"),
        new(210,   2, "ALTER TABLE `Metadata_Ordering` ADD COLUMN `SourceDefaultCountries` TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;"),
        new(210,   3, "ALTER TABLE `Metadata_Ordering` ADD COLUMN `AbsoluteNumbering` INT NOT NULL DEFAULT 0;"),
        new(210,   4, "ALTER TABLE `Metadata_Ordering_Entry` ADD COLUMN `EpisodeNumber` INT NULL;"),
        new(211,   1, "CREATE INDEX IX_AniDB_Anime_Staff_AnimeID_RoleType ON AniDB_Anime_Staff(AnimeID, RoleType);"),
        new(212,   1, "UPDATE `VideoLocal` SET `DateTimeUpdated` = CASE WHEN `DateTimeCreated` >= '1000-01-01' THEN `DateTimeCreated` ELSE NOW() END WHERE `DateTimeUpdated` < '1000-01-01';"),
        new(212,   2, "UPDATE `VideoLocal` SET `DateTimeCreated` = `DateTimeUpdated` WHERE `DateTimeCreated` < '1000-01-01';"),
        new(212,   3, "UPDATE `VideoLocal` SET `DateTimeImported` = NULL WHERE `DateTimeImported` < '1000-01-01';"),
        new(212,   4, "UPDATE `VideoLocal` SET `LastAVDumped` = NULL WHERE `LastAVDumped` < '1000-01-01';"),
        new(212,   5, "UPDATE `VideoLocal_User` SET `WatchedDate` = NULL WHERE `WatchedDate` < '1000-01-01';"),
        new(212,   6, "UPDATE `VideoLocal_User` SET `LastUpdated` = COALESCE(`WatchedDate`, NOW()) WHERE `LastUpdated` < '1000-01-01';"),
        new(212,   7, DatabaseFixes.RepairMixedUpPreferredPosters),
        new(213,   1, "ALTER TABLE `VideoLocal_User` ADD COLUMN `ResumeDuration` BIGINT NULL;"),
        new(214,   1, "UPDATE `StoredReleaseInfo` SET `PreventRescan` = 1 WHERE `ProviderName` = 'User' OR `ProviderName` LIKE 'User+%' OR `ProviderName` LIKE '%+User' OR `ProviderName` LIKE '%+User+%';"),
        new(215,   1, "UPDATE `ShokoImage_Entity` SET `EntityReleasedAt` = NULL WHERE `EntityReleasedAt` < '0001-01-02';"),
    ];

    #endregion

    #region Tables | Rename Commands

    private readonly List<DatabaseCommand> _linuxTableFixes =
    [
        new("RENAME TABLE anidb_anime TO AniDB_Anime;"),
        new("RENAME TABLE anidb_anime_category TO AniDB_Anime_Category;"),
        new("RENAME TABLE anidb_anime_character TO AniDB_Anime_Character;"),
        new("RENAME TABLE anidb_anime_defaultimage TO AniDB_Anime_DefaultImage;"),
        new("RENAME TABLE anidb_anime_relation TO AniDB_Anime_Relation;"),
        new("RENAME TABLE anidb_anime_review TO AniDB_Anime_Review;"),
        new("RENAME TABLE anidb_anime_similar TO AniDB_Anime_Similar;"),
        new("RENAME TABLE anidb_anime_tag TO AniDB_Anime_Tag;"),
        new("RENAME TABLE anidb_anime_title TO AniDB_Anime_Title;"),
        new("RENAME TABLE anidb_category TO AniDB_Category;"),
        new("RENAME TABLE anidb_character TO AniDB_Character;"),
        new("RENAME TABLE anidb_character_seiyuu TO AniDB_Character_Seiyuu;"),
        new("RENAME TABLE anidb_episode TO AniDB_Episode;"),
        new("RENAME TABLE anidb_file TO AniDB_File;"),
        new("RENAME TABLE anidb_groupstatus TO AniDB_GroupStatus;"),
        new("RENAME TABLE anidb_myliststats TO AniDB_MylistStats;"),
        new("RENAME TABLE anidb_recommendation TO AniDB_Recommendation;"),
        new("RENAME TABLE anidb_releasegroup TO AniDB_ReleaseGroup;"),
        new("RENAME TABLE anidb_review TO AniDB_Review;"),
        new("RENAME TABLE anidb_seiyuu TO AniDB_Seiyuu;"),
        new("RENAME TABLE anidb_tag TO AniDB_Tag;"),
        new("RENAME TABLE anidb_vote TO AniDB_Vote;"),
        new("RENAME TABLE animeepisode TO AnimeEpisode;"),
        new("RENAME TABLE animeepisode_user TO AnimeEpisode_User;"),
        new("RENAME TABLE animegroup TO AnimeGroup;"),
        new("RENAME TABLE animegroup_user TO AnimeGroup_User;"),
        new("RENAME TABLE animeseries TO AnimeSeries;"),
        new("RENAME TABLE animeseries_user TO AnimeSeries_User;"),
        new("RENAME TABLE bookmarkedanime TO BookmarkedAnime;"),
        new("RENAME TABLE commandrequest TO CommandRequest;"),
        new("RENAME TABLE crossref_anidb_mal TO CrossRef_AniDB_MAL;"),
        new("RENAME TABLE crossref_anidb_other TO CrossRef_AniDB_Other;"),
        new("RENAME TABLE crossref_anidb_trakt TO CrossRef_AniDB_Trakt;"),
        new("RENAME TABLE crossref_anidb_trakt_episode TO CrossRef_AniDB_Trakt_Episode;"),
        new("RENAME TABLE crossref_anidb_traktv2 TO CrossRef_AniDB_TraktV2;"),
        new("RENAME TABLE crossref_anidb_tvdb TO CrossRef_AniDB_TvDB;"),
        new("RENAME TABLE crossref_anidb_tvdb_episode TO CrossRef_AniDB_TvDB_Episode;"),
        new("RENAME TABLE crossref_anidb_tvdbv2 TO CrossRef_AniDB_TvDBV2;"),
        new("RENAME TABLE crossref_customtag TO CrossRef_CustomTag;"),
        new("RENAME TABLE crossref_file_episode TO CrossRef_File_Episode;"),
        new("RENAME TABLE crossref_languages_anidb_file TO CrossRef_Languages_AniDB_File;"),
        new("RENAME TABLE crossref_subtitles_anidb_file TO CrossRef_Subtitles_AniDB_File;"),
        new("RENAME TABLE customtag TO CustomTag;"),
        new("RENAME TABLE duplicatefile TO DuplicateFile;"),
        new("RENAME TABLE fileffdshowpreset TO FileFfdshowPreset;"),
        new("RENAME TABLE filenamehash TO FileNameHash;"),
        new("RENAME TABLE groupfilter TO GroupFilter;"),
        new("RENAME TABLE groupfiltercondition TO GroupFilterCondition;"),
        new("RENAME TABLE ignoreanime TO IgnoreAnime;"),
        new("RENAME TABLE importfolder TO ImportFolder;"),
        new("RENAME TABLE jmmuser TO JMMUser;"),
        new("RENAME TABLE language TO Language;"),
        new("RENAME TABLE logmessage TO LogMessage;"),
        new("RENAME TABLE moviedb_fanart TO MovieDB_Fanart;"),
        new("RENAME TABLE moviedb_movie TO MovieDB_Movie;"),
        new("RENAME TABLE moviedb_poster TO MovieDB_Poster;"),
        new("RENAME TABLE playlist TO Playlist;"),
        new("RENAME TABLE renamescript TO RenameScript;"),
        new("RENAME TABLE scheduledupdate TO ScheduledUpdate;"),
        new("RENAME TABLE trakt_episode TO Trakt_Episode;"),
        new("RENAME TABLE trakt_friend TO Trakt_Friend;"),
        new("RENAME TABLE trakt_imagefanart TO Trakt_ImageFanart;"),
        new("RENAME TABLE trakt_imageposter TO Trakt_ImagePoster;"),
        new("RENAME TABLE trakt_season TO Trakt_Season;"),
        new("RENAME TABLE trakt_show TO Trakt_Show;"),
        new("RENAME TABLE tvdb_episode TO TvDB_Episode;"),
        new("RENAME TABLE tvdb_imagefanart TO TvDB_ImageFanart;"),
        new("RENAME TABLE tvdb_imageposter TO TvDB_ImagePoster;"),
        new("RENAME TABLE tvdb_imagewidebanner TO TvDB_ImageWideBanner;"),
        new("RENAME TABLE tvdb_series TO TvDB_Series;"),
        new("RENAME TABLE videoinfo TO VideoInfo;"),
        new("RENAME TABLE videolocal TO VideoLocal;"),
        new("RENAME TABLE videolocal_user TO VideoLocal_User;")
    ];

    #endregion

    #region Tables | MySQL Helpers

    private static void DropMALIndex()
    {
        using MySqlConnection conn = new(ConnectionString);
        conn.Open();
        var query =
            @"SELECT 1 FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_NAME = 'CrossRef_AniDB_MAL' AND INDEX_NAME = 'UIX_CrossRef_AniDB_MAL_MALID';";
        MySqlCommand cmd = new(query, conn);
        var result = cmd.ExecuteScalar();
        // not exists
        if (result == null)
            return;
        query = "DROP INDEX `UIX_CrossRef_AniDB_MAL_MALID` ON `CrossRef_AniDB_MAL`;";
        cmd = new MySqlCommand(query, conn);
        cmd.ExecuteScalar();
    }

    private static void DropAniDBUniqueIndex()
    {
        using MySqlConnection conn = new(ConnectionString);
        conn.Open();
        var query =
            @"SELECT 1 FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_NAME = 'AniDB_File' AND INDEX_NAME = 'UIX_AniDB_File_FileID';";
        MySqlCommand cmd = new(query, conn);
        var result = cmd.ExecuteScalar();
        // not exists
        if (result == null)
            return;
        query = "DROP INDEX `UIX_AniDB_File_FileID` ON `AniDB_File`;";
        cmd = new MySqlCommand(query, conn);
        cmd.ExecuteScalar();
    }

    /// <remarks>
    /// A <see cref="DatabaseCommandType.PostDatabaseFix"/>, so on a database migrating in one pass this
    /// runs after every patch, v170's case-sensitive columns included. <c>utf8mb4_bin</c> is therefore
    /// left alone: it is already utf8mb4, and converting it would undo the case-sensitivity that hashes
    /// and paths are compared with — on a fresh install only, since a database that ran this long ago
    /// never runs it again.
    /// </remarks>
    private static void MySQLFixUTF8()
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        var sql =
            "SELECT `TABLE_SCHEMA`, `TABLE_NAME`, `COLUMN_NAME`, `DATA_TYPE`, `CHARACTER_MAXIMUM_LENGTH` " +
            "FROM information_schema.COLUMNS " +
            $"WHERE table_schema = '{settings.Database.Schema}' " +
            "AND collation_name NOT IN ('utf8mb4_unicode_ci', 'utf8mb4_bin')";
        using var conn = new MySqlConnection(ConnectionString);
        var mySQL = (MySQL)ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().Instance!;
        conn.Open();
        var rows = mySQL.ExecuteReader(conn, sql);
        if (rows.Count > 0)
        {
            foreach (var row in rows)
            {
                var alter = row[3].ToString()!.ToLowerInvariant() switch
                {
                    "text" or
                    "mediumtext" or
                    "tinytext" or
                    "longtext" => $"ALTER TABLE `{row[1]}` MODIFY `{row[2]}` {row[3]} CHARACTER SET 'utf8mb4' COLLATE 'utf8mb4_unicode_ci'",
                    _ => $"ALTER TABLE `{row[1]}` MODIFY `{row[2]}` {row[3]}({row[4]}) CHARACTER SET 'utf8mb4' COLLATE 'utf8mb4_unicode_ci'",
                };
                mySQL.ExecuteCommand(conn, alter);
            }
        }
    }

    private static Tuple<bool, string?> AddMetadata_CharacterCreatedAt(object connection)
        => AddCreatedAtIfMissing(connection, "Metadata_Character");

    private static Tuple<bool, string?> AddMetadata_CreatorCreatedAt(object connection)
        => AddCreatedAtIfMissing(connection, "Metadata_Creator");

    // A table created before its CREATE TABLE gained the column gets it here.
    internal static Tuple<bool, string?> AddCreatedAtIfMissing(object connection, string tableName)
    {
        try
        {
            var conn = (MySqlConnection)connection;
            var mySQL = (MySQL)ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().Instance!;
            var query = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS " +
                $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{tableName}' AND COLUMN_NAME = 'CreatedAt';";
            if (mySQL.ExecuteScalar(conn, query) is 0)
                mySQL.Execute(conn, $"ALTER TABLE `{tableName}` ADD COLUMN `CreatedAt` DATETIME NOT NULL DEFAULT '1970-01-01 00:00:00';");
        }
        catch (Exception e)
        {
            return new Tuple<bool, string?>(false, e.ToString());
        }

        return new Tuple<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> MySQLFixUTF8MB4(object connection)
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        var sql =
            "SELECT `TABLE_SCHEMA`, `TABLE_NAME`, `COLUMN_NAME`, `DATA_TYPE`, `CHARACTER_MAXIMUM_LENGTH` " +
            "FROM information_schema.COLUMNS " +
            $"WHERE table_schema = '{settings.Database.Schema}' " +
            "AND collation_name IN ('utf8_general_ci', 'utf8mb3_general_ci')";
        var conn = (MySqlConnection)connection;
        var mySQL = (MySQL)ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().Instance!;
        var rows = mySQL.ExecuteReader(conn, sql);
        if (rows.Count > 0)
        {
            foreach (var row in rows)
            {
                var alter = row[3].ToString()!.ToLowerInvariant() switch
                {
                    "text" or
                    "mediumtext" or
                    "tinytext" or
                    "longtext" => $"ALTER TABLE `{row[1]}` MODIFY `{row[2]}` {row[3]} CHARACTER SET 'utf8mb4' COLLATE 'utf8mb4_unicode_ci'",
                    _ => $"ALTER TABLE `{row[1]}` MODIFY `{row[2]}` {row[3]}({row[4]}) CHARACTER SET 'utf8mb4' COLLATE 'utf8mb4_unicode_ci'",
                };
                mySQL.Execute(conn, alter);
            }
        }
        return new Tuple<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> SetDefaultCollationToUTF8MB4(object connection)
    {
        var settings = ISettingsProvider.Instance.GetSettings();

        var conn = (MySqlConnection)connection;
        var mySQL = (MySQL)ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().Instance!;
        mySQL.Execute(conn, $"ALTER DATABASE `{settings.Database.Schema}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;");
        return new Tuple<bool, string?>(true, null);
    }

    #endregion
}
