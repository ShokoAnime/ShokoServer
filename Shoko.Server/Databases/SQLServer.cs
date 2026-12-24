using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentNHibernate.Cfg;
using FluentNHibernate.Cfg.Db;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using NHibernate;
using NHibernate.AdoNet;
using NHibernate.Driver;
using Shoko.Abstractions.Core.Services;
using Shoko.Server.Databases.NHibernate;
using Shoko.Server.Extensions;
using Shoko.Server.Repositories;
using Shoko.Server.Server;
using Shoko.Server.Services;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry.Database;

// ReSharper disable InconsistentNaming

#pragma warning disable CS0618
namespace Shoko.Server.Databases;

public class SQLServer(SystemService systemService) : BaseDatabase<SqlConnection>(systemService)
{
    public override string Name { get; } = "SQLServer";

    private int? _requiredVersion;

    public override int RequiredVersion => _requiredVersion ??= _createVersionTable
        .Concat(_updateVersionTable)
        .Concat(_createTables)
        .Concat(_patchCommands)
        .Max(x => x.Version);

    protected override Tuple<bool, string?> ExecuteCommand(SqlConnection connection, string command)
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

    protected override void Execute(SqlConnection connection, string command)
    {
        using var cmd = new SqlCommand(command, connection);
        cmd.CommandTimeout = 0;
        cmd.ExecuteNonQuery();
    }

    protected override long ExecuteScalar(SqlConnection connection, string command)
    {
        using var cmd = new SqlCommand(command, connection);
        cmd.CommandTimeout = 0;
        var result = cmd.ExecuteScalar();
        return long.Parse(result.ToString()!);
    }

    protected override List<object[]> ExecuteReader(SqlConnection connection, string command)
    {
        using var cmd = new SqlCommand(command, connection);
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
        ConnectionWrapper(GetConnectionString(), conn =>
        {
            var row = ExecuteReader(conn, """
                SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int),
                       CAST(SERVERPROPERTY('EngineEdition') AS int),
                       (SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME())
                """)[0];
            reason = GetUnsupportedServerReason(Convert.ToInt32(row[0]), Convert.ToInt32(row[1]), Convert.ToInt32(row[2]), conn.Database);
        });
        return reason;
    }

    /// <summary>
    /// Checks the server and the database against what the schema steps use:
    /// <c>CONCAT_WS</c>, from SQL Server 2017 (major version 14), and
    /// <c>OPENJSON</c>, which also needs the database's compatibility level
    /// at 130 or higher. Azure SQL reports an older major version while
    /// having both, so only its compatibility level is checked.
    /// </summary>
    /// <param name="majorVersion">The server's <c>ProductMajorVersion</c>.</param>
    /// <param name="engineEdition">The server's <c>EngineEdition</c>: 5 is Azure SQL Database, 8 Azure SQL Managed Instance.</param>
    /// <param name="compatibilityLevel">The database's compatibility level.</param>
    /// <param name="databaseName">The database's name, for the message.</param>
    /// <returns>Why the server cannot be used, or <c>null</c> when it can.</returns>
    internal static string? GetUnsupportedServerReason(int majorVersion, int engineEdition, int compatibilityLevel, string databaseName)
    {
        var isAzure = engineEdition is 5 or 8;
        if (!isAzure && majorVersion < 14)
            return $"SQL Server with major version {majorVersion} is not supported. Shoko Server needs SQL Server 2017 or newer. Upgrade the database server, then start Shoko Server again.";

        if (compatibilityLevel < 130)
            return $"The database's compatibility level is {compatibilityLevel}, and Shoko Server needs 130 or higher. Raise it with `ALTER DATABASE [{databaseName}] SET COMPATIBILITY_LEVEL = 140;`, then start Shoko Server again.";

        return null;
    }

    protected override void ConnectionWrapper(string connectionString, Action<SqlConnection> action)
    {
        using var conn = new SqlConnection(connectionString);
        conn.Open();
        action(conn);
    }

    /// <inheritdoc />
    public override void Vacuum(IProgress<decimal>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        // SQL Server reuses the pages deleted rows freed, and shrinking the
        // files would only fragment the indexes.
    }

    /// <inheritdoc />
    protected override IEnumerable<DatabaseCommand> SchemaCommands => _createTables.Concat(_patchCommands);

    public override void BackupDatabase(string fileName)
    {
        fileName = Path.GetFileName(fileName) + ".bak";
        //TODO We cannot write the backup anywhere, because
        //1) The server could be elsewhere,
        //2) The SqlServer running account should have read write access to our backup dir which is nono
        // So we backup in the default SQL SERVER BACKUP DIRECTORY.

        var settings = ISettingsProvider.Instance.GetSettings();
        var cmd = "BACKUP DATABASE[" + settings.Database.Schema + "] TO DISK = '" +
                  fileName.Replace("'", "''") + "'";


        using var tmpConn = new SqlConnection(GetConnectionString());
        tmpConn.Open();

        using var command = new SqlCommand(cmd, tmpConn);
        command.CommandTimeout = 0;
        command.ExecuteNonQuery();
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
            using var connection = new SqlConnection(GetTestConnectionString(settings));
            const string Sql = "select 1";
            var command = new SqlCommand(Sql, connection);
            connection.Open();
            command.ExecuteScalar();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public override string GetTestConnectionString()
        => GetTestConnectionString(ISettingsProvider.Instance.GetSettings().Database);

    private static string GetTestConnectionString(DatabaseSettings settings)
    {
        // we are assuming that if you have overridden the connection string, you know what you're doing, and have set up the database and perms
        if (!string.IsNullOrWhiteSpace(settings.OverrideConnectionString))
            return settings.OverrideConnectionString;
        return $"data source={settings.Hostname},{settings.Port};Initial Catalog=master;user id={settings.Username};password={settings.Password};persist security info=True;MultipleActiveResultSets=True;TrustServerCertificate=True";
    }

    public override string GetConnectionString()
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
            $"data source={settings.Hostname},{settings.Port};Initial Catalog={settings.Schema};user id={settings.Username};password={settings.Password};persist security info=True;MultipleActiveResultSets=True;TrustServerCertificate=True";
    }

    public override ISessionFactory CreateSessionFactory()
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        return Fluently.Configure()
            .Database(MsSqlConfiguration.MsSql2012.ConnectionString(GetConnectionString()).Driver<MicrosoftDataSqlClientDriver>())
            .Mappings(m => m.FluentMappings.AddFromAssemblyOf<SystemService>())
            .ExposeConfiguration(c => c.DataBaseIntegration(prop =>
            {
                if (DatabaseTelemetry.IsEnabled)
                    prop.Batcher<TracingBatcherFactory>();
                else
                    prop.Batcher<NonBatchingBatcherFactory>();
                prop.BatchSize = 0;
                prop.LogSqlInConsole = settings.Database.LogSqlInConsole;
            })
            .SetInterceptor(new NHibernateDependencyInjector(ISystemService.StaticServices)))
            .BuildSessionFactory();
    }

    public override bool DatabaseAlreadyExists()
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        var cmd = $"Select count(*) from sysdatabases where name = '{settings.Database.Schema}'";
        using var tmpConn = new SqlConnection(GetTestConnectionString());
        tmpConn.Open();
        var count = ExecuteScalar(tmpConn, cmd);

        // if the Versions already exists, it means we have done this already
        return count > 0;
    }

    public override void CreateDatabase()
    {
        if (DatabaseAlreadyExists()) return;

        var settings = ISettingsProvider.Instance.GetSettings();
        var cmd = $"CREATE DATABASE {settings.Database.Schema}";
        using var connection = new SqlConnection(GetTestConnectionString());
        var command = new SqlCommand(cmd, connection);
        connection.Open();
        command.CommandTimeout = int.MaxValue;
        command.ExecuteNonQuery();
    }

    public override bool HasVersionsTable()
    {
        const string Sql = "SELECT Count(1) FROM sys.tables WHERE name = 'Versions'";
        using var connection = new SqlConnection(GetConnectionString());
        var command = new SqlCommand(Sql, connection);
        connection.Open();
        var count = (int)(command.ExecuteScalar() ?? 0);
        return count > 0;
    }

    public override void CreateAndUpdateSchema()
    {
        ConnectionWrapper(GetConnectionString(), myConn =>
        {
            var create = ExecuteScalar(myConn, "SELECT count(*) FROM sys.objects WHERE name = 'Versions'") is 0;
            if (create)
            {
                SystemService.StartupMessage = "Database - Creating Initial Schema...";
                ExecuteWithException(myConn, _createVersionTable);
            }
            var updateVersionTable = ExecuteScalar(myConn, "SELECT count(*) FROM sys.columns WHERE object_id = OBJECT_ID('Versions') AND name = 'VersionRevision'") is 0;
            if (updateVersionTable)
            {
                ExecuteWithException(myConn, _updateVersionTable);
                AllVersions = RepoFactory.Versions.GetAllByType(Constants.DatabaseTypeKey);
            }

            PreFillVersions(_createTables.Union(_patchCommands));
            if (create)
                ExecuteWithException(myConn, _createTables);

            SystemService.StartupMessage = "Database - Applying Schema Patches...";

            ExecuteWithException(myConn, _patchCommands);
        });
    }

    #region Tables | Version Commands

    private readonly IReadOnlyList<DatabaseCommand> _createVersionTable =
    [
        new(  0,   1, "CREATE TABLE [Versions]( [VersionsID] [int] IDENTITY(1,1) NOT NULL, [VersionType] [varchar](100) NOT NULL, [VersionValue] [varchar](100) NOT NULL,  CONSTRAINT [PK_Versions] PRIMARY KEY CLUSTERED  ( [VersionsID] ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  0,   2, "CREATE UNIQUE INDEX UIX_Versions_VersionType ON Versions(VersionType)"),
    ];

    private readonly IReadOnlyList<DatabaseCommand> _updateVersionTable =
    [
        new(  0,   3, "ALTER TABLE Versions ADD VersionRevision varchar(100) NULL;"),
        new(  0,   4, "ALTER TABLE Versions ADD VersionCommand nvarchar(max) NULL;"),
        new(  0,   5, "ALTER TABLE Versions ADD VersionProgram varchar(100) NULL;"),
        new(  0,   6, "DROP INDEX UIX_Versions_VersionType ON Versions;"),
        new(  0,   7, "CREATE INDEX IX_Versions_VersionType ON Versions(VersionType,VersionValue,VersionRevision);"),
    ];

    #endregion

    #region Tables | Create Commands

    private readonly IReadOnlyList<DatabaseCommand> _createTables =
    [
        new(  1,   1,"CREATE TABLE AniDB_Anime( AniDB_AnimeID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, EpisodeCount int NOT NULL, AirDate varchar(10) NULL, EndDate varchar(10) NULL, URL varchar(max) NULL, Picname varchar(max) NULL, BeginYear int NOT NULL, EndYear int NOT NULL, AnimeType int NOT NULL, MainTitle nvarchar(500) NOT NULL, AllTitles nvarchar(1500) NOT NULL, AllCategories nvarchar(MAX) NOT NULL, AllTags nvarchar(MAX) NOT NULL, Description varchar(max) NOT NULL, EpisodeCountNormal int NOT NULL, EpisodeCountSpecial int NOT NULL, Rating int NOT NULL, VoteCount int NOT NULL, TempRating int NOT NULL, TempVoteCount int NOT NULL, AvgReviewRating int NOT NULL, ReviewCount int NOT NULL, DateTimeUpdated datetime NOT NULL, DateTimeDescUpdated datetime NOT NULL, ImageEnabled int NOT NULL, AwardList varchar(max) NOT NULL, Restricted int NOT NULL, AnimePlanetID int NULL, ANNID int NULL, AllCinemaID int NULL, AnimeNfo int NULL, [LatestEpisodeNumber] [int] NULL, CONSTRAINT [PK_AniDB_Anime] PRIMARY KEY CLUSTERED  ( [AniDB_AnimeID] ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,   2, "CREATE UNIQUE INDEX UIX_AniDB_Anime_AnimeID ON AniDB_Anime(AnimeID)"),
        new(  1,   3, "CREATE TABLE AniDB_Anime_Category ( AniDB_Anime_CategoryID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, CategoryID int NOT NULL, Weighting int NOT NULL, CONSTRAINT [PK_AniDB_Anime_Category] PRIMARY KEY CLUSTERED  ( AniDB_Anime_CategoryID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,   4, "CREATE INDEX IX_AniDB_Anime_Category_AnimeID on AniDB_Anime_Category(AnimeID)"),
        new(  1,   5, "CREATE UNIQUE INDEX UIX_AniDB_Anime_Category_AnimeID_CategoryID ON AniDB_Anime_Category(AnimeID, CategoryID)"),
        new(  1,   6, "CREATE TABLE AniDB_Anime_Character ( AniDB_Anime_CharacterID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, CharID int NOT NULL, CharType varchar(100) NOT NULL, EpisodeListRaw varchar(max) NULL, CONSTRAINT [PK_AniDB_Anime_Character] PRIMARY KEY CLUSTERED  ( AniDB_Anime_CharacterID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,   7, "CREATE INDEX IX_AniDB_Anime_Character_AnimeID on AniDB_Anime_Character(AnimeID)"), new(1, 8, "CREATE UNIQUE INDEX UIX_AniDB_Anime_Character_AnimeID_CharID ON AniDB_Anime_Character(AnimeID, CharID)"),
        new(  1,   9, "CREATE TABLE AniDB_Anime_Relation ( AniDB_Anime_RelationID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, RelatedAnimeID int NOT NULL, RelationType varchar(100) NOT NULL, CONSTRAINT [PK_AniDB_Anime_Relation] PRIMARY KEY CLUSTERED  ( AniDB_Anime_RelationID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  10, "CREATE INDEX IX_AniDB_Anime_Relation_AnimeID on AniDB_Anime_Relation(AnimeID)"),
        new(  1,  11, "CREATE UNIQUE INDEX UIX_AniDB_Anime_Relation_AnimeID_RelatedAnimeID ON AniDB_Anime_Relation(AnimeID, RelatedAnimeID)"),
        new(  1,  12, "CREATE TABLE AniDB_Anime_Review ( AniDB_Anime_ReviewID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, ReviewID int NOT NULL, CONSTRAINT [PK_AniDB_Anime_Review] PRIMARY KEY CLUSTERED  ( AniDB_Anime_ReviewID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  13, "CREATE INDEX IX_AniDB_Anime_Review_AnimeID on AniDB_Anime_Review(AnimeID)"),
        new(  1,  14, "CREATE UNIQUE INDEX UIX_AniDB_Anime_Review_AnimeID_ReviewID ON AniDB_Anime_Review(AnimeID, ReviewID)"),
        new(  1,  15, "CREATE TABLE AniDB_Anime_Similar ( AniDB_Anime_SimilarID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, SimilarAnimeID int NOT NULL, Approval int NOT NULL, Total int NOT NULL, CONSTRAINT [PK_AniDB_Anime_Similar] PRIMARY KEY CLUSTERED  ( AniDB_Anime_SimilarID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  16, "CREATE INDEX IX_AniDB_Anime_Similar_AnimeID on AniDB_Anime_Similar(AnimeID)"),
        new(  1,  17, "CREATE UNIQUE INDEX UIX_AniDB_Anime_Similar_AnimeID_SimilarAnimeID ON AniDB_Anime_Similar(AnimeID, SimilarAnimeID)"),
        new(  1,  18, "CREATE TABLE AniDB_Anime_Tag ( AniDB_Anime_TagID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, TagID int NOT NULL, Approval int NOT NULL, CONSTRAINT [PK_AniDB_Anime_Tag] PRIMARY KEY CLUSTERED  ( AniDB_Anime_TagID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  19, "CREATE INDEX IX_AniDB_Anime_Tag_AnimeID on AniDB_Anime_Tag(AnimeID)"),
        new(  1,  20, "CREATE UNIQUE INDEX UIX_AniDB_Anime_Tag_AnimeID_TagID ON AniDB_Anime_Tag(AnimeID, TagID)"),
        new(  1,  21, "CREATE TABLE [AniDB_Anime_Title]( AniDB_Anime_TitleID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, TitleType varchar(50) NOT NULL, Language nvarchar(50) NOT NULL, Title nvarchar(500) NOT NULL, CONSTRAINT [PK_AniDB_Anime_Title] PRIMARY KEY CLUSTERED  ( AniDB_Anime_TitleID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  22, "CREATE INDEX IX_AniDB_Anime_Title_AnimeID on AniDB_Anime_Title(AnimeID)"),
        new(  1,  23, "CREATE TABLE AniDB_Category ( AniDB_CategoryID int IDENTITY(1,1) NOT NULL, CategoryID int NOT NULL, ParentID int NOT NULL, IsHentai int NOT NULL, CategoryName varchar(50) NOT NULL, CategoryDescription varchar(max) NOT NULL, CONSTRAINT [PK_AniDB_Category] PRIMARY KEY CLUSTERED  ( AniDB_CategoryID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  24, "CREATE UNIQUE INDEX UIX_AniDB_Category_CategoryID ON AniDB_Category(CategoryID)"),
        new(  1,  25, "CREATE TABLE AniDB_Character ( AniDB_CharacterID int IDENTITY(1,1) NOT NULL, CharID int NOT NULL, CharName nvarchar(200) NOT NULL, PicName varchar(100) NOT NULL, CharKanjiName nvarchar(max) NOT NULL, CharDescription nvarchar(max) NOT NULL, CreatorListRaw varchar(max) NOT NULL, CONSTRAINT [PK_AniDB_Character] PRIMARY KEY CLUSTERED  ( AniDB_CharacterID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  26, "CREATE UNIQUE INDEX UIX_AniDB_Character_CharID ON AniDB_Character(CharID)"),
        new(  1,  27, "CREATE TABLE AniDB_Character_Seiyuu ( AniDB_Character_SeiyuuID int IDENTITY(1,1) NOT NULL, CharID int NOT NULL, SeiyuuID int NOT NULL CONSTRAINT [PK_AniDB_Character_Seiyuu] PRIMARY KEY CLUSTERED  ( AniDB_Character_SeiyuuID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  28, "CREATE INDEX IX_AniDB_Character_Seiyuu_CharID on AniDB_Character_Seiyuu(CharID)"),
        new(  1,  29, "CREATE INDEX IX_AniDB_Character_Seiyuu_SeiyuuID on AniDB_Character_Seiyuu(SeiyuuID)"),
        new(  1,  30, "CREATE UNIQUE INDEX UIX_AniDB_Character_Seiyuu_CharID_SeiyuuID ON AniDB_Character_Seiyuu(CharID, SeiyuuID)"),
        new(  1,  31, "CREATE TABLE AniDB_Seiyuu ( AniDB_SeiyuuID int IDENTITY(1,1) NOT NULL, SeiyuuID int NOT NULL, SeiyuuName nvarchar(200) NOT NULL, PicName varchar(100) NOT NULL, CONSTRAINT [PK_AniDB_Seiyuu] PRIMARY KEY CLUSTERED  ( AniDB_SeiyuuID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  32, "CREATE UNIQUE INDEX UIX_AniDB_Seiyuu_SeiyuuID ON AniDB_Seiyuu(SeiyuuID)"),
        new(  1,  33, "CREATE TABLE AniDB_Episode( AniDB_EpisodeID int IDENTITY(1,1) NOT NULL, EpisodeID int NOT NULL, AnimeID int NOT NULL, LengthSeconds int NOT NULL, Rating varchar(max) NOT NULL, Votes varchar(max) NOT NULL, EpisodeNumber int NOT NULL, EpisodeType int NOT NULL, RomajiName varchar(max) NOT NULL, EnglishName varchar(max) NOT NULL, AirDate int NOT NULL, DateTimeUpdated datetime NOT NULL, CONSTRAINT [PK_AniDB_Episode] PRIMARY KEY CLUSTERED  ( AniDB_EpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  34, "CREATE INDEX IX_AniDB_Episode_AnimeID on AniDB_Episode(AnimeID)"),
        new(  1,  35, "CREATE UNIQUE INDEX UIX_AniDB_Episode_EpisodeID ON AniDB_Episode(EpisodeID)"),
        new(  1,  36, "CREATE TABLE AniDB_File( AniDB_FileID int IDENTITY(1,1) NOT NULL, FileID int NOT NULL, Hash varchar(50) NOT NULL, AnimeID int NOT NULL, GroupID int NOT NULL, File_Source varchar(max) NOT NULL, File_AudioCodec varchar(max) NOT NULL, File_VideoCodec varchar(max) NOT NULL, File_VideoResolution varchar(max) NOT NULL, File_FileExtension varchar(max) NOT NULL, File_LengthSeconds int NOT NULL, File_Description varchar(max) NOT NULL, File_ReleaseDate int NOT NULL, Anime_GroupName nvarchar(max) NOT NULL, Anime_GroupNameShort nvarchar(max) NOT NULL, Episode_Rating int NOT NULL, Episode_Votes int NOT NULL, DateTimeUpdated datetime NOT NULL, IsWatched int NOT NULL, WatchedDate datetime NULL, CRC varchar(max) NOT NULL, MD5 varchar(max) NOT NULL, SHA1 varchar(max) NOT NULL, FileName nvarchar(max) NOT NULL, FileSize bigint NOT NULL, CONSTRAINT [PK_AniDB_File] PRIMARY KEY CLUSTERED  ( AniDB_FileID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  37, "CREATE UNIQUE INDEX UIX_AniDB_File_Hash on AniDB_File(Hash)"),
        new(  1,  38, "CREATE UNIQUE INDEX UIX_AniDB_File_FileID ON AniDB_File(FileID)"),
        new(  1,  39, "CREATE TABLE AniDB_GroupStatus ( AniDB_GroupStatusID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, GroupID int NOT NULL, GroupName nvarchar(200) NOT NULL, CompletionState int NOT NULL, LastEpisodeNumber int NOT NULL, Rating int NOT NULL, Votes int NOT NULL, EpisodeRange nvarchar(200) NOT NULL, CONSTRAINT [PK_AniDB_GroupStatus] PRIMARY KEY CLUSTERED  ( AniDB_GroupStatusID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  40, "CREATE INDEX IX_AniDB_GroupStatus_AnimeID on AniDB_GroupStatus(AnimeID)"),
        new(  1,  41, "CREATE UNIQUE INDEX UIX_AniDB_GroupStatus_AnimeID_GroupID ON AniDB_GroupStatus(AnimeID, GroupID)"),
        new(  1,  42, "CREATE TABLE AniDB_ReleaseGroup ( AniDB_ReleaseGroupID int IDENTITY(1,1) NOT NULL, GroupID int NOT NULL, Rating int NOT NULL, Votes int NOT NULL, AnimeCount int NOT NULL, FileCount int NOT NULL, GroupName nvarchar(MAX) NOT NULL, GroupNameShort nvarchar(200) NOT NULL, IRCChannel nvarchar(200) NOT NULL, IRCServer nvarchar(200) NOT NULL, URL nvarchar(200) NOT NULL, Picname nvarchar(200) NOT NULL, CONSTRAINT [PK_AniDB_ReleaseGroup] PRIMARY KEY CLUSTERED  ( AniDB_ReleaseGroupID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  43, "CREATE UNIQUE INDEX UIX_AniDB_ReleaseGroup_GroupID ON AniDB_ReleaseGroup(GroupID)"),
        new(  1,  44, "CREATE TABLE AniDB_Review ( AniDB_ReviewID int IDENTITY(1,1) NOT NULL, ReviewID int NOT NULL, AuthorID int NOT NULL, RatingAnimation int NOT NULL, RatingSound int NOT NULL, RatingStory int NOT NULL, RatingCharacter int NOT NULL, RatingValue int NOT NULL, RatingEnjoyment int NOT NULL, ReviewText nvarchar(MAX) NOT NULL, CONSTRAINT [PK_AniDB_Review] PRIMARY KEY CLUSTERED  ( AniDB_ReviewID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  45, "CREATE UNIQUE INDEX UIX_AniDB_Review_ReviewID ON AniDB_Review(ReviewID)"),
        new(  1,  46, "CREATE TABLE AniDB_Tag ( AniDB_TagID int IDENTITY(1,1) NOT NULL, TagID int NOT NULL, Spoiler int NOT NULL, LocalSpoiler int NOT NULL, GlobalSpoiler int NOT NULL, TagName nvarchar(150) NOT NULL, TagCount int NOT NULL, TagDescription nvarchar(max) NOT NULL, CONSTRAINT [PK_AniDB_Tag] PRIMARY KEY CLUSTERED  ( AniDB_TagID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  47, "CREATE UNIQUE INDEX UIX_AniDB_Tag_TagID ON AniDB_Tag(TagID)"),
        new(  1,  48, "CREATE TABLE AnimeEpisode( AnimeEpisodeID int IDENTITY(1,1) NOT NULL, AnimeSeriesID int NOT NULL, AniDB_EpisodeID int NOT NULL, DateTimeUpdated datetime NOT NULL, DateTimeCreated datetime NOT NULL, CONSTRAINT [PK_AnimeEpisode] PRIMARY KEY CLUSTERED  ( AnimeEpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new(  1,  49, "CREATE UNIQUE INDEX UIX_AnimeEpisode_AniDB_EpisodeID ON AnimeEpisode(AniDB_EpisodeID)"),
        new(  1,  50, "CREATE INDEX IX_AnimeEpisode_AnimeSeriesID on AnimeEpisode(AnimeSeriesID)"),
        new(  1,  51, "CREATE TABLE AnimeGroup( AnimeGroupID int IDENTITY(1,1) NOT NULL, AnimeGroupParentID int NULL, GroupName nvarchar(max) NOT NULL, Description nvarchar(max) NULL, IsManuallyNamed int NOT NULL, DateTimeUpdated datetime NOT NULL, DateTimeCreated datetime NOT NULL, SortName varchar(max) NOT NULL, MissingEpisodeCount int NOT NULL, MissingEpisodeCountGroups int NOT NULL, OverrideDescription int NOT NULL, EpisodeAddedDate datetime NULL, CONSTRAINT [PK_AnimeGroup] PRIMARY KEY CLUSTERED  ( [AnimeGroupID] ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  52, "CREATE TABLE AnimeSeries ( AnimeSeriesID int IDENTITY(1,1) NOT NULL, AnimeGroupID int NOT NULL, AniDB_ID int NOT NULL, DateTimeUpdated datetime NOT NULL, DateTimeCreated datetime NOT NULL, DefaultAudioLanguage varchar(max) NULL, DefaultSubtitleLanguage varchar(max) NULL, MissingEpisodeCount int NOT NULL, MissingEpisodeCountGroups int NOT NULL, LatestLocalEpisodeNumber int NOT NULL, EpisodeAddedDate datetime NULL, CONSTRAINT [PK_AnimeSeries] PRIMARY KEY CLUSTERED  ( AnimeSeriesID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  53, "CREATE UNIQUE INDEX UIX_AnimeSeries_AniDB_ID ON AnimeSeries(AniDB_ID)"),
        new(  1,  54, "CREATE TABLE CommandRequest( CommandRequestID int IDENTITY(1,1) NOT NULL, Priority int NOT NULL, CommandType int NOT NULL, CommandID nvarchar(max) NOT NULL, CommandDetails nvarchar(max) NOT NULL, DateTimeUpdated datetime NOT NULL, CONSTRAINT [PK_CommandRequest] PRIMARY KEY CLUSTERED  ( CommandRequestID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  55, "CREATE TABLE CrossRef_AniDB_Other( CrossRef_AniDB_OtherID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, CrossRefID nvarchar(500) NOT NULL, CrossRefSource int NOT NULL, CrossRefType int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_Other] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_OtherID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  56, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Other ON CrossRef_AniDB_Other(AnimeID, CrossRefID, CrossRefSource, CrossRefType)"),
        new(  1,  57, "CREATE TABLE CrossRef_AniDB_TvDB( CrossRef_AniDB_TvDBID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, TvDBID int NOT NULL, TvDBSeasonNumber int NOT NULL, CrossRefSource int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_TvDB] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_TvDBID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  58, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TvDB ON CrossRef_AniDB_TvDB(AnimeID, TvDBID, TvDBSeasonNumber, CrossRefSource)"),
        new(  1,  59, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TvDB_AnimeID ON CrossRef_AniDB_TvDB(AnimeID)"),
        new(  1,  60, "CREATE TABLE CrossRef_File_Episode( CrossRef_File_EpisodeID int IDENTITY(1,1) NOT NULL, Hash varchar(50) NULL, FileName nvarchar(500) NOT NULL, FileSize bigint NOT NULL, CrossRefSource int NOT NULL, AnimeID int NOT NULL, EpisodeID int NOT NULL, Percentage int NOT NULL, EpisodeOrder int NOT NULL, CONSTRAINT [PK_CrossRef_File_Episode] PRIMARY KEY CLUSTERED ( CrossRef_File_EpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  61, "CREATE UNIQUE INDEX UIX_CrossRef_File_Episode_Hash_EpisodeID ON CrossRef_File_Episode(Hash, EpisodeID)"),
        new(  1,  62, "CREATE TABLE CrossRef_Languages_AniDB_File( CrossRef_Languages_AniDB_FileID int IDENTITY(1,1) NOT NULL, FileID int NOT NULL, LanguageID int NOT NULL, CONSTRAINT [PK_CrossRef_Languages_AniDB_File] PRIMARY KEY CLUSTERED  ( CrossRef_Languages_AniDB_FileID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  63, "CREATE TABLE CrossRef_Subtitles_AniDB_File( CrossRef_Subtitles_AniDB_FileID int IDENTITY(1,1) NOT NULL, FileID int NOT NULL, LanguageID int NOT NULL, CONSTRAINT [PK_CrossRef_Subtitles_AniDB_File] PRIMARY KEY CLUSTERED  ( CrossRef_Subtitles_AniDB_FileID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  64, "CREATE TABLE FileNameHash ( FileNameHashID int IDENTITY(1,1) NOT NULL, FileName nvarchar(500) NOT NULL, FileSize bigint NOT NULL, Hash varchar(50) NOT NULL, DateTimeUpdated datetime NOT NULL, CONSTRAINT [PK_FileNameHash] PRIMARY KEY CLUSTERED  ( FileNameHashID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  65, "CREATE UNIQUE INDEX UIX_FileNameHash ON FileNameHash(FileName, FileSize, Hash)"),
        new(  1,  66, "CREATE TABLE Language( LanguageID int IDENTITY(1,1) NOT NULL, LanguageName varchar(100) NOT NULL, CONSTRAINT [PK_Language] PRIMARY KEY CLUSTERED  ( LanguageID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  67, "CREATE UNIQUE INDEX UIX_Language_LanguageName ON Language(LanguageName)"),
        new(  1,  68, "CREATE TABLE ImportFolder( ImportFolderID int IDENTITY(1,1) NOT NULL, ImportFolderType int NOT NULL, ImportFolderName nvarchar(max) NOT NULL, ImportFolderLocation nvarchar(max) NOT NULL, IsDropSource int NOT NULL, IsDropDestination int NOT NULL, CONSTRAINT [PK_ImportFolder] PRIMARY KEY CLUSTERED  ( ImportFolderID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  69, "CREATE TABLE ScheduledUpdate( ScheduledUpdateID int IDENTITY(1,1) NOT NULL, UpdateType int NOT NULL, LastUpdate datetime NOT NULL, UpdateDetails nvarchar(max) NOT NULL, CONSTRAINT [PK_ScheduledUpdate] PRIMARY KEY CLUSTERED  ( ScheduledUpdateID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  70, "CREATE UNIQUE INDEX UIX_ScheduledUpdate_UpdateType ON ScheduledUpdate(UpdateType)"),
        new(  1,  71, "CREATE TABLE VideoInfo ( VideoInfoID int IDENTITY(1,1) NOT NULL, Hash varchar(50) NOT NULL, FileSize bigint NOT NULL, FileName nvarchar(max) NOT NULL, DateTimeUpdated datetime NOT NULL, VideoCodec varchar(max) NOT NULL, VideoBitrate varchar(max) NOT NULL, VideoFrameRate varchar(max) NOT NULL, VideoResolution varchar(max) NOT NULL, AudioCodec varchar(max) NOT NULL, AudioBitrate varchar(max) NOT NULL, Duration bigint NOT NULL, CONSTRAINT [PK_VideoInfo] PRIMARY KEY CLUSTERED  ( VideoInfoID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  72, "CREATE UNIQUE INDEX UIX_VideoInfo_Hash on VideoInfo(Hash)"),
        new(  1,  73, "CREATE TABLE VideoLocal( VideoLocalID int IDENTITY(1,1) NOT NULL, FilePath nvarchar(max) NOT NULL, ImportFolderID int NOT NULL, Hash varchar(50) NOT NULL, CRC32 varchar(50) NULL, MD5 varchar(50) NULL, SHA1 varchar(50) NULL, HashSource int NOT NULL, FileSize bigint NOT NULL, IsIgnored int NOT NULL, DateTimeUpdated datetime NOT NULL, CONSTRAINT [PK_VideoLocal] PRIMARY KEY CLUSTERED  ( VideoLocalID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  74, "CREATE UNIQUE INDEX UIX_VideoLocal_Hash on VideoLocal(Hash)"),
        new(  1,  75, "CREATE TABLE DuplicateFile( DuplicateFileID int IDENTITY(1,1) NOT NULL, FilePathFile1 nvarchar(max) NOT NULL, FilePathFile2 nvarchar(max) NOT NULL, ImportFolderIDFile1 int NOT NULL, ImportFolderIDFile2 int NOT NULL, Hash varchar(50) NOT NULL, DateTimeUpdated datetime NOT NULL, CONSTRAINT [PK_DuplicateFile] PRIMARY KEY CLUSTERED  ( DuplicateFileID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  76, "CREATE TABLE GroupFilter( GroupFilterID int IDENTITY(1,1) NOT NULL, GroupFilterName nvarchar(max) NOT NULL, ApplyToSeries int NOT NULL, BaseCondition int NOT NULL, SortingCriteria nvarchar(max), CONSTRAINT [PK_GroupFilter] PRIMARY KEY CLUSTERED  ( GroupFilterID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  77, "CREATE TABLE GroupFilterCondition( GroupFilterConditionID int IDENTITY(1,1) NOT NULL, GroupFilterID int NOT NULL, ConditionType int NOT NULL, ConditionOperator int NOT NULL, ConditionParameter nvarchar(max) NOT NULL, CONSTRAINT [PK_GroupFilterCondition] PRIMARY KEY CLUSTERED  ( GroupFilterConditionID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  78, "CREATE TABLE AniDB_Vote ( AniDB_VoteID int IDENTITY(1,1) NOT NULL, EntityID int NOT NULL, VoteValue int NOT NULL, VoteType int NOT NULL, CONSTRAINT [PK_AniDB_Vote] PRIMARY KEY CLUSTERED  ( AniDB_VoteID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  79, "CREATE TABLE TvDB_ImageFanart( TvDB_ImageFanartID int IDENTITY(1,1) NOT NULL, Id int NOT NULL, SeriesID int NOT NULL, BannerPath nvarchar(MAX),  BannerType nvarchar(MAX),  BannerType2 nvarchar(MAX),  Colors nvarchar(MAX),  Language nvarchar(MAX),  ThumbnailPath nvarchar(MAX),  VignettePath nvarchar(MAX),  Enabled int NOT NULL, Chosen int NOT NULL, CONSTRAINT PK_TvDB_ImageFanart PRIMARY KEY CLUSTERED  ( TvDB_ImageFanartID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  80, "CREATE UNIQUE INDEX UIX_TvDB_ImageFanart_Id ON TvDB_ImageFanart(Id)"),
        new(  1,  81, "CREATE TABLE TvDB_ImageWideBanner( TvDB_ImageWideBannerID int IDENTITY(1,1) NOT NULL, Id int NOT NULL, SeriesID int NOT NULL, BannerPath nvarchar(MAX),  BannerType nvarchar(MAX),  BannerType2 nvarchar(MAX),  Language nvarchar(MAX),  Enabled int NOT NULL, SeasonNumber int, CONSTRAINT PK_TvDB_ImageWideBanner PRIMARY KEY CLUSTERED  ( TvDB_ImageWideBannerID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  82, "CREATE UNIQUE INDEX UIX_TvDB_ImageWideBanner_Id ON TvDB_ImageWideBanner(Id)"),
        new(  1,  83, "CREATE TABLE TvDB_ImagePoster( TvDB_ImagePosterID int IDENTITY(1,1) NOT NULL, Id int NOT NULL, SeriesID int NOT NULL, BannerPath nvarchar(MAX),  BannerType nvarchar(MAX),  BannerType2 nvarchar(MAX),  Language nvarchar(MAX),  Enabled int NOT NULL, SeasonNumber int, CONSTRAINT PK_TvDB_ImagePoster PRIMARY KEY CLUSTERED  ( TvDB_ImagePosterID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  84, "CREATE UNIQUE INDEX UIX_TvDB_ImagePoster_Id ON TvDB_ImagePoster(Id)"),
        new(  1,  85, "CREATE TABLE TvDB_Episode( TvDB_EpisodeID int IDENTITY(1,1) NOT NULL, Id int NOT NULL, SeriesID int NOT NULL, SeasonID int NOT NULL, SeasonNumber int NOT NULL, EpisodeNumber int NOT NULL, EpisodeName nvarchar(MAX), Overview nvarchar(MAX), Filename nvarchar(MAX), EpImgFlag int NOT NULL, FirstAired nvarchar(MAX), AbsoluteNumber int, AirsAfterSeason int, AirsBeforeEpisode int, AirsBeforeSeason int, CONSTRAINT PK_TvDB_Episode PRIMARY KEY CLUSTERED  ( TvDB_EpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  86, "CREATE UNIQUE INDEX UIX_TvDB_Episode_Id ON TvDB_Episode(Id)"),
        new(  1,  87, "CREATE TABLE TvDB_Series( TvDB_SeriesID int IDENTITY(1,1) NOT NULL, SeriesID int NOT NULL, Overview nvarchar(MAX), SeriesName nvarchar(MAX), Status varchar(100), Banner varchar(100), Fanart varchar(100), Poster varchar(100), Lastupdated varchar(100), CONSTRAINT PK_TvDB_Series PRIMARY KEY CLUSTERED  ( TvDB_SeriesID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  88, "CREATE UNIQUE INDEX UIX_TvDB_Series_Id ON TvDB_Series(SeriesID)"),
        new(  1,  89, "CREATE TABLE AniDB_Anime_DefaultImage ( AniDB_Anime_DefaultImageID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, ImageParentID int NOT NULL, ImageParentType int NOT NULL, ImageType int NOT NULL, CONSTRAINT [PK_AniDB_Anime_DefaultImage] PRIMARY KEY CLUSTERED  ( [AniDB_Anime_DefaultImageID] ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  90, "CREATE UNIQUE INDEX UIX_AniDB_Anime_DefaultImage_ImageType ON AniDB_Anime_DefaultImage(AnimeID, ImageType)"),
        new(  1,  91, "CREATE TABLE MovieDB_Movie( MovieDB_MovieID int IDENTITY(1,1) NOT NULL, MovieId int NOT NULL, MovieName nvarchar(MAX), OriginalName nvarchar(MAX), Overview nvarchar(MAX), CONSTRAINT PK_MovieDB_Movie PRIMARY KEY CLUSTERED  ( MovieDB_MovieID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  92, "CREATE UNIQUE INDEX UIX_MovieDB_Movie_Id ON MovieDB_Movie(MovieId)"),
        new(  1,  93, "CREATE TABLE MovieDB_Poster( MovieDB_PosterID int IDENTITY(1,1) NOT NULL, ImageID varchar(100), MovieId int NOT NULL, ImageType varchar(100), ImageSize varchar(100),  URL nvarchar(MAX),  ImageWidth int NOT NULL,  ImageHeight int NOT NULL,  Enabled int NOT NULL, CONSTRAINT PK_MovieDB_Poster PRIMARY KEY CLUSTERED  ( MovieDB_PosterID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  94, "CREATE TABLE MovieDB_Fanart( MovieDB_FanartID int IDENTITY(1,1) NOT NULL, ImageID varchar(100), MovieId int NOT NULL, ImageType varchar(100), ImageSize varchar(100),  URL nvarchar(MAX),  ImageWidth int NOT NULL,  ImageHeight int NOT NULL,  Enabled int NOT NULL, CONSTRAINT PK_MovieDB_Fanart PRIMARY KEY CLUSTERED  ( MovieDB_FanartID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  95, "CREATE TABLE JMMUser( JMMUserID int IDENTITY(1,1) NOT NULL, Username nvarchar(100), Password nvarchar(100), IsAdmin int NOT NULL, IsAniDBUser int NOT NULL, IsTraktUser int NOT NULL, HideCategories nvarchar(MAX), CONSTRAINT PK_JMMUser PRIMARY KEY CLUSTERED  ( JMMUserID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  96, "CREATE TABLE Trakt_Episode( Trakt_EpisodeID int IDENTITY(1,1) NOT NULL, Trakt_ShowID int NOT NULL, Season int NOT NULL, EpisodeNumber int NOT NULL, Title nvarchar(MAX), URL nvarchar(500), Overview nvarchar(MAX), EpisodeImage nvarchar(500), CONSTRAINT PK_Trakt_Episode PRIMARY KEY CLUSTERED  ( Trakt_EpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  97, "CREATE TABLE Trakt_ImagePoster( Trakt_ImagePosterID int IDENTITY(1,1) NOT NULL, Trakt_ShowID int NOT NULL, Season int NOT NULL, ImageURL nvarchar(500), Enabled int NOT NULL, CONSTRAINT PK_Trakt_ImagePoster PRIMARY KEY CLUSTERED  ( Trakt_ImagePosterID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  98, "CREATE TABLE Trakt_ImageFanart( Trakt_ImageFanartID int IDENTITY(1,1) NOT NULL, Trakt_ShowID int NOT NULL, Season int NOT NULL, ImageURL nvarchar(500), Enabled int NOT NULL, CONSTRAINT PK_Trakt_ImageFanart PRIMARY KEY CLUSTERED  ( Trakt_ImageFanartID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1,  99, "CREATE TABLE Trakt_Show( Trakt_ShowID int IDENTITY(1,1) NOT NULL, TraktID nvarchar(500), Title nvarchar(MAX), Year nvarchar(500), URL nvarchar(500), Overview nvarchar(MAX), TvDB_ID int NULL, CONSTRAINT PK_Trakt_Show PRIMARY KEY CLUSTERED  ( Trakt_ShowID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1, 100, "CREATE TABLE Trakt_Season( Trakt_SeasonID int IDENTITY(1,1) NOT NULL, Trakt_ShowID int NOT NULL, Season int NOT NULL, URL nvarchar(500), CONSTRAINT PK_Trakt_Season PRIMARY KEY CLUSTERED  ( Trakt_SeasonID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1, 101, "CREATE TABLE CrossRef_AniDB_Trakt( CrossRef_AniDB_TraktID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, TraktID nvarchar(500), TraktSeasonNumber int NOT NULL, CrossRefSource int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_Trakt] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_TraktID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1, 102, "CREATE TABLE AnimeEpisode_User( AnimeEpisode_UserID int IDENTITY(1,1) NOT NULL, JMMUserID int NOT NULL, AnimeEpisodeID int NOT NULL, AnimeSeriesID int NOT NULL,  WatchedDate datetime NULL, PlayedCount int NOT NULL, WatchedCount int NOT NULL, StoppedCount int NOT NULL, CONSTRAINT [PK_AnimeEpisode_User] PRIMARY KEY CLUSTERED  ( AnimeEpisode_UserID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new(  1, 103, "CREATE UNIQUE INDEX UIX_AnimeEpisode_User_User_EpisodeID ON AnimeEpisode_User(JMMUserID, AnimeEpisodeID)"),
        new(  1, 104, "CREATE INDEX IX_AnimeEpisode_User_User_AnimeSeriesID on AnimeEpisode_User(JMMUserID, AnimeSeriesID)"),
        new(  1, 105, "CREATE TABLE AnimeSeries_User( AnimeSeries_UserID int IDENTITY(1,1) NOT NULL, JMMUserID int NOT NULL, AnimeSeriesID int NOT NULL, UnwatchedEpisodeCount int NOT NULL, WatchedEpisodeCount int NOT NULL, WatchedDate datetime NULL, PlayedCount int NOT NULL, WatchedCount int NOT NULL, StoppedCount int NOT NULL, CONSTRAINT [PK_AnimeSeries_User] PRIMARY KEY CLUSTERED  ( AnimeSeries_UserID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new(  1, 106, "CREATE UNIQUE INDEX UIX_AnimeSeries_User_User_SeriesID ON AnimeSeries_User(JMMUserID, AnimeSeriesID)"),
        new(  1, 107, "CREATE TABLE AnimeGroup_User( AnimeGroup_UserID int IDENTITY(1,1) NOT NULL, JMMUserID int NOT NULL, AnimeGroupID int NOT NULL, IsFave int NOT NULL, UnwatchedEpisodeCount int NOT NULL, WatchedEpisodeCount int NOT NULL, WatchedDate datetime NULL, PlayedCount int NOT NULL, WatchedCount int NOT NULL, StoppedCount int NOT NULL, CONSTRAINT [PK_AnimeGroup_User] PRIMARY KEY CLUSTERED  ( AnimeGroup_UserID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new(  1, 108, "CREATE UNIQUE INDEX UIX_AnimeGroup_User_User_GroupID ON AnimeGroup_User(JMMUserID, AnimeGroupID)"),
        new(  1, 109, "CREATE TABLE VideoLocal_User( VideoLocal_UserID int IDENTITY(1,1) NOT NULL, JMMUserID int NOT NULL, VideoLocalID int NOT NULL, WatchedDate datetime NOT NULL, CONSTRAINT [PK_VideoLocal_User] PRIMARY KEY CLUSTERED  ( VideoLocal_UserID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new(  1, 110, "CREATE UNIQUE INDEX UIX_VideoLocal_User_User_VideoLocalID ON VideoLocal_User(JMMUserID, VideoLocalID)"),
    ];

    #endregion

    #region  Tables | Patch Commands

    private readonly IReadOnlyList<DatabaseCommand> _patchCommands =
    [
        new(  2,  1, "CREATE TABLE IgnoreAnime( IgnoreAnimeID int IDENTITY(1,1) NOT NULL, JMMUserID int NOT NULL, AnimeID int NOT NULL, IgnoreType int NOT NULL, CONSTRAINT [PK_IgnoreAnime] PRIMARY KEY CLUSTERED  ( IgnoreAnimeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new(  2,  2, "CREATE UNIQUE INDEX UIX_IgnoreAnime_User_AnimeID ON IgnoreAnime(JMMUserID, AnimeID, IgnoreType)"),
        new(  3,  1, "CREATE TABLE Trakt_Friend( Trakt_FriendID int IDENTITY(1,1) NOT NULL, Username nvarchar(100) NOT NULL, FullName nvarchar(100) NULL, Gender nvarchar(100) NULL, Age nvarchar(100) NULL, Location nvarchar(100) NULL, About nvarchar(MAX) NULL, Joined int NOT NULL, Avatar nvarchar(MAX) NULL, Url nvarchar(MAX) NULL, LastAvatarUpdate datetime NOT NULL, CONSTRAINT [PK_Trakt_Friend] PRIMARY KEY CLUSTERED  ( Trakt_FriendID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new(  3,  2, "CREATE UNIQUE INDEX UIX_Trakt_Friend_Username ON Trakt_Friend(Username)"),
        new(  4,  1, "ALTER TABLE AnimeGroup ADD DefaultAnimeSeriesID int NULL"),
        new(  5,  1, "ALTER TABLE JMMUser ADD CanEditServerSettings int NULL"),
        new(  6,  1, "ALTER TABLE VideoInfo ADD VideoBitDepth varchar(max) NULL"),
        new(  7,  1),
        new(  7,  2),
        new(  7,  3, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TvDB_Season ON CrossRef_AniDB_TvDB(TvDBID, TvDBSeasonNumber)"),
        new(  7,  4, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Trakt_Season ON CrossRef_AniDB_Trakt(TraktID, TraktSeasonNumber)"),
        new(  7,  5, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Trakt_Anime ON CrossRef_AniDB_Trakt(AnimeID)"),
        new(  8,  1, "ALTER TABLE JMMUser ALTER COLUMN Password NVARCHAR(150) NULL"),
        new(  9,  1, "ALTER TABLE ImportFolder ADD IsWatched int NULL"),
        new(  9,  2, "UPDATE ImportFolder SET IsWatched = 1"),
        new(  9,  3, "ALTER TABLE ImportFolder ALTER COLUMN IsWatched int NOT NULL"),
        new( 10,  1, "CREATE TABLE CrossRef_AniDB_MAL( CrossRef_AniDB_MALID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, MALID int NOT NULL, MALTitle nvarchar(500), CrossRefSource int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_MAL] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_MALID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 10,  2, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_MAL_AnimeID ON CrossRef_AniDB_MAL(AnimeID)"),
        new( 10,  3, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_MAL_MALID ON CrossRef_AniDB_MAL(MALID)"),
        new( 11,  1, "DROP INDEX [UIX_CrossRef_AniDB_MAL_AnimeID] ON [dbo].[CrossRef_AniDB_MAL] WITH ( ONLINE = OFF )"),
        new( 11,  2, "DROP INDEX [UIX_CrossRef_AniDB_MAL_MALID] ON [dbo].[CrossRef_AniDB_MAL] WITH ( ONLINE = OFF )"),
        new( 11,  3, "DROP TABLE [dbo].[CrossRef_AniDB_MAL]"),
        new( 11,  4, "CREATE TABLE CrossRef_AniDB_MAL( CrossRef_AniDB_MALID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, MALID int NOT NULL, MALTitle nvarchar(500), StartEpisodeType int NOT NULL, StartEpisodeNumber int NOT NULL, CrossRefSource int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_MAL] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_MALID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 11,  5, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_MAL_MALID ON CrossRef_AniDB_MAL(MALID)"),
        new( 11,  6, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_MAL_Anime ON CrossRef_AniDB_MAL(AnimeID, StartEpisodeType, StartEpisodeNumber)"),
        new( 12,  1, "CREATE TABLE Playlist( PlaylistID int IDENTITY(1,1) NOT NULL, PlaylistName nvarchar(MAX) NULL, PlaylistItems varchar(MAX) NULL, DefaultPlayOrder int NOT NULL, PlayWatched int NOT NULL, PlayUnwatched int NOT NULL, CONSTRAINT [PK_Playlist] PRIMARY KEY CLUSTERED ( PlaylistID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 13,  1, "ALTER TABLE AnimeSeries ADD SeriesNameOverride nvarchar(500) NULL"),
        new( 14,  1, "CREATE TABLE BookmarkedAnime( BookmarkedAnimeID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, Priority int NOT NULL, Notes nvarchar(MAX) NULL, Downloading int NOT NULL, CONSTRAINT [PK_BookmarkedAnime] PRIMARY KEY CLUSTERED ( BookmarkedAnimeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 14,  2, "CREATE UNIQUE INDEX UIX_BookmarkedAnime_AnimeID ON BookmarkedAnime(BookmarkedAnimeID)"),
        new( 15,  1, "ALTER TABLE VideoLocal ADD DateTimeCreated datetime NULL"),
        new( 15,  2, "UPDATE VideoLocal SET DateTimeCreated = DateTimeUpdated"),
        new( 15,  3, "ALTER TABLE VideoLocal ALTER COLUMN DateTimeCreated datetime NOT NULL"),
        new( 16,  1, "CREATE TABLE CrossRef_AniDB_TvDB_Episode( CrossRef_AniDB_TvDB_EpisodeID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, AniDBEpisodeID int NOT NULL, TvDBEpisodeID int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_TvDB_Episode] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_TvDB_EpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 16,  2, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TvDB_Episode_AniDBEpisodeID ON CrossRef_AniDB_TvDB_Episode(AniDBEpisodeID)"),
        new( 17,  1, "CREATE TABLE AniDB_MylistStats( AniDB_MylistStatsID int IDENTITY(1,1) NOT NULL, Animes int NOT NULL, Episodes int NOT NULL, Files int NOT NULL, SizeOfFiles bigint NOT NULL, AddedAnimes int NOT NULL, AddedEpisodes int NOT NULL, AddedFiles int NOT NULL, AddedGroups int NOT NULL, LeechPct int NOT NULL, GloryPct int NOT NULL, ViewedPct int NOT NULL, MylistPct int NOT NULL, ViewedMylistPct int NOT NULL, EpisodesViewed int NOT NULL, Votes int NOT NULL, Reviews int NOT NULL, ViewiedLength int NOT NULL, CONSTRAINT [PK_AniDB_MylistStats] PRIMARY KEY CLUSTERED ( AniDB_MylistStatsID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 18,  1, "CREATE TABLE FileFfdshowPreset( FileFfdshowPresetID int IDENTITY(1,1) NOT NULL, Hash varchar(50) NOT NULL, FileSize bigint NOT NULL, Preset nvarchar(MAX) NULL, CONSTRAINT [PK_FileFfdshowPreset] PRIMARY KEY CLUSTERED ( FileFfdshowPresetID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 18,  2, "CREATE UNIQUE INDEX UIX_FileFfdshowPreset_Hash ON FileFfdshowPreset(Hash, FileSize)"),
        new( 19,  1, "ALTER TABLE AniDB_Anime ADD DisableExternalLinksFlag int NULL"),
        new( 19,  2, "UPDATE AniDB_Anime SET DisableExternalLinksFlag = 0"),
        new( 19,  3, "ALTER TABLE AniDB_Anime ALTER COLUMN DisableExternalLinksFlag int NOT NULL"),
        new( 20,  1, "ALTER TABLE AniDB_File ADD FileVersion int NULL"),
        new( 20,  2, "UPDATE AniDB_File SET FileVersion = 1"),
        new( 20,  3, "ALTER TABLE AniDB_File ALTER COLUMN FileVersion int NOT NULL"),
        new( 21,  1, "CREATE TABLE RenameScript( RenameScriptID int IDENTITY(1,1) NOT NULL, ScriptName nvarchar(MAX) NULL, Script nvarchar(MAX) NULL, IsEnabledOnImport int NOT NULL, CONSTRAINT [PK_RenameScript] PRIMARY KEY CLUSTERED ( RenameScriptID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 22,  1, "ALTER TABLE AniDB_File ADD IsCensored int NULL"),
        new( 22,  2, "ALTER TABLE AniDB_File ADD IsDeprecated int NULL"),
        new( 22,  3, "ALTER TABLE AniDB_File ADD InternalVersion int NULL"),
        new( 22,  4, "UPDATE AniDB_File SET IsCensored = 0"),
        new( 22,  5, "UPDATE AniDB_File SET IsDeprecated = 0"),
        new( 22,  6, "UPDATE AniDB_File SET InternalVersion = 1"),
        new( 22,  7, "ALTER TABLE AniDB_File ALTER COLUMN IsCensored int NOT NULL"),
        new( 22,  8, "ALTER TABLE AniDB_File ALTER COLUMN IsDeprecated int NOT NULL"),
        new( 22,  9, "ALTER TABLE AniDB_File ALTER COLUMN InternalVersion int NOT NULL"),
        new( 23,  1, "ALTER TABLE VideoLocal ADD IsVariation int NULL"),
        new( 23,  2, "UPDATE VideoLocal SET IsVariation = 0"),
        new( 23,  3, "ALTER TABLE VideoLocal ALTER COLUMN IsVariation int NOT NULL"),
        new( 24,  1, "CREATE TABLE AniDB_Recommendation ( AniDB_RecommendationID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, UserID int NOT NULL, RecommendationType int NOT NULL, RecommendationText nvarchar(MAX), CONSTRAINT [PK_AniDB_Recommendation] PRIMARY KEY CLUSTERED ( AniDB_RecommendationID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 24,  2, "CREATE UNIQUE INDEX UIX_AniDB_Recommendation ON AniDB_Recommendation(AnimeID, UserID)"),
        new( 25,  1, "UPDATE CrossRef_File_Episode SET CrossRefSource=1 WHERE Hash IN (Select Hash from AniDB_File) AND CrossRefSource=2"),
        new( 26,  1, "CREATE TABLE LogMessage ( LogMessageID int IDENTITY(1,1) NOT NULL, LogType nvarchar(MAX) NOT NULL, LogContent nvarchar(MAX) NOT NULL, LogDate datetime NOT NULL, CONSTRAINT [PK_LogMessage] PRIMARY KEY CLUSTERED ( LogMessageID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 27,  1, "CREATE TABLE CrossRef_AniDB_TvDBV2( CrossRef_AniDB_TvDBV2ID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, AniDBStartEpisodeType int NOT NULL, AniDBStartEpisodeNumber int NOT NULL, TvDBID int NOT NULL, TvDBSeasonNumber int NOT NULL, TvDBStartEpisodeNumber int NOT NULL, TvDBTitle nvarchar(MAX), CrossRefSource int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_TvDBV2] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_TvDBV2ID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 27,  2, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TvDBV2 ON CrossRef_AniDB_TvDBV2(AnimeID, TvDBID, TvDBSeasonNumber, TvDBStartEpisodeNumber, AniDBStartEpisodeType, AniDBStartEpisodeNumber)"),
        new( 27,  3),
        new( 28,  1, "ALTER TABLE GroupFilter ADD Locked int NULL"),
        new( 29,  1, "ALTER TABLE VideoInfo ADD FullInfo varchar(max) NULL"),
        new( 30,  1, "CREATE TABLE CrossRef_AniDB_TraktV2( CrossRef_AniDB_TraktV2ID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, AniDBStartEpisodeType int NOT NULL, AniDBStartEpisodeNumber int NOT NULL, TraktID nvarchar(500), TraktSeasonNumber int NOT NULL, TraktStartEpisodeNumber int NOT NULL, TraktTitle nvarchar(MAX), CrossRefSource int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_TraktV2] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_TraktV2ID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 30,  2, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TraktV2 ON CrossRef_AniDB_TraktV2(AnimeID, TraktSeasonNumber, TraktStartEpisodeNumber, AniDBStartEpisodeType, AniDBStartEpisodeNumber)"),
        new( 30,  3),
        new( 31,  1, "CREATE TABLE CrossRef_AniDB_Trakt_Episode( CrossRef_AniDB_Trakt_EpisodeID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, AniDBEpisodeID int NOT NULL, TraktID nvarchar(500), Season int NOT NULL, EpisodeNumber int NOT NULL, CONSTRAINT [PK_CrossRef_AniDB_Trakt_Episode] PRIMARY KEY CLUSTERED ( CrossRef_AniDB_Trakt_EpisodeID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 31,  2, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Trakt_Episode_AniDBEpisodeID ON CrossRef_AniDB_Trakt_Episode(AniDBEpisodeID)"),
        new( 32,  3),
        new( 33,  1, "CREATE TABLE CustomTag( CustomTagID int IDENTITY(1,1) NOT NULL, TagName nvarchar(500), TagDescription nvarchar(MAX), CONSTRAINT [PK_CustomTag] PRIMARY KEY CLUSTERED ( CustomTagID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 33,  2, "CREATE TABLE CrossRef_CustomTag( CrossRef_CustomTagID int IDENTITY(1,1) NOT NULL, CustomTagID int NOT NULL, CrossRefID int NOT NULL, CrossRefType int NOT NULL, CONSTRAINT [PK_CrossRef_CustomTag] PRIMARY KEY CLUSTERED ( CrossRef_CustomTagID ASC )WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY] "),
        new( 34,  1, "ALTER TABLE AniDB_Anime_Tag ADD Weight int NULL"),
        new( 35,  1, DatabaseFixes.PopulateTagWeight),
        new( 36,  1, "ALTER TABLE Trakt_Episode ADD TraktID int NULL"),
        new( 37,  1),
        new( 38,  1, "DROP TABLE LogMessage"),
        new( 39,  1, "ALTER TABLE AnimeSeries ADD DefaultFolder nvarchar(max) NULL"),
        new( 40,  1, "ALTER TABLE JMMUser ADD PlexUsers nvarchar(max) NULL"),
        new( 41,  1, "ALTER TABLE GroupFilter ADD FilterType int NULL"),
        new( 41,  2, "UPDATE GroupFilter SET FilterType = 1"),
        new( 41,  3, "ALTER TABLE GroupFilter ALTER COLUMN FilterType int NOT NULL"),
        new( 41,  4),
        new( 42,  1, "ALTER TABLE AniDB_Anime ADD ContractVersion int NOT NULL DEFAULT(0), ContractString nvarchar(MAX) NULL"),
        new( 42,  2, "ALTER TABLE AnimeGroup ADD ContractVersion int NOT NULL DEFAULT(0), ContractString nvarchar(MAX) NULL"),
        new( 42,  3, "ALTER TABLE AnimeGroup_User ADD PlexContractVersion int NOT NULL DEFAULT(0), PlexContractString nvarchar(MAX) NULL, KodiContractVersion int NOT NULL DEFAULT(0), KodiContractString nvarchar(MAX) NULL"),
        new( 42,  4, "ALTER TABLE AnimeSeries ADD ContractVersion int NOT NULL DEFAULT(0), ContractString nvarchar(MAX) NULL"),
        new( 42,  5, "ALTER TABLE AnimeSeries_User ADD PlexContractVersion int NOT NULL DEFAULT(0), PlexContractString nvarchar(MAX) NULL, KodiContractVersion int NOT NULL DEFAULT(0), KodiContractString nvarchar(MAX) NULL"),
        new( 42,  6, "ALTER TABLE GroupFilter ADD GroupsIdsVersion int NOT NULL DEFAULT(0), GroupsIdsString nvarchar(MAX) NULL"),
        new( 42,  7, "ALTER TABLE AnimeEpisode_User ADD ContractVersion int NOT NULL DEFAULT(0), ContractString nvarchar(MAX) NULL"),
        new( 43,  1, "ALTER TABLE AnimeEpisode ADD PlexContractVersion int NOT NULL DEFAULT(0), PlexContractString nvarchar(MAX) NULL"),
        new( 43,  2, "ALTER TABLE VideoLocal ADD MediaVersion int NOT NULL DEFAULT(0), MediaString nvarchar(MAX) NULL"),
        new( 44,  1, "DECLARE @tableName VARCHAR(MAX) = 'AnimeGroup_User'\r\nDECLARE @columnName VARCHAR(MAX) = 'KodiContractVersion'\r\nDECLARE @ConstraintName nvarchar(200)\r\nSELECT @ConstraintName = Name FROM sys.default_constraints WHERE PARENT_OBJECT_ID = OBJECT_ID(@tableName) AND PARENT_COLUMN_ID = (SELECT column_id FROM sys.columns WHERE NAME = @columnName AND object_id = OBJECT_ID(@tableName))\r\nIF @ConstraintName IS NOT NULL\r\nEXEC('ALTER TABLE ' + @tableName + ' DROP CONSTRAINT ' + @ConstraintName)"),
        new( 44,  2, "ALTER TABLE AnimeGroup_User DROP COLUMN KodiContractVersion"),
        new( 44,  3, "ALTER TABLE AnimeGroup_User DROP COLUMN KodiContractString"),
        new( 44,  4, "DECLARE @tableName VARCHAR(MAX) = 'AnimeSeries_User'\r\nDECLARE @columnName VARCHAR(MAX) = 'KodiContractVersion'\r\nDECLARE @ConstraintName nvarchar(200)\r\nSELECT @ConstraintName = Name FROM sys.default_constraints WHERE PARENT_OBJECT_ID = OBJECT_ID(@tableName) AND PARENT_COLUMN_ID = (SELECT column_id FROM sys.columns WHERE NAME = @columnName AND object_id = OBJECT_ID(@tableName))\r\nIF @ConstraintName IS NOT NULL\r\nEXEC('ALTER TABLE ' + @tableName + ' DROP CONSTRAINT ' + @ConstraintName)"),
        new( 44,  5, "ALTER TABLE AnimeSeries_User DROP COLUMN KodiContractVersion"),
        new( 44,  6, "ALTER TABLE AnimeSeries_User DROP COLUMN KodiContractString"),
        new( 45,  1, "ALTER TABLE AnimeSeries ADD LatestEpisodeAirDate [datetime] NULL"),
        new( 45,  2, "ALTER TABLE AnimeGroup ADD LatestEpisodeAirDate [datetime] NULL"),
        new( 46,  1, "ALTER TABLE GroupFilter ADD GroupConditionsVersion int NOT NULL DEFAULT(0), GroupConditions nvarchar(MAX) NULL,ParentGroupFilterID int NULL,InvisibleInClients  int NOT NULL DEFAULT(0)"),
        new( 46,  2, "ALTER TABLE GroupFilter ADD SeriesIdsVersion int NOT NULL DEFAULT(0), SeriesIdsString nvarchar(MAX) NULL"),
        new( 47,  1, "ALTER TABLE AniDB_Anime ADD ContractBlob varbinary(MAX) NULL"),
        new( 47,  2, "ALTER TABLE AniDB_Anime ADD ContractSize int NOT NULL DEFAULT(0)"),
        new( 47,  3, "ALTER TABLE AniDB_Anime DROP COLUMN ContractString"),
        new( 47,  4, "ALTER TABLE VideoLocal ADD MediaBlob varbinary(MAX) NULL"),
        new( 47,  5, "ALTER TABLE VideoLocal ADD MediaSize int NOT NULL DEFAULT(0)"),
        new( 47,  6, "ALTER TABLE VideoLocal DROP COLUMN MediaString"),
        new( 47,  7, "ALTER TABLE AnimeEpisode ADD PlexContractBlob varbinary(MAX) NULL"),
        new( 47,  8, "ALTER TABLE AnimeEpisode ADD PlexContractSize int NOT NULL DEFAULT(0)"),
        new( 47,  9, "ALTER TABLE AnimeEpisode DROP COLUMN PlexContractString"),
        new( 47, 10, "ALTER TABLE AnimeEpisode_User ADD ContractBlob varbinary(MAX) NULL"),
        new( 47, 11, "ALTER TABLE AnimeEpisode_User ADD ContractSize int NOT NULL DEFAULT(0)"),
        new( 47, 12, "ALTER TABLE AnimeEpisode_User DROP COLUMN ContractString"),
        new( 47, 13, "ALTER TABLE AnimeSeries ADD ContractBlob varbinary(MAX) NULL"),
        new( 47, 14, "ALTER TABLE AnimeSeries ADD ContractSize int NOT NULL DEFAULT(0)"),
        new( 47, 15, "ALTER TABLE AnimeSeries DROP COLUMN ContractString"),
        new( 47, 16, "ALTER TABLE AnimeSeries_User ADD PlexContractBlob varbinary(MAX) NULL"),
        new( 47, 17, "ALTER TABLE AnimeSeries_User ADD PlexContractSize int NOT NULL DEFAULT(0)"),
        new( 47, 18, "ALTER TABLE AnimeSeries_User DROP COLUMN PlexContractString"),
        new( 47, 19, "ALTER TABLE AnimeGroup_User ADD PlexContractBlob varbinary(MAX) NULL"),
        new( 47, 20, "ALTER TABLE AnimeGroup_User ADD PlexContractSize int NOT NULL DEFAULT(0)"),
        new( 47, 21, "ALTER TABLE AnimeGroup_User DROP COLUMN PlexContractString"),
        new( 47, 22, "ALTER TABLE AnimeGroup ADD ContractBlob varbinary(MAX) NULL"),
        new( 47, 23, "ALTER TABLE AnimeGroup ADD ContractSize int NOT NULL DEFAULT(0)"),
        new( 47, 24, "ALTER TABLE AnimeGroup DROP COLUMN ContractString"),
        new( 48,  1, "ALTER TABLE AniDB_Anime DROP COLUMN AllCategories"),
        new( 49,  1, DatabaseFixes.DeleteSeriesUsersWithoutSeries),
        new( 50,  1, "CREATE TABLE VideoLocal_Place ( VideoLocal_Place_ID int IDENTITY(1,1) NOT NULL, VideoLocalID int NOT NULL, FilePath nvarchar(MAX) NOT NULL,  ImportFolderID int NOT NULL, ImportFolderType int NOT NULL, CONSTRAINT [PK_VideoLocal_Place] PRIMARY KEY CLUSTERED (  VideoLocal_Place_ID ASC  ) WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY] ) ON [PRIMARY]"),
        new( 50,  2, "ALTER TABLE VideoLocal ADD FileName nvarchar(max) NOT NULL DEFAULT(''), VideoCodec varchar(max) NOT NULL DEFAULT(''), VideoBitrate varchar(max) NOT NULL DEFAULT(''), VideoBitDepth varchar(max) NOT NULL DEFAULT(''), VideoFrameRate varchar(max) NOT NULL DEFAULT(''), VideoResolution varchar(max) NOT NULL DEFAULT(''), AudioCodec varchar(max) NOT NULL DEFAULT(''), AudioBitrate varchar(max) NOT NULL DEFAULT(''),Duration bigint NOT NULL DEFAULT(0)"),
        new( 50,  3, "INSERT INTO VideoLocal_Place (VideoLocalID, FilePath, ImportFolderID, ImportFolderType) SELECT VideoLocalID, FilePath, ImportFolderID, 1 as ImportFolderType FROM VideoLocal"),
        new( 50,  4, "ALTER TABLE VideoLocal DROP COLUMN FilePath, ImportFolderID"),
        new( 50,  5, "UPDATE VideoLocal SET VideoLocal.FileName=VideoInfo.FileName, VideoLocal.VideoCodec=VideoInfo.VideoCodec, VideoLocal.VideoBitrate=VideoInfo.VideoBitrate, VideoLocal.VideoBitDepth=VideoInfo.VideoBitDepth, VideoLocal.VideoFrameRate=VideoInfo.VideoFrameRate,VideoLocal.VideoResolution=VideoInfo.VideoResolution,VideoLocal.AudioCodec=VideoInfo.AudioCodec,VideoLocal.AudioBitrate=VideoInfo.AudioBitrate, VideoLocal.Duration=VideoInfo.Duration FROM VideoLocal INNER JOIN VideoInfo ON VideoLocal.Hash=VideoInfo.Hash"),
        new( 50,  6, "CREATE TABLE CloudAccount (  CloudID int IDENTITY(1,1) NOT NULL, ConnectionString nvarchar(MAX) NOT NULL,  Provider nvarchar(MAX) NOT NULL, Name nvarchar(MAX) NOT NULL,  CONSTRAINT [PK_CloudAccount] PRIMARY KEY CLUSTERED   ( CloudID ASC ) WITH (PAD_INDEX  = OFF, STATISTICS_NORECOMPUTE  = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS  = ON, ALLOW_PAGE_LOCKS  = ON) ON [PRIMARY]) ON [PRIMARY]"),
        new( 50,  7, "ALTER TABLE ImportFolder ADD CloudID int NULL"),
        new( 50,  8, "ALTER TABLE VideoLocal_User ALTER COLUMN WatchedDate datetime NULL"),
        new( 50,  9, "ALTER TABLE VideoLocal_User ADD ResumePosition bigint NOT NULL DEFAULT (0)"),
        new( 50, 10, "DROP TABLE VideoInfo"),
        new( 51,  1, "DROP INDEX UIX_VideoLocal_Hash ON VideoLocal;"),
        new( 51,  2, "CREATE INDEX IX_VideoLocal_Hash ON VideoLocal(Hash);"),
        new( 52,  1, "CREATE TABLE AuthTokens ( AuthID int IDENTITY(1,1) NOT NULL, UserID int NOT NULL, DeviceName nvarchar(MAX) NOT NULL, Token nvarchar(MAX) NOT NULL )"),
        new( 53,  1, "CREATE TABLE Scan ( ScanID int IDENTITY(1,1) NOT NULL, CreationTime datetime NOT NULL, ImportFolders nvarchar(MAX) NOT NULL, Status int NOT NULL )"),
        new( 53,  2, "CREATE TABLE ScanFile ( ScanFileID int IDENTITY(1,1) NOT NULL, ScanID int NOT NULL, ImportFolderID int NOT NULL, VideoLocal_Place_ID int NOT NULL, FullName  nvarchar(MAX) NOT NULL, FileSize bigint NOT NULL, Status int NOT NULL, CheckDate datetime NULL, Hash nvarchar(100) NOT NULL, HashResult nvarchar(100) NULL )"),
        new( 53,  3, "CREATE INDEX UIX_ScanFileStatus ON ScanFile(ScanID,Status,CheckDate);"),
        new( 54,  1),
        new( 55,  1),
        new( 56,  1),
        new( 57,  1, "ALTER TABLE JMMUser ADD PlexToken nvarchar(max) NULL"),
        new( 58,  1, "ALTER TABLE AniDB_File ADD IsChaptered INT NOT NULL DEFAULT(-1)"),
        new( 59,  1, "ALTER TABLE RenameScript ADD RenamerType nvarchar(max) NOT NULL DEFAULT('Legacy')"),
        new( 59,  2, "ALTER TABLE RenameScript ADD ExtraData nvarchar(max)"),
        new( 60,  1, "CREATE INDEX IX_AniDB_Anime_Character_CharID ON AniDB_Anime_Character(CharID);"),
        new( 61,  1, "ALTER TABLE TvDB_Episode ADD Rating INT NULL"),
        new( 61,  2, "ALTER TABLE TvDB_Episode ADD AirDate datetime NULL"),
        new( 61,  3, "ALTER TABLE TvDB_Episode DROP COLUMN FirstAired"),
        new( 61,  4),
        new( 62,  1, "ALTER TABLE AnimeSeries ADD AirsOn varchar(10) NULL"),
        new( 63,  1, "DROP TABLE Trakt_ImageFanart"),
        new( 63,  2, "DROP TABLE Trakt_ImagePoster"),
        new( 64,  1, "CREATE TABLE AnimeCharacter ( CharacterID INT IDENTITY(1,1) NOT NULL, AniDBID INT NOT NULL, Name NVARCHAR(MAX) NOT NULL, AlternateName NVARCHAR(MAX), Description NVARCHAR(MAX), ImagePath NVARCHAR(MAX) )"),
        new( 64,  2, "CREATE TABLE AnimeStaff ( StaffID INT IDENTITY(1,1) NOT NULL, AniDBID INT NOT NULL, Name NVARCHAR(MAX) NOT NULL, AlternateName NVARCHAR(MAX), Description NVARCHAR(MAX), ImagePath NVARCHAR(MAX) )"),
        new( 64,  3, "CREATE TABLE CrossRef_Anime_Staff ( CrossRef_Anime_StaffID INT IDENTITY(1,1) NOT NULL, AniDB_AnimeID INT NOT NULL, StaffID INT NOT NULL, Role NVARCHAR(MAX), RoleID INT, RoleType INT NOT NULL, Language NVARCHAR(MAX) NOT NULL )"),
        new( 64,  4),
        new( 65,  1, "ALTER TABLE MovieDB_Movie ADD Rating INT NOT NULL DEFAULT(0)"),
        new( 65,  2, "ALTER TABLE TvDB_Series ADD Rating INT NULL"),
        new( 66,  1, "ALTER TABLE AniDB_Episode ADD Description nvarchar(max) NOT NULL DEFAULT('')"),
        new( 66,  2),
        new( 67,  1, DatabaseFixes.RefreshAniDBInfoFromXML),
        new( 68,  1),
        new( 68,  2, DatabaseFixes.UpdateAllStats),
        new( 69,  1),
        new( 70,  1, "ALTER TABLE AniDB_Character ALTER COLUMN CharName nvarchar(max) NOT NULL"),
        new( 71,  1, "CREATE TABLE AniDB_AnimeUpdate ( AniDB_AnimeUpdateID INT IDENTITY(1,1) NOT NULL, AnimeID INT NOT NULL, UpdatedAt datetime NOT NULL )"),
        new( 71,  2, "CREATE UNIQUE INDEX UIX_AniDB_AnimeUpdate ON AniDB_AnimeUpdate(AnimeID)"),
        new( 71,  3, DatabaseFixes.MigrateAniDB_AnimeUpdates),
        new( 72,  1),
        new( 73,  1),
        new( 74,  1),
        new( 75,  1, "DROP INDEX UIX_CrossRef_AniDB_MAL_Anime ON CrossRef_AniDB_MAL;"),
        new( 75,  2, "ALTER TABLE AniDB_Anime ADD Site_JP nvarchar(max), Site_EN nvarchar(max), Wikipedia_ID nvarchar(max), WikipediaJP_ID nvarchar(max), SyoboiID int, AnisonID int, CrunchyrollID nvarchar(max)"),
        new( 75,  3),
        new( 76,  1, "ALTER TABLE VideoLocal ADD MyListID INT NOT NULL DEFAULT(0)"),
        new( 76,  2),
        new( 77,  1, "ALTER TABLE AniDB_Episode DROP COLUMN EnglishName"),
        new( 77,  2, "ALTER TABLE AniDB_Episode DROP COLUMN RomajiName"),
        new( 77,  3, "CREATE TABLE AniDB_Episode_Title ( AniDB_Episode_TitleID int IDENTITY(1,1) NOT NULL, AniDB_EpisodeID int NOT NULL, Language nvarchar(50) NOT NULL, Title nvarchar(500) NOT NULL )"),
        new( 77,  4),
        new( 78,  1, "DROP INDEX UIX_CrossRef_AniDB_TvDB_Episode_AniDBEpisodeID ON CrossRef_AniDB_TvDB_Episode;"),
        new( 78,  2, "exec sp_rename CrossRef_AniDB_TvDB_Episode, CrossRef_AniDB_TvDB_Episode_Override;"),
        new( 78,  3, "ALTER TABLE CrossRef_AniDB_TvDB_Episode_Override DROP COLUMN AnimeID"),
        new( 78,  4, "exec sp_rename 'CrossRef_AniDB_TvDB_Episode_Override.CrossRef_AniDB_TvDB_EpisodeID', 'CrossRef_AniDB_TvDB_Episode_OverrideID', 'COLUMN';"),
        new( 78,  5, "CREATE UNIQUE INDEX UIX_AniDB_TvDB_Episode_Override_AniDBEpisodeID_TvDBEpisodeID ON CrossRef_AniDB_TvDB_Episode_Override(AniDBEpisodeID,TvDBEpisodeID);"),
        new( 78,  6, "DROP TABLE CrossRef_AniDB_TvDB;"),
        new( 78,  7, "CREATE TABLE CrossRef_AniDB_TvDB(CrossRef_AniDB_TvDBID int IDENTITY(1,1) NOT NULL, AniDBID int NOT NULL, TvDBID int NOT NULL, CrossRefSource INT NOT NULL);"),
        new( 78,  8, "CREATE UNIQUE INDEX UIX_AniDB_TvDB_AniDBID_TvDBID ON CrossRef_AniDB_TvDB(AniDBID,TvDBID);"),
        new( 78,  9, "CREATE TABLE CrossRef_AniDB_TvDB_Episode(CrossRef_AniDB_TvDB_EpisodeID int IDENTITY(1,1) NOT NULL, AniDBEpisodeID int NOT NULL, TvDBEpisodeID int NOT NULL, MatchRating INT NOT NULL);"),
        new( 78, 10, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_TvDB_Episode_AniDBID_TvDBID ON CrossRef_AniDB_TvDB_Episode(AniDBEpisodeID,TvDBEpisodeID);"),
        new( 78, 11),
        new( 79,  1),
        new( 80,  1),
        new( 81,  1, "ALTER TABLE AnimeSeries ADD UpdatedAt datetime NOT NULL DEFAULT '2000-01-01 00:00:00';"),
        new( 82,  1),
        new( 83,  1, DropVideoLocalMediaColumns),
        new( 84,  1, "DROP INDEX IF EXISTS UIX_CrossRef_AniDB_MAL_MALID ON CrossRef_AniDB_MAL;"),
        new( 85,  1, "DROP INDEX IF EXISTS UIX_AniDB_File_FileID ON AniDB_File;"),
        new( 86,  1, "CREATE TABLE AniDB_Anime_Staff ( AniDB_Anime_StaffID int IDENTITY(1,1) NOT NULL, AnimeID int NOT NULL, CreatorID int NOT NULL, CreatorType varchar(50) NOT NULL );"),
        new( 86,  2, DatabaseFixes.RefreshAniDBInfoFromXML),
        new( 87,  1),
        new( 88,  1, "UPDATE VideoLocal_User SET WatchedDate = NULL WHERE WatchedDate = '1970-01-01 00:00:00';"),
        new( 88,  2, "ALTER TABLE VideoLocal_User ADD WatchedCount INT NOT NULL DEFAULT 0;"),
        new( 88,  3, "ALTER TABLE VideoLocal_User ADD LastUpdated datetime NOT NULL DEFAULT CURRENT_TIMESTAMP;"),
        new( 88,  4, "UPDATE VideoLocal_User SET WatchedCount = 1, LastUpdated = WatchedDate WHERE WatchedDate IS NOT NULL;"),
        new( 89,  1, "ALTER TABLE AnimeSeries_User ADD LastEpisodeUpdate datetime DEFAULT NULL;"),
        new( 89,  2, DatabaseFixes.FixWatchDates),
        new( 90,  1, "ALTER TABLE AnimeGroup ADD MainAniDBAnimeID INT DEFAULT NULL;"),
        new( 91,  1, DropDefaultsOnAnimeEpisode_User),
        new( 91,  2, "ALTER TABLE AnimeEpisode_User DROP COLUMN ContractSize;"),
        new( 91,  3, "ALTER TABLE AnimeEpisode_User DROP COLUMN ContractBlob;"),
        new( 91,  4, "ALTER TABLE AnimeEpisode_User DROP COLUMN ContractVersion;"),
        new( 92,  1, "ALTER TABLE AniDB_File DROP COLUMN File_AudioCodec, File_VideoCodec, File_VideoResolution, File_FileExtension, File_LengthSeconds, Anime_GroupName, Anime_GroupNameShort, Episode_Rating, Episode_Votes, IsWatched, WatchedDate, CRC, MD5, SHA1"),
        new( 92,  2, DropDefaultOnChaptered),
        new( 92,  3, "ALTER TABLE AniDB_File Alter COLUMN IsCensored bit NULL; ALTER TABLE AniDB_File ALTER COLUMN IsDeprecated bit not null; ALTER TABLE AniDB_File ALTER COLUMN IsChaptered bit not null"),
        new( 92,  4, "ALTER TABLE AniDB_GroupStatus Alter COLUMN Rating decimal(6,2) NULL; UPDATE AniDB_GroupStatus SET Rating = Rating / 100 WHERE Rating > 10"),
        new( 92,  5, "ALTER TABLE AniDB_Character DROP COLUMN CreatorListRaw;"),
        new( 92,  6, "ALTER TABLE AniDB_Anime_Character DROP COLUMN EpisodeListRaw;"),
        new( 92,  7, "ALTER TABLE AniDB_Anime DROP COLUMN AwardList;"),
        new( 92,  8, "ALTER TABLE AniDB_File DROP COLUMN AnimeID;"),
        new( 93,  1, "ALTER TABLE CrossRef_Languages_AniDB_File ADD LanguageName nvarchar(100) NOT NULL DEFAULT '';"),
        new( 93,  2, "UPDATE c SET LanguageName = l.LanguageName FROM CrossRef_Languages_AniDB_File c INNER JOIN Language l ON l.LanguageID = c.LanguageID WHERE c.LanguageName = '';"),
        new( 93,  3, "ALTER TABLE CrossRef_Languages_AniDB_File DROP COLUMN LanguageID;"),
        new( 93,  4, "ALTER TABLE CrossRef_Subtitles_AniDB_File ADD LanguageName nvarchar(100) NOT NULL DEFAULT '';"),
        new( 93,  5, "UPDATE c SET LanguageName = l.LanguageName FROM CrossRef_Subtitles_AniDB_File c INNER JOIN Language l ON l.LanguageID = c.LanguageID WHERE c.LanguageName = '';"),
        new( 93,  6, "ALTER TABLE CrossRef_Subtitles_AniDB_File DROP COLUMN LanguageID;"),
        new( 93,  7, "DROP TABLE Language;"),
        new( 94,  1, "DROP TABLE AniDB_Anime_Category"),
        new( 94,  2, "DROP TABLE AniDB_Anime_Review"),
        new( 94,  3, "DROP TABLE AniDB_Category"),
        new( 94,  4, "DROP TABLE AniDB_MylistStats"),
        new( 94,  5, "DROP TABLE AniDB_Review"),
        new( 94,  6, "DROP TABLE CloudAccount"),
        new( 94,  7, "DROP TABLE FileFfdshowPreset"),
        new( 94,  8, "DROP TABLE CrossRef_AniDB_Trakt"),
        new( 94,  9, "DROP TABLE Trakt_Friend"),
        new( 94, 10, "CREATE UNIQUE INDEX UIX_AniDB_File_FileID ON AniDB_File(FileID);"),
        new( 95,  1, "UPDATE AniDB_File SET File_Source = 'Web' WHERE File_Source = 'www'; UPDATE AniDB_File SET File_Source = 'BluRay' WHERE File_Source = 'Blu-ray'; UPDATE AniDB_File SET File_Source = 'LaserDisc' WHERE File_Source = 'LD'; UPDATE AniDB_File SET File_Source = 'Unknown' WHERE File_Source = 'unknown';"),
        new( 96,  1, "ALTER TABLE AniDB_GroupStatus ALTER COLUMN GroupName nvarchar(max); ALTER TABLE AniDB_GroupStatus ALTER COLUMN EpisodeRange nvarchar(max);"),
        new( 97,  1, "CREATE INDEX IX_AniDB_Episode_EpisodeType ON AniDB_Episode(EpisodeType);"),
        new( 98,  1, "ALTER TABLE AniDB_Episode_Title ALTER COLUMN Title nvarchar(max) NOT NULL;"),
        new( 99,  1, "ALTER TABLE VideoLocal ADD DateTimeImported datetime DEFAULT NULL;"),
        new( 99,  2, "UPDATE v SET DateTimeImported = DateTimeCreated FROM VideoLocal v INNER JOIN CrossRef_File_Episode CRFE on v.Hash = CRFE.Hash;"),
        new(100,  1, "ALTER TABLE AniDB_Tag ADD Verified integer NOT NULL DEFAULT 0;"),
        new(100,  2, "ALTER TABLE AniDB_Tag ADD ParentTagID integer DEFAULT NULL;"),
        new(100,  3, "ALTER TABLE AniDB_Tag ADD TagNameOverride varchar(150) DEFAULT NULL;"),
        new(100,  4, "ALTER TABLE AniDB_Tag ADD LastUpdated datetime NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(100,  5, "ALTER TABLE AniDB_Tag DROP COLUMN Spoiler;"),
        new(100,  6, "ALTER TABLE AniDB_Tag DROP COLUMN LocalSpoiler;"),
        new(100,  7, "ALTER TABLE AniDB_Tag DROP COLUMN TagCount;"),
        new(100,  8, "ALTER TABLE AniDB_Anime_Tag ADD LocalSpoiler integer NOT NULL DEFAULT 0;"),
        new(100,  9, "ALTER TABLE AniDB_Anime_Tag DROP COLUMN Approval;"),
        new(100, 10, DatabaseFixes.FixTagParentIDsAndNameOverrides),
        new(101,  1, "ALTER TABLE AnimeEpisode ADD IsHidden integer NOT NULL DEFAULT 0;"),
        new(101,  2, "ALTER TABLE AnimeSeries_User ADD HiddenUnwatchedEpisodeCount integer NOT NULL DEFAULT 0;"),
        new(102,  1, "UPDATE v SET DateTimeImported = DateTimeCreated FROM VideoLocal v INNER JOIN CrossRef_File_Episode CRFE on v.Hash = CRFE.Hash;"),
        new(103,  1, "CREATE TABLE AniDB_FileUpdate ( AniDB_FileUpdateID INT IDENTITY(1,1) NOT NULL, FileSize BIGINT NOT NULL, Hash nvarchar(150) NOT NULL, HasResponse BIT NOT NULL, UpdatedAt datetime NOT NULL )"),
        new(103,  2, "CREATE INDEX IX_AniDB_FileUpdate ON AniDB_FileUpdate(FileSize, Hash)"),
        new(103,  3),
        new(104,  1, "ALTER TABLE AniDB_Anime DROP COLUMN DisableExternalLinksFlag;"),
        new(104,  2, "ALTER TABLE AnimeSeries ADD DisableAutoMatchFlags integer NOT NULL DEFAULT 0;"),
        new(104,  3, "ALTER TABLE AniDB_Anime ADD VNDBID int, BangumiID int, LianID int, FunimationID nvarchar(max), HiDiveID nvarchar(max)"),
        new(105,  1, "ALTER TABLE AniDB_Anime DROP COLUMN LianID;"),
        new(105,  2, "ALTER TABLE AniDB_Anime DROP COLUMN AnimePlanetID;"),
        new(105,  3, "ALTER TABLE AniDB_Anime DROP COLUMN AnimeNfo;"),
        new(105,  4, "ALTER TABLE AniDB_Anime ADD LainID INT NULL"),
        new(106,  1, DatabaseFixes.FixEpisodeDateTimeUpdated),
        new(107,  1, "ALTER TABLE AnimeSeries ADD HiddenMissingEpisodeCount int NOT NULL DEFAULT 0;"),
        new(107,  2, "ALTER TABLE AnimeSeries ADD HiddenMissingEpisodeCountGroups int NOT NULL DEFAULT 0;"),
        new(107,  3, DatabaseFixes.UpdateSeriesWithHiddenEpisodes),
        new(108,  1, "UPDATE AniDB_Anime SET AirDate = NULL, BeginYear = 0 WHERE AirDate = '1970-01-01 00:00:00';"),
        new(109,  1, "ALTER TABLE JMMUser ADD AvatarImageBlob VARBINARY(MAX) NULL;"),
        new(109,  2, "ALTER TABLE JMMUser ADD AvatarImageMetadata NVARCHAR(128) NULL;"),
        new(110,  1, "ALTER TABLE VideoLocal ADD LastAVDumped datetime;"),
        new(110,  2, "ALTER TABLE VideoLocal ADD LastAVDumpVersion nvarchar(128);"),
        new(111,  1),
        new(111,  2),
        new(112,  1, "CREATE TABLE FilterPreset( FilterPresetID INT IDENTITY(1,1), ParentFilterPresetID int, Name nvarchar(250) NOT NULL, FilterType int NOT NULL, Locked bit NOT NULL, Hidden bit NOT NULL, ApplyAtSeriesLevel bit NOT NULL, Expression nvarchar(max), SortingExpression nvarchar(max) ); "),
        new(112,  2, "CREATE INDEX IX_FilterPreset_ParentFilterPresetID ON FilterPreset(ParentFilterPresetID); CREATE INDEX IX_FilterPreset_Name ON FilterPreset(Name); CREATE INDEX IX_FilterPreset_FilterType ON FilterPreset(FilterType); CREATE INDEX IX_FilterPreset_LockedHidden ON FilterPreset(Locked, Hidden);"),
        new(112,  3, "DELETE FROM GroupFilter WHERE FilterType = 2; DELETE FROM GroupFilter WHERE FilterType = 16;"),
        new(112,  4),
        new(112,  5, DatabaseFixes.DropGroupFilter),
        new(113,  1, "ALTER TABLE AnimeGroup DROP COLUMN SortName;"),
        new(114,  1, "ALTER TABLE AnimeEpisode DROP COLUMN PlexContractBlob;ALTER TABLE AnimeGroup_User DROP COLUMN PlexContractBlob;ALTER TABLE AnimeSeries_User DROP COLUMN PlexContractBlob;"),
        new(114,  2, DropPlexContractColumns),
        new(115,  1, "CREATE INDEX IX_CommandRequest_CommandType ON CommandRequest(CommandType); CREATE INDEX IX_CommandRequest_Priority_Date ON CommandRequest(Priority, DateTimeUpdated);"),
        new(116,  1, "DROP TABLE CommandRequest"),
        new(117,  1, "ALTER TABLE AnimeEpisode ADD EpisodeNameOverride nvarchar(500) NULL"),
        new(118,  1, "DELETE FROM FilterPreset WHERE FilterType IN (16, 24, 32, 40, 64, 72)"),
        new(119,  1, DropContracts),
        new(120,  1, DropVideoLocalMediaSize),
        new(121,  1, "CREATE TABLE AniDB_NotifyQueue( AniDB_NotifyQueueID int IDENTITY(1,1) NOT NULL, Type int NOT NULL, ID int NOT NULL, AddedAt datetime NOT NULL ); "),
        new(121,  2, "CREATE TABLE AniDB_Message( AniDB_MessageID int IDENTITY(1,1) NOT NULL, MessageID int NOT NULL, FromUserID int NOT NULL, FromUserName nvarchar(100), SentAt datetime NOT NULL, FetchedAt datetime NOT NULL, Type int NOT NULL, Title nvarchar(MAX), Body nvarchar(MAX), Flags int NOT NULL DEFAULT(0) ); "),
        new(122,  1, "CREATE TABLE CrossRef_AniDB_TMDB_Episode ( CrossRef_AniDB_TMDB_EpisodeID INT IDENTITY(1,1) NOT NULL, AnidbAnimeID INT NOT NULL, AnidbEpisodeID INT NOT NULL, TmdbShowID INT NOT NULL, TmdbEpisodeID INT NOT NULL, Ordering INT NOT NULL, MatchRating INT NOT NULL );"),
        new(122,  2, "CREATE TABLE CrossRef_AniDB_TMDB_Movie ( CrossRef_AniDB_TMDB_MovieID INT IDENTITY(1,1) NOT NULL, AnidbAnimeID INT NOT NULL, AnidbEpisodeID INT NULL, TmdbMovieID INT NOT NULL, Source INT NOT NULL );"),
        new(122,  3, "CREATE TABLE CrossRef_AniDB_TMDB_Show ( CrossRef_AniDB_TMDB_ShowID INT IDENTITY(1,1) NOT NULL, AnidbAnimeID INT NOT NULL, TmdbShowID INT NOT NULL, Source INT NOT NULL );"),
        new(122,  4, "CREATE TABLE TMDB_Image ( TMDB_ImageID INT IDENTITY(1,1) NOT NULL, TmdbMovieID INT NULL, TmdbEpisodeID INT NULL, TmdbSeasonID INT NULL, TmdbShowID INT NULL, TmdbCollectionID INT NULL, TmdbNetworkID INT NULL, TmdbCompanyID INT NULL, TmdbPersonID INT NULL, ForeignType INT NOT NULL, ImageType INT NOT NULL, IsEnabled INT NOT NULL, Width INT NOT NULL, Height INT NOT NULL, Language NVARCHAR(32) NOT NULL, RemoteFileName NVARCHAR(128) NOT NULL, UserRating decimal(6,2) NOT NULL, UserVotes INT NOT NULL );"),
        new(122,  5, "CREATE TABLE AniDB_Anime_PreferredImage ( AniDB_Anime_PreferredImageID INT IDENTITY(1,1) NOT NULL, AnidbAnimeID INT NOT NULL, ImageID INT NOT NULL, ImageType INT NOT NULL, ImageSource INT NOT NULL );"),
        new(122,  6, "CREATE TABLE TMDB_Title ( TMDB_TitleID INT IDENTITY(1,1) NOT NULL, ParentID INT NOT NULL, ParentType INT NOT NULL, LanguageCode NVARCHAR(5) NOT NULL, CountryCode NVARCHAR(5) NOT NULL, Value  NVARCHAR(512) NOT NULL );"),
        new(122,  7, "CREATE TABLE TMDB_Overview ( TMDB_OverviewID INT IDENTITY(1,1) NOT NULL, ParentID INT NOT NULL, ParentType INT NOT NULL, LanguageCode NVARCHAR(5) NOT NULL, CountryCode NVARCHAR(5) NOT NULL, Value NVARCHAR(MAX) NOT NULL );"),
        new(122,  8, "CREATE TABLE TMDB_Company ( TMDB_CompanyID INT IDENTITY(1,1) NOT NULL, TmdbCompanyID INT NOT NULL, Name NVARCHAR(512) NOT NULL, CountryOfOrigin NVARCHAR(3) NOT NULL );"),
        new(122,  9, "CREATE TABLE TMDB_Network ( TMDB_NetworkID INT IDENTITY(1,1) NOT NULL, TmdbNetworkID INT NOT NULL, Name NVARCHAR(512) NOT NULL, CountryOfOrigin NVARCHAR(3) NOT NULL );"),
        new(122, 10, "CREATE TABLE TMDB_Person ( TMDB_PersonID INT IDENTITY(1,1) NOT NULL, TmdbPersonID INT NOT NULL, EnglishName NVARCHAR(512) NOT NULL, EnglishBiography NVARCHAR(MAX) NOT NULL, Aliases NVARCHAR(MAX) NOT NULL, Gender INT NOT NULL, IsRestricted BIT NOT NULL, BirthDay DATE NULL, DeathDay DATE NULL, PlaceOfBirth NVARCHAR(MAX) NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 11, "CREATE TABLE TMDB_Movie ( TMDB_MovieID INT IDENTITY(1,1) NOT NULL, TmdbMovieID INT NOT NULL, TmdbCollectionID INT NULL, EnglishTitle NVARCHAR(512) NOT NULL, EnglishOvervie NVARCHAR(MAX) NOT NULL, OriginalTitle NVARCHAR(512) NOT NULL, OriginalLanguageCode NVARCHAR(5) NOT NULL, IsRestricted BIT NOT NULL, IsVideo BIT NOT NULL, Genres NVARCHAR(128) NOT NULL, ContentRatings NVARCHAR(128) NOT NULL, Runtime INT NULL, UserRating decimal(6,2) NOT NULL, UserVotes INT NOT NULL, ReleasedAt DATE NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 12, "CREATE TABLE TMDB_Movie_Cast ( TMDB_Movie_CastID INT IDENTITY(1,1) NOT NULL, TmdbMovieID INT NOT NULL, TmdbPersonID INT NOT NULL, TmdbCreditID NVARCHAR(64) NOT NULL, CharacterName NVARCHAR(512) NOT NULL, Ordering INT NOT NULL );"),
        new(122, 13, "CREATE TABLE TMDB_Company_Entity ( TMDB_Company_EntityID INT IDENTITY(1,1) NOT NULL, TmdbCompanyID INT NOT NULL, TmdbEntityType INT NOT NULL, TmdbEntityID INT NOT NULL, Ordering INT NOT NULL, ReleasedAt DATE NULL );"),
        new(122, 14, "CREATE TABLE TMDB_Movie_Crew ( TMDB_Movie_CrewID INT IDENTITY(1,1) NOT NULL, TmdbMovieID INT NOT NULL, TmdbPersonID INT NOT NULL, TmdbCreditID NVARCHAR(64) NOT NULL, Job NVARCHAR(64) NOT NULL, Department NVARCHAR(64) NOT NULL );"),
        new(122, 15, "CREATE TABLE TMDB_Show ( TMDB_ShowID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, EnglishTitle NVARCHAR(512) NOT NULL, EnglishOverview NVARCHAR(MAX) NOT NULL, OriginalTitle NVARCHAR(512) NOT NULL, OriginalLanguageCode NVARCHAR(5) NOT NULL, IsRestricted BIT NOT NULL, Genres NVARCHAR(128) NOT NULL, ContentRatings NVARCHAR(128) NOT NULL, EpisodeCount INT NOT NULL, SeasonCount INT NOT NULL, AlternateOrderingCount INT NOT NULL, UserRating decimal(6,2) NOT NULL, UserVotes INT NOT NULL, FirstAiredAt DATE, LastAiredAt DATE NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 16, "CREATE TABLE Tmdb_Show_Network ( TMDB_Show_NetworkID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbNetworkID INT NOT NULL, Ordering INT NOT NULL );"),
        new(122, 17, "CREATE TABLE TMDB_Season ( TMDB_SeasonID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbSeasonID INT NOT NULL, EnglishTitle NVARCHAR(512) NOT NULL, EnglishOverview NVARCHAR(MAX) NOT NULL, EpisodeCount INT NOT NULL, SeasonNumber INT NOT NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 18, "CREATE TABLE TMDB_Episode ( TMDB_EpisodeID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbSeasonID INT NOT NULL, TmdbEpisodeID INT NOT NULL, EnglishTitle NVARCHAR(512) NOT NULL, EnglishOverview NVARCHAR(MAX) NOT NULL, SeasonNumber INT NOT NULL, EpisodeNumber INT NOT NULL, Runtime INT NULL, UserRating decimal(6, 2) NOT NULL, UserVotes INT NOT NULL, AiredAt DATE NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 19, "CREATE TABLE TMDB_Episode_Cast ( TMDB_Episode_CastID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbSeasonID INT NOT NULL, TmdbEpisodeID INT NOT NULL, TmdbPersonID INT NOT NULL, TmdbCreditID NVARCHAR(64) NOT NULL, CharacterName NVARCHAR(512) NOT NULL, IsGuestRole BIT NOT NULL, Ordering INT NOT NULL );"),
        new(122, 20, "CREATE TABLE TMDB_Episode_Crew ( TMDB_Episode_CrewID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbSeasonID INT NOT NULL, TmdbEpisodeID INT NOT NULL, TmdbPersonID INT NOT NULL, TmdbCreditID NVARCHAR(64) NOT NULL, Job NVARCHAR(512) NOT NULL, Department NVARCHAR(512) NOT NULL );"),
        new(122, 21, "CREATE TABLE TMDB_AlternateOrdering ( TMDB_AlternateOrderingID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbNetworkID INT NULL, TmdbEpisodeGroupCollectionID NVARCHAR(64) NOT NULL, EnglishTitle NVARCHAR(512) NOT NULL, EnglishOverview NVARCHAR(MAX) NOT NULL, EpisodeCount INT NOT NULL, SeasonCount INT NOT NULL, Type INT NOT NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 22, "CREATE TABLE TMDB_AlternateOrdering_Season ( TMDB_AlternateOrdering_SeasonID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbEpisodeGroupCollectionID NVARCHAR(64) NOT NULL, TmdbEpisodeGroupID NVARCHAR(64) NOT NULL, EnglishTitle NVARCHAR(512) NOT NULL, SeasonNumber INT NOT NULL, EpisodeCount INT NOT NULL, IsLocked BIT NOT NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 23, "CREATE TABLE TMDB_AlternateOrdering_Episode ( TMDB_AlternateOrdering_EpisodeID INT IDENTITY(1,1) NOT NULL, TmdbShowID INT NOT NULL, TmdbEpisodeGroupCollectionID NVARCHAR(64) NOT NULL, TmdbEpisodeGroupID NVARCHAR(64) NOT NULL, TmdbEpisodeID INT NOT NULL, SeasonNumber INT NOT NULL, EpisodeNumber INT NOT NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 24, "CREATE TABLE TMDB_Collection ( TMDB_CollectionID INT IDENTITY(1,1) NOT NULL, TmdbCollectionID INT NOT NULL, EnglishTitle NVARCHAR(512) NOT NULL, EnglishOverview NVARCHAR(MAX) NOT NULL, MovieCount INT NOT NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL );"),
        new(122, 25, "CREATE TABLE TMDB_Collection_Movie ( TMDB_Collection_MovieID INT IDENTITY(1,1) NOT NULL, TmdbCollectionID INT NOT NULL, TmdbMovieID INT NOT NULL, Ordering INT NOT NULL );"),
        new(122, 26, "INSERT INTO CrossRef_AniDB_TMDB_Movie ( AnidbAnimeID, TmdbMovieID, Source ) SELECT AnimeID, CAST ( CrossRefID AS INT ), CrossRefSource FROM CrossRef_AniDB_Other WHERE CrossRefType = 1;"),
        new(122, 27, "DROP TABLE CrossRef_AniDB_Other;"),
        new(122, 28, "DROP TABLE MovieDB_Fanart;"),
        new(122, 29, "DROP TABLE MovieDB_Movie;"),
        new(122, 30, "DROP TABLE MovieDB_Poster;"),
        new(122, 31, "DROP TABLE AniDB_Anime_DefaultImage;"),
        new(122, 32, "CREATE TABLE AniDB_Episode_PreferredImage ( AniDB_Episode_PreferredImageID INT IDENTITY(1,1) NOT NULL, AnidbAnimeID INT NOT NULL, AnidbEpisodeID INT NOT NULL, ImageID INT NOT NULL, ImageType INT NOT NULL, ImageSource INT NOT NULL );"),
        new(122, 33),
        new(122, 34, "UPDATE FilterPreset SET Expression = REPLACE(Expression, 'HasTMDbLinkExpression', 'HasTmdbLinkExpression');"),
        new(122, 35, "exec sp_rename 'TMDB_Movie.EnglishOvervie', 'EnglishOverview', 'COLUMN';"),
        new(122, 36, "UPDATE TMDB_Image SET IsEnabled = 1;"),
        new(123,  1),
        new(123,  2),
        new(123,  3),
        new(124,  1, "ALTER TABLE TMDB_Show ADD TvdbShowID INT NULL DEFAULT NULL;"),
        new(124,  2, "ALTER TABLE TMDB_Episode ADD TvdbEpisodeID INT NULL DEFAULT NULL;"),
        new(124,  3, "ALTER TABLE TMDB_Movie ADD ImdbMovieID INT NULL DEFAULT NULL;"),
        new(124,  4, AlterImdbMovieIDType),
        new(124,  5, "CREATE INDEX IX_TMDB_Overview ON TMDB_Overview(ParentType, ParentID)"),
        new(124,  6, "CREATE INDEX IX_TMDB_Title ON TMDB_Title(ParentType, ParentID)"),
        new(124,  7, "CREATE UNIQUE INDEX UIX_TMDB_Episode_TmdbEpisodeID ON TMDB_Episode(TmdbEpisodeID)"),
        new(124,  8, "CREATE UNIQUE INDEX UIX_TMDB_Show_TmdbShowID ON TMDB_Show(TmdbShowID)"),
        new(125,  1, "UPDATE CrossRef_AniDB_TMDB_Movie SET AnidbEpisodeID = (SELECT TOP 1 EpisodeID FROM AniDB_Episode WHERE AniDB_Episode.AnimeID = CrossRef_AniDB_TMDB_Movie.AnidbAnimeID ORDER BY EpisodeType, EpisodeNumber) WHERE AnidbEpisodeID IS NULL AND EXISTS (SELECT 1 FROM AniDB_Episode WHERE AniDB_Episode.AnimeID = CrossRef_AniDB_TMDB_Movie.AnidbAnimeID);"),
        new(125,  2, "DELETE FROM CrossRef_AniDB_TMDB_Movie WHERE AnidbEpisodeID IS NULL;"),
        new(125,  3, "ALTER TABLE CrossRef_AniDB_TMDB_Movie ALTER COLUMN AnidbEpisodeID INT NOT NULL;"),
        new(125,  4, "ALTER TABLE CrossRef_AniDB_TMDB_Movie ADD CONSTRAINT DF_CrossRef_AniDB_TMDB_Movie_AnidbEpisodeID DEFAULT 0 FOR AnidbEpisodeID;"),
        new(126,  1, "ALTER TABLE TMDB_Movie ADD PosterPath NVARCHAR(64) NULL DEFAULT NULL;"),
        new(126,  2, "ALTER TABLE TMDB_Movie ADD BackdropPath NVARCHAR(64) NULL DEFAULT NULL;"),
        new(126,  3, "ALTER TABLE TMDB_Show ADD PosterPath NVARCHAR(64) NULL DEFAULT NULL;"),
        new(126,  4, "ALTER TABLE TMDB_Show ADD BackdropPath NVARCHAR(64) NULL DEFAULT NULL;"),
        new(127,  1, "UPDATE FilterPreset SET Expression = REPLACE(Expression, 'MissingTMDbLinkExpression', 'MissingTmdbLinkExpression');"),
        new(128,  1, "CREATE TABLE AniDB_Creator ( AniDB_CreatorID INT IDENTITY(1,1) NOT NULL, CreatorID INT NOT NULL, Name NVARCHAR(512) NOT NULL, OriginalName NVARCHAR(512) NULL, Type INT NOT NULL DEFAULT 0, ImagePath NVARCHAR(512) NULL, EnglishHomepageUrl NVARCHAR(512) NULL, JapaneseHomepageUrl NVARCHAR(512) NULL, EnglishWikiUrl NVARCHAR(512) NULL, JapaneseWikiUrl NVARCHAR(512) NULL, LastUpdatedAt DATETIME NOT NULL DEFAULT '2000-01-01 00:00:00', PRIMARY KEY (AniDB_CreatorID) );"),
        new(128,  2, "CREATE TABLE AniDB_Character_Creator ( AniDB_Character_CreatorID INT IDENTITY(1,1) NOT NULL, CharacterID INT NOT NULL, CreatorID INT NOT NULL, PRIMARY KEY (AniDB_Character_CreatorID) );"),
        new(128,  3, "CREATE UNIQUE INDEX UIX_AniDB_Creator_CreatorID ON AniDB_Creator(CreatorID);"),
        new(128,  4, "CREATE INDEX UIX_AniDB_Character_Creator_CreatorID ON AniDB_Character_Creator(CreatorID);"),
        new(128,  5, "CREATE INDEX UIX_AniDB_Character_Creator_CharacterID ON AniDB_Character_Creator(CharacterID);"),
        new(128,  6, "CREATE UNIQUE INDEX UIX_AniDB_Character_Creator_CharacterID_CreatorID ON AniDB_Character_Creator(CharacterID, CreatorID);"),
        new(128,  7, "INSERT INTO AniDB_Creator (CreatorID, Name, ImagePath) SELECT SeiyuuID, SeiyuuName, PicName FROM AniDB_Seiyuu;"),
        new(128,  8, "INSERT INTO AniDB_Character_Creator (CharacterID, CreatorID) SELECT CharID, SeiyuuID FROM AniDB_Character_Seiyuu;"),
        new(128,  9, "DROP TABLE AniDB_Seiyuu;"),
        new(128, 10, "DROP TABLE AniDB_Character_Seiyuu;"),
        new(129,  1, "ALTER TABLE TMDB_Show ADD PreferredAlternateOrderingID NVARCHAR(64) NULL DEFAULT NULL;"),
        new(130,  1, "ALTER TABLE TMDB_Show ALTER COLUMN ContentRatings NVARCHAR(512) NOT NULL;"),
        new(130,  2, "ALTER TABLE TMDB_Movie ALTER COLUMN ContentRatings NVARCHAR(512) NOT NULL;"),
        new(131,  1, "DROP TABLE TvDB_Episode;"),
        new(131,  2, "DROP TABLE TvDB_Series;"),
        new(131,  3, "DROP TABLE TvDB_ImageFanart;"),
        new(131,  4, "DROP TABLE TvDB_ImagePoster;"),
        new(131,  5, "DROP TABLE TvDB_ImageWideBanner;"),
        new(131,  6, "DROP TABLE CrossRef_AniDB_TvDB;"),
        new(131,  7, "DROP TABLE CrossRef_AniDB_TvDB_Episode;"),
        new(131,  8, "DROP TABLE CrossRef_AniDB_TvDB_Episode_Override;"),
        new(131,  9, "ALTER TABLE Trakt_Show DROP COLUMN TvDB_ID;"),
        new(131, 10, "ALTER TABLE Trakt_Show ADD TmdbShowID INT NULL;"),
        new(131, 11, DatabaseFixes.CleanupAfterRemovingTvDB),
        new(131, 12, DatabaseFixes.ClearQuartzQueue),
        new(132,  1),
        new(133,  1, "ALTER TABLE TMDB_Movie ADD Keywords NVARCHAR(512) NULL DEFAULT NULL;"),
        new(133,  2, "ALTER TABLE TMDB_Movie ADD ProductionCountries NVARCHAR(32) NULL DEFAULT NULL;"),
        new(133,  3, "ALTER TABLE TMDB_Show ADD Keywords NVARCHAR(512) NULL DEFAULT NULL;"),
        new(133,  4, "ALTER TABLE TMDB_Show ADD ProductionCountries NVARCHAR(32) NULL DEFAULT NULL;"),
        new(134,  1, "CREATE INDEX IX_AniDB_Anime_Relation_RelatedAnimeID on AniDB_Anime_Relation(RelatedAnimeID);"),
        new(135,  1, "ALTER TABLE TMDB_Movie ALTER COLUMN ProductionCountries NVARCHAR(255) NULL;"),
        new(135,  2, "ALTER TABLE TMDB_Show ALTER COLUMN ProductionCountries NVARCHAR(255) NULL;"),
        new(136,  1, "CREATE INDEX IX_TMDB_Episode_TmdbSeasonID ON TMDB_Episode(TmdbSeasonID);"),
        new(136,  2, "CREATE INDEX IX_TMDB_Episode_TmdbShowID ON TMDB_Episode(TmdbShowID);"),
        new(137,  1, "ALTER TABLE TMDB_Episode ADD IsHidden int NOT NULL DEFAULT 0;"),
        new(137,  2, "ALTER TABLE TMDB_Season ADD HiddenEpisodeCount int NOT NULL DEFAULT 0;"),
        new(137,  3, "ALTER TABLE TMDB_Show ADD HiddenEpisodeCount int NOT NULL DEFAULT 0;"),
        new(137,  4, "ALTER TABLE TMDB_AlternateOrdering_Season ADD HiddenEpisodeCount int NOT NULL DEFAULT 0;"),
        new(137,  5, "ALTER TABLE TMDB_AlternateOrdering ADD HiddenEpisodeCount int NOT NULL DEFAULT 0;"),
        new(138,  1, "ALTER TABLE TMDB_Person ALTER COLUMN CreatedAt datetime2;"),
        new(138,  2, "ALTER TABLE TMDB_Person ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138,  3, "ALTER TABLE TMDB_Movie ALTER COLUMN CreatedAt datetime2;"),
        new(138,  4, "ALTER TABLE TMDB_Movie ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138,  5, "ALTER TABLE TMDB_Show ALTER COLUMN CreatedAt datetime2;"),
        new(138,  6, "ALTER TABLE TMDB_Show ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138,  7, "ALTER TABLE TMDB_Season ALTER COLUMN CreatedAt datetime2;"),
        new(138,  8, "ALTER TABLE TMDB_Season ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138,  9, "ALTER TABLE TMDB_Episode ALTER COLUMN CreatedAt datetime2;"),
        new(138, 10, "ALTER TABLE TMDB_Episode ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138, 11, "ALTER TABLE TMDB_AlternateOrdering ALTER COLUMN CreatedAt datetime2;"),
        new(138, 12, "ALTER TABLE TMDB_AlternateOrdering ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138, 13, "ALTER TABLE TMDB_AlternateOrdering_Season ALTER COLUMN CreatedAt datetime2;"),
        new(138, 14, "ALTER TABLE TMDB_AlternateOrdering_Season ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138, 15, "ALTER TABLE TMDB_AlternateOrdering_Episode ALTER COLUMN CreatedAt datetime2;"),
        new(138, 16, "ALTER TABLE TMDB_AlternateOrdering_Episode ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138, 17, "ALTER TABLE TMDB_Collection ALTER COLUMN CreatedAt datetime2;"),
        new(138, 18, "ALTER TABLE TMDB_Collection ALTER COLUMN LastUpdatedAt datetime2;"),
        new(138, 19, DropDefaultOnCreatorLastUpdatedAt),
        new(138, 20, "ALTER TABLE AniDB_Creator ALTER COLUMN LastUpdatedAt datetime2;"),
        new(139,  1, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbAnimeID ON CrossRef_AniDB_TMDB_Episode(AnidbAnimeID);"),
        new(139,  2, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbAnimeID_TmdbShowID ON CrossRef_AniDB_TMDB_Episode(AnidbAnimeID, TmdbShowID);"),
        new(139,  3, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbEpisodeID ON CrossRef_AniDB_TMDB_Episode(AnidbEpisodeID);"),
        new(139,  4, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_AnidbEpisodeID_TmdbEpisodeID ON CrossRef_AniDB_TMDB_Episode(AnidbEpisodeID, TmdbEpisodeID);"),
        new(139,  5, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_TmdbEpisodeID ON CrossRef_AniDB_TMDB_Episode(TmdbEpisodeID);"),
        new(139,  6, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Episode_TmdbShowID ON CrossRef_AniDB_TMDB_Episode(TmdbShowID);"),
        new(139,  7, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_AnidbAnimeID ON CrossRef_AniDB_TMDB_Movie(AnidbAnimeID);"),
        new(139,  8, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_AnidbEpisodeID ON CrossRef_AniDB_TMDB_Movie(AnidbEpisodeID);"),
        new(139,  9, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_AnidbEpisodeID_TmdbMovieID ON CrossRef_AniDB_TMDB_Movie(AnidbEpisodeID, TmdbMovieID);"),
        new(139, 10, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Movie_TmdbMovieID ON CrossRef_AniDB_TMDB_Movie(TmdbMovieID);"),
        new(139, 11, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Show_AnidbAnimeID ON CrossRef_AniDB_TMDB_Show(AnidbAnimeID);"),
        new(139, 12, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Show_AnidbAnimeID_TmdbShowID ON CrossRef_AniDB_TMDB_Show(AnidbAnimeID, TmdbShowID);"),
        new(139, 13, "CREATE INDEX IX_CrossRef_AniDB_TMDB_Show_TmdbShowID ON CrossRef_AniDB_TMDB_Show(TmdbShowID);"),
        new(139, 14, "CREATE UNIQUE INDEX UIX_TMDB_AlternateOrdering_Season_TmdbEpisodeGroupID ON TMDB_AlternateOrdering_Season(TmdbEpisodeGroupID);"),
        new(139, 15, "CREATE INDEX IX_TMDB_AlternateOrdering_Season_TmdbEpisodeGroupCollectionID ON TMDB_AlternateOrdering_Season(TmdbEpisodeGroupCollectionID);"),
        new(139, 16, "CREATE INDEX IX_TMDB_AlternateOrdering_Season_TmdbShowID ON TMDB_AlternateOrdering_Season(TmdbShowID);"),
        new(139, 17, "CREATE UNIQUE INDEX UIX_TMDB_AlternateOrdering_TmdbEpisodeGroupCollectionID ON TMDB_AlternateOrdering(TmdbEpisodeGroupCollectionID);"),
        new(139, 18, "CREATE INDEX IX_TMDB_AlternateOrdering_TmdbEpisodeGroupCollectionID_TmdbShowID ON TMDB_AlternateOrdering(TmdbEpisodeGroupCollectionID, TmdbShowID);"),
        new(139, 19, "CREATE INDEX IX_TMDB_AlternateOrdering_TmdbShowID ON TMDB_AlternateOrdering(TmdbShowID);"),
        new(139, 20, "CREATE UNIQUE INDEX UIX_TMDB_Collection_TmdbCollectionID ON TMDB_Collection(TmdbCollectionID);"),
        new(139, 21, "CREATE INDEX IX_TMDB_Collection_Movie_TmdbCollectionID ON TMDB_Collection_Movie(TmdbCollectionID);"),
        new(139, 22, "CREATE INDEX IX_TMDB_Collection_Movie_TmdbMovieID ON TMDB_Collection_Movie(TmdbMovieID);"),
        new(139, 23, "CREATE INDEX IX_TMDB_Company_Entity_TmdbCompanyID ON TMDB_Company_Entity(TmdbCompanyID);"),
        new(139, 24, "CREATE INDEX IX_TMDB_Company_Entity_TmdbEntityType_TmdbEntityID ON TMDB_Company_Entity(TmdbEntityType, TmdbEntityID);"),
        new(139, 25, "CREATE INDEX IX_TMDB_Company_TmdbCompanyID ON TMDB_Company(TmdbCompanyID);"),
        new(139, 26, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbEpisodeID ON TMDB_Episode_Cast(TmdbEpisodeID);"),
        new(139, 27, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbPersonID ON TMDB_Episode_Cast(TmdbPersonID);"),
        new(139, 28, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbSeasonID ON TMDB_Episode_Cast(TmdbSeasonID);"),
        new(139, 29, "CREATE INDEX IX_TMDB_Episode_Cast_TmdbShowID ON TMDB_Episode_Cast(TmdbShowID);"),
        new(139, 30, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbEpisodeID ON TMDB_Episode_Crew(TmdbEpisodeID);"),
        new(139, 31, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbPersonID ON TMDB_Episode_Crew(TmdbPersonID);"),
        new(139, 32, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbSeasonID ON TMDB_Episode_Crew(TmdbSeasonID);"),
        new(139, 33, "CREATE INDEX IX_TMDB_Episode_Crew_TmdbShowID ON TMDB_Episode_Crew(TmdbShowID);"),
        new(139, 34, "CREATE INDEX IX_TMDB_Movie_Cast_TmdbMovieID ON TMDB_Movie_Cast(TmdbMovieID);"),
        new(139, 35, "CREATE INDEX IX_TMDB_Movie_Cast_TmdbPersonID ON TMDB_Movie_Cast(TmdbPersonID);"),
        new(139, 36, "CREATE INDEX IX_TMDB_Movie_Crew_TmdbMovieID ON TMDB_Movie_Crew(TmdbMovieID);"),
        new(139, 37, "CREATE INDEX IX_TMDB_Movie_Crew_TmdbPersonID ON TMDB_Movie_Crew(TmdbPersonID);"),
        new(139, 38, "CREATE UNIQUE INDEX UIX_TMDB_Movie_TmdbMovieID ON TMDB_Movie(TmdbMovieID);"),
        new(139, 39, "CREATE INDEX IX_TMDB_Movie_TmdbCollectionID ON TMDB_Movie(TmdbCollectionID);"),
        new(139, 40, "CREATE INDEX IX_TMDB_Person_TmdbPersonID ON TMDB_Person(TmdbPersonID);"),
        new(139, 41, "CREATE UNIQUE INDEX UIX_TMDB_Season_TmdbSeasonID ON TMDB_Season(TmdbSeasonID);"),
        new(139, 42, "CREATE INDEX IX_TMDB_Season_TmdbShowID ON TMDB_Season(TmdbShowID);"),
        new(139, 43, "CREATE UNIQUE INDEX UIX_TMDB_Network_TmdbNetworkID ON TMDB_Network(TmdbNetworkID);"),
        new(140,  1, "DROP TABLE IF EXISTS AnimeStaff;"),
        new(140,  2, "DROP TABLE IF EXISTS CrossRef_Anime_Staff;"),
        new(140,  3, "DROP TABLE IF EXISTS AniDB_Character;"),
        new(140,  4, "DROP TABLE IF EXISTS AniDB_Anime_Staff;"),
        new(140,  5, "DROP TABLE IF EXISTS AniDB_Anime_Character;"),
        new(140,  6, "DROP TABLE IF EXISTS AniDB_Character_Creator;"),
        // One character's name is 502 characters long, so 512 it is. Blame Gintama.
        new(140,  7, "CREATE TABLE AniDB_Character (AniDB_CharacterID INT IDENTITY(1,1), CharacterID INT NOT NULL, Name NVARCHAR(512) NOT NULL, OriginalName NVARCHAR(512) NOT NULL, Description TEXT NOT NULL, ImagePath NVARCHAR(20) NOT NULL, Gender INT NOT NULL);"),
        new(140,  8, "CREATE TABLE AniDB_Anime_Staff (AniDB_Anime_StaffID INT IDENTITY(1,1), AnimeID INT NOT NULL, CreatorID INT NOT NULL, Role NVARCHAR(64) NOT NULL, RoleType INT NOT NULL, Ordering INT NOT NULL);"),
        new(140,  9, "CREATE TABLE AniDB_Anime_Character (AniDB_Anime_CharacterID INT IDENTITY(1,1), AnimeID INT NOT NULL, CharacterID INT NOT NULL, Appearance NVARCHAR(20) NOT NULL, AppearanceType INT NOT NULL, Ordering INT NOT NULL);"),
        new(140, 10, "CREATE TABLE AniDB_Anime_Character_Creator (AniDB_Anime_Character_CreatorID INT IDENTITY(1,1), AnimeID INT NOT NULL, CharacterID INT NOT NULL, CreatorID INT NOT NULL, Ordering INT NOT NULL);"),
        new(140, 11, "CREATE INDEX IX_AniDB_Anime_Staff_CreatorID ON AniDB_Anime_Staff(CreatorID);"),
        new(140, 12),
        new(141,  1, "ALTER TABLE AniDB_Character ADD Type int NOT NULL DEFAULT 0;"),
        new(141,  2, "ALTER TABLE AniDB_Character ADD LastUpdated datetime2 NOT NULL DEFAULT '1970-01-01 00:00:00';"),
        new(141,  3, DatabaseFixes.RecreateAnimeCharactersAndCreators),
        new(142,  1, "CREATE TABLE TMDB_Image_Entity (TMDB_Image_EntityID INT IDENTITY(1,1), TmdbEntityID INT NULL, TmdbEntityType INT NOT NULL, ImageType INT NOT NULL, RemoteFileName NVARCHAR(128) NOT NULL, Ordering INT NOT NULL, ReleasedAt DATE NULL);"),
        new(142,  2, "ALTER TABLE TMDB_Image DROP COLUMN TmdbMovieID;"),
        new(142,  3, "ALTER TABLE TMDB_Image DROP COLUMN TmdbEpisodeID;"),
        new(142,  4, "ALTER TABLE TMDB_Image DROP COLUMN TmdbSeasonID;"),
        new(142,  5, "ALTER TABLE TMDB_Image DROP COLUMN TmdbShowID;"),
        new(142,  6, "ALTER TABLE TMDB_Image DROP COLUMN TmdbCollectionID;"),
        new(142,  7, "ALTER TABLE TMDB_Image DROP COLUMN TmdbNetworkID;"),
        new(142,  8, "ALTER TABLE TMDB_Image DROP COLUMN TmdbCompanyID;"),
        new(142,  9, "ALTER TABLE TMDB_Image DROP COLUMN TmdbPersonID;"),
        new(142, 10, "ALTER TABLE TMDB_Image DROP COLUMN ForeignType;"),
        new(142, 11, "ALTER TABLE TMDB_Image DROP COLUMN ImageType;"),
        new(142, 12),
        new(143,  1, "ALTER TABLE TMDB_Season ADD PosterPath NVARCHAR(64) NULL DEFAULT NULL;"),
        new(143,  2, "ALTER TABLE TMDB_Episode ADD ThumbnailPath NVARCHAR(64) NULL DEFAULT NULL;"),
        new(144,  1),
        new(144,  2, DatabaseFixes.MoveTmdbImagesOnDisc),
        new(145,  1, "DROP TABLE IF EXISTS DuplicateFile;"),
        new(145,  2, "DROP TABLE IF EXISTS AnimeCharacter;"),
        new(146,  1, DropDefaultOnTMDBShowMovieKeywords),
        new(146,  2, "ALTER TABLE TMDB_Show ALTER COLUMN Keywords NVARCHAR(MAX) NULL;"),
        new(146,  3, "ALTER TABLE TMDB_Movie ALTER COLUMN Keywords NVARCHAR(MAX) NULL;"),
        new(147,  1, "EXEC sp_rename 'Tmdb_Show_Network', 'TMDB_Show_Network';"),
        new(148,  1, "ALTER TABLE CrossRef_AniDB_TMDB_Movie ADD MatchRating int NOT NULL DEFAULT 1;"),
        new(148,  2, "UPDATE CrossRef_AniDB_TMDB_Movie SET MatchRating = 5 WHERE Source = 0;"),
        new(148,  3, "ALTER TABLE CrossRef_AniDB_TMDB_Movie DROP COLUMN Source;"),
        new(148,  4, "ALTER TABLE CrossRef_AniDB_TMDB_Show ADD MatchRating int NOT NULL DEFAULT 1;"),
        new(148,  5, "UPDATE CrossRef_AniDB_TMDB_Show SET MatchRating = 5 WHERE Source = 0;"),
        new(148,  6, "ALTER TABLE CrossRef_AniDB_TMDB_Show DROP COLUMN Source;"),
        new(149,  1, "DROP TABLE IF EXISTS CrossRef_AniDB_Trakt_Episode;"),
        new(149,  2, "DROP TABLE IF EXISTS CrossRef_AniDB_TraktV2;"),
        new(149,  3, "DROP TABLE IF EXISTS Trakt_Episode;"),
        new(149,  4, "DROP TABLE IF EXISTS Trakt_Show;"),
        new(149,  5, "DROP TABLE IF EXISTS Trakt_Season;"),
        new(149,  6, DatabaseFixes.ClearQuartzQueue),
        new(150,  1, "CREATE TABLE StoredReleaseInfo (StoredReleaseInfoID INT IDENTITY(1,1), ED2K NVARCHAR(40) NOT NULL, FileSize BIGINT NOT NULL, ID NVARCHAR(128), ProviderName NVARCHAR(128) NOT NULL, ReleaseURI NVARCHAR(1024), Version INT NOT NULL, ProvidedFileSize BIGINT, Comment NVARCHAR(1024), OriginalFilename NVARCHAR(1024), IsCensored INT, IsChaptered INT, IsCreditless INT, IsCorrupted INT NOT NULL, Source INT NOT NULL, GroupID NVARCHAR(128), GroupSource NVARCHAR(128), GroupName NVARCHAR(128), GroupShortName NVARCHAR(128), Hashes TEXT NULL, AudioLanguages NVARCHAR(512), SubtitleLanguages NVARCHAR(512), CrossReferences TEXT NOT NULL, Metadata TEXT NULL, ReleasedAt DATE, LastUpdatedAt DATETIME2 NOT NULL, CreatedAt DATETIME2 NOT NULL);"),
        new(150,  2, "CREATE TABLE StoredReleaseInfo_MatchAttempt (StoredReleaseInfo_MatchAttemptID INT IDENTITY(1,1), AttemptProviderNames NVARCHAR(1024) NOT NULL, ProviderName NVARCHAR(128), ProviderID NVARCHAR(40), ED2K NVARCHAR(40) NOT NULL, FileSize BIGINT NOT NULL, AttemptStartedAt DATETIME2 NOT NULL, AttemptEndedAt DATETIME2 NOT NULL);"),
        new(150,  3, "CREATE TABLE VideoLocal_HashDigest (VideoLocal_HashDigestID INT IDENTITY(1,1), VideoLocalID INT NOT NULL, Type NVARCHAR(32) NOT NULL, Value TEXT NOT NULL, Metadata TEXT);"),
        new(150,  4, DatabaseFixes.MoveAnidbFileDataToReleaseInfoFormat),
        new(150,  5, "ALTER TABLE ImportFolder DROP COLUMN ImportFolderType;"),
        new(150,  6, "ALTER TABLE VideoLocal_Place DROP COLUMN ImportFolderType;"),
        new(151,  1, "CREATE TABLE StoredRelocationPipe (StoredRelocationPipeID INT IDENTITY(1,1), ProviderID NVARCHAR(40) NOT NULL, Name NVARCHAR(128) NOT NULL, Configuration NVARCHAR(MAX));"),
        new(151,  2, "CREATE INDEX IX_StoredRelocationPipe_ProviderID ON StoredRelocationPipe(ProviderID);"),
        new(151,  3, "CREATE INDEX IX_StoredRelocationPipe_Name ON StoredRelocationPipe(Name);"),
        new(151,  4, DatabaseFixes.MigrateRenamers),
        new(151,  5, "DROP TABLE IF EXISTS CrossRef_AniDB_Trakt_Episode;"),
        new(151,  6, "DROP TABLE IF EXISTS AniDB_Recommendation;"),
        new(151,  7, "UPDATE CrossRef_AniDB_TMDB_Show SET MatchRating = 0 WHERE MatchRating = 6;"),
        new(151,  8, "UPDATE CrossRef_AniDB_TMDB_Episode SET MatchRating = 0 WHERE MatchRating = 6;"),
        new(151,  9, "UPDATE CrossRef_AniDB_TMDB_Movie SET MatchRating = 0 WHERE MatchRating = 6;"),
        new(151, 10, "ALTER TABLE AnimeSeries_User ADD AbsoluteUserRating INT;"),
        new(151, 11, "ALTER TABLE AnimeSeries_User ADD UserRatingVoteType INT;"),
        new(151, 12, "ALTER TABLE AnimeSeries_User ADD IsFavorite INT NOT NULL DEFAULT 0;"),
        new(151, 13, "ALTER TABLE AnimeSeries_User ADD LastVideoUpdate datetime2;"),
        new(151, 14, "ALTER TABLE AnimeSeries_User ADD LastUpdated datetime2 NOT NULL DEFAULT '0001-01-01 00:00:00';"),
        new(151, 15, "ALTER TABLE AnimeSeries_User ADD UserTags TEXT NOT NULL DEFAULT '';"),
        new(151, 16, "ALTER TABLE AnimeEpisode_User ADD AbsoluteUserRating INT;"),
        new(151, 17, "ALTER TABLE AnimeEpisode_User ADD IsFavorite INT NOT NULL DEFAULT 0;"),
        new(151, 18, "ALTER TABLE AnimeEpisode_User ADD LastUpdated datetime2 NOT NULL DEFAULT '0001-01-01 00:00:00';"),
        new(151, 19, "ALTER TABLE AnimeEpisode_User ADD UserTags TEXT NOT NULL DEFAULT '';"),
        new(151, 20),
        new(151, 21, DatabaseFixes.RefreshAnimeSeriesUserStats),
        new(151, 22, "ALTER TABLE TMDB_Person ADD LastOrphanedAt DATETIME2;"),
        new(151, 23, "ALTER TABLE TMDB_Network ADD LastOrphanedAt DATETIME2;"),
        new(152,  1, "DELETE FROM AnimeSeries_User WHERE AbsoluteUserRating = 0;"),
        new(152,  2, "DELETE FROM AnimeEpisode_User WHERE AbsoluteUserRating = 0;"),
        new(153,  1, "ALTER TABLE AnimeEpisode_User ALTER COLUMN WatchedDate datetime2 NULL;"),
        new(153,  2, "ALTER TABLE AnimeGroup_User ALTER COLUMN WatchedDate datetime2 NULL;"),
        new(153,  3, "ALTER TABLE AnimeSeries_User ALTER COLUMN WatchedDate datetime2 NULL;"),
        new(153,  4, DropLastEpisodeUpdateDefaultOnAnimeSeries_User),
        new(153,  5, "ALTER TABLE AnimeSeries_User ALTER COLUMN LastEpisodeUpdate datetime2 NULL;"),
        new(153,  6, "ALTER TABLE AnimeSeries_User ADD DEFAULT NULL FOR LastEpisodeUpdate;"),
        new(154,  1, "ALTER TABLE CrossRef_AniDB_MAL DROP COLUMN MALTitle;"),
        new(154,  2, "ALTER TABLE CrossRef_AniDB_MAL DROP COLUMN StartEpisodeType;"),
        new(154,  3, "ALTER TABLE CrossRef_AniDB_MAL DROP COLUMN StartEpisodeNumber;"),
        new(154,  4, "ALTER TABLE CrossRef_AniDB_MAL DROP COLUMN CrossRefSource;"),
        new(154,  5, "ALTER TABLE AnimeGroup_User DROP COLUMN IsFave;"),
        new(154,  6),
        new(155,  1, "ALTER TABLE AniDB_Anime ALTER COLUMN AirDate datetime2 NULL;"),
        new(155,  2, "ALTER TABLE AniDB_Anime ALTER COLUMN EndDate datetime2 NULL;"),
        new(155,  3, "ALTER TABLE AniDB_Anime ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155,  4, "ALTER TABLE AniDB_Anime ALTER COLUMN DateTimeDescUpdated datetime2 NOT NULL;"),
        new(155,  5, "ALTER TABLE AniDB_Episode ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155,  6, "ALTER TABLE AnimeEpisode ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155,  7, "ALTER TABLE AnimeEpisode ALTER COLUMN DateTimeCreated datetime2 NOT NULL;"),
        new(155,  8, "ALTER TABLE AnimeSeries ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155,  9, "ALTER TABLE AnimeSeries ALTER COLUMN DateTimeCreated datetime2 NOT NULL;"),
        new(155, 10, "ALTER TABLE AnimeSeries ALTER COLUMN EpisodeAddedDate datetime2 NULL;"),
        new(155, 11, "ALTER TABLE AnimeGroup ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155, 12, "ALTER TABLE AnimeGroup ALTER COLUMN DateTimeCreated datetime2 NOT NULL;"),
        new(155, 13, "ALTER TABLE AnimeGroup ALTER COLUMN EpisodeAddedDate datetime2 NULL;"),
        new(155, 14, "ALTER TABLE FileNameHash ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155, 15, "ALTER TABLE ScheduledUpdate ALTER COLUMN LastUpdate datetime2 NOT NULL;"),
        new(155, 16, "ALTER TABLE VideoLocal ALTER COLUMN DateTimeUpdated datetime2 NOT NULL;"),
        new(155, 17, "ALTER TABLE VideoLocal_User ALTER COLUMN WatchedDate datetime2 NULL;"),
        new(155, 17, "ALTER TABLE VideoLocal_User ALTER COLUMN LastUpdated datetime2 NOT NULL DEFAULT CURRENT_TIMESTAMP;"),
        new(156,  1, "ALTER TABLE StoredRelocationPipe ADD temp [VARBINARY] (MAX) NULL;"),
        new(156,  2, "UPDATE StoredRelocationPipe SET temp = CAST(Configuration AS VARBINARY(MAX));"),
        new(156,  3, "ALTER TABLE StoredRelocationPipe DROP COLUMN Configuration;"),
        new(156,  4, "EXEC sp_rename 'StoredRelocationPipe.temp', 'Configuration', 'COLUMN';"),
        new(157,  1, @"CREATE TABLE ShokoImage (ID UNIQUEIDENTIFIER NOT NULL, LocalID INT NOT NULL, PrimaryID UNIQUEIDENTIFIER NOT NULL, Source TINYINT NOT NULL, ResourceID NVARCHAR(128) NOT NULL, LanguageCode NVARCHAR(8), CountryCode NVARCHAR(8), Width INT, Height INT, ContentType NVARCHAR(64) NOT NULL, DownloadAttempts TINYINT NOT NULL DEFAULT 0, CreatedAt DATETIME2 NOT NULL, LastUpdatedAt DATETIME2 NOT NULL, PRIMARY KEY (ID));"),
        new(157,  2, @"CREATE TABLE ShokoImage_Entity (ID INT IDENTITY(1,1) NOT NULL, ImageID UNIQUEIDENTIFIER NOT NULL, PrimaryImageID UNIQUEIDENTIFIER NOT NULL, ImageType TINYINT NOT NULL, ImageSource TINYINT NOT NULL, EntitySource TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, EntitySeasonNumber INT, EntityEpisodeNumber INT, EntityReleasedAt DATE, IsEnabled BIT NOT NULL DEFAULT 1, IsDesired BIT NOT NULL DEFAULT 1, IsPreferred BIT NOT NULL DEFAULT 0, Ordering INT NOT NULL DEFAULT 0, Rating decimal(6,2) NULL, RatingVotes INT NULL, Source TINYINT NOT NULL, CreatedAt DATETIME2 NOT NULL, LastUpdatedAt DATETIME2 NOT NULL);"),
        new(157,  3, DatabaseFixes.MigrateToUnifiedImages),
        new(157,  4, DatabaseFixes.ScheduleTmdbImageUpdates),
        new(158,  1, DatabaseFixes.MigrateAnidbVotes),
        new(158,  2, "DROP TABLE IF EXISTS CrossRef_AniDB_TvDBV2;"),
        new(159,  1, "ALTER TABLE JMMUser DROP COLUMN IsTraktUser;"),
        new(160,  1, "CREATE TABLE StoredRelocationPreset (StoredRelocationPresetID INT IDENTITY(1,1), ProviderID NVARCHAR(40) NOT NULL, Name NVARCHAR(128) NOT NULL, Configuration VARBINARY(MAX), IsDefault BIT NOT NULL DEFAULT 0);"),
        new(160,  2, "CREATE INDEX IX_StoredRelocationPreset_ProviderID ON StoredRelocationPreset(ProviderID);"),
        new(160,  3, "CREATE INDEX IX_StoredRelocationPreset_Name ON StoredRelocationPreset(Name);"),
        new(160,  4, "SET IDENTITY_INSERT StoredRelocationPreset ON; INSERT INTO StoredRelocationPreset (StoredRelocationPresetID, ProviderID, Name, Configuration, IsDefault) SELECT StoredRelocationPipeID, ProviderID, Name, Configuration, 0 FROM StoredRelocationPipe; SET IDENTITY_INSERT StoredRelocationPreset OFF;"),
        new(160,  5, "DROP TABLE StoredRelocationPipe;"),
        new(160,  6, DatabaseFixes.SetDefaultRenamer),
        new(161,  1),
        new(162,  1, "ALTER TABLE VideoLocal_User ADD LastVideoStreamIndex int NULL;"),
        new(162,  2, "ALTER TABLE VideoLocal_User ADD LastAudioStreamIndex int NULL;"),
        new(162,  3, "ALTER TABLE VideoLocal_User ADD LastSubtitleStreamIndex int NULL;"),
        new(162,  4, "ALTER TABLE VideoLocal_User ADD ClientData nvarchar(max) NULL;"),
        new(163,  1, "UPDATE VideoLocal SET Hash = UPPER(Hash)"),
        new(163,  2, "UPDATE VideoLocal_HashDigest SET Type = UPPER(Type)"),
        new(163,  3, "UPDATE VideoLocal_HashDigest SET Value = UPPER(CAST(Value AS NVARCHAR(MAX))) WHERE Type IN ('ED2K', 'CRC32', 'MD5', 'SHA1', 'SHA256', 'SHA512')"),
        new(163,  4, "UPDATE CrossRef_File_Episode SET Hash = UPPER(Hash) WHERE Hash IS NOT NULL"),
        new(163,  5, "UPDATE FileNameHash SET Hash = UPPER(Hash)"),
        new(163,  6, "UPDATE StoredReleaseInfo SET ED2K = UPPER(ED2K)"),
        new(163,  7, "UPDATE StoredReleaseInfo_MatchAttempt SET ED2K = UPPER(ED2K)"),
        new(164,  1, "ALTER TABLE StoredReleaseInfo_MatchAttempt ADD AttemptCount INT NOT NULL DEFAULT 1"),
        new(165,  1, "ALTER TABLE StoredReleaseInfo ADD IsPublic BIT NULL"),
        new(165,  2, "ALTER TABLE StoredReleaseInfo ADD PreventRescan BIT NOT NULL DEFAULT 0"),
        new(165,  3, "UPDATE StoredReleaseInfo SET IsPublic = 1 WHERE ProviderName = 'AniDB' OR ProviderName LIKE 'AniDB+%' OR ProviderName LIKE '%+AniDB' OR ProviderName LIKE '%+AniDB+%'"),
        new(166,  1, "IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VideoLocal_Hash' AND object_id = OBJECT_ID('VideoLocal')) DROP INDEX IX_VideoLocal_Hash ON VideoLocal; IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UIX_VideoLocal_Hash' AND object_id = OBJECT_ID('VideoLocal')) DROP INDEX UIX_VideoLocal_Hash ON VideoLocal;"),
        new(166,  2, "ALTER TABLE VideoLocal ALTER COLUMN Hash varchar(50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166,  3, "CREATE INDEX IX_VideoLocal_Hash ON VideoLocal(Hash);"),
        new(166,  4, "ALTER TABLE VideoLocal_Place ALTER COLUMN FilePath nvarchar(MAX) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166,  5, "ALTER TABLE ImportFolder ALTER COLUMN ImportFolderLocation nvarchar(MAX) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166,  6, "ALTER TABLE AuthTokens ALTER COLUMN Token nvarchar(MAX) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166,  7, "IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UIX_FileNameHash' AND object_id = OBJECT_ID('FileNameHash')) DROP INDEX UIX_FileNameHash ON FileNameHash;"),
        new(166,  8, "ALTER TABLE FileNameHash ALTER COLUMN Hash varchar(50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166,  9, "ALTER TABLE FileNameHash ALTER COLUMN FileName nvarchar(500) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166, 10, "CREATE UNIQUE INDEX UIX_FileNameHash ON FileNameHash(FileName, FileSize, Hash);"),
        new(166, 11, "IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UIX_CrossRef_File_Episode_Hash_EpisodeID' AND object_id = OBJECT_ID('CrossRef_File_Episode')) DROP INDEX UIX_CrossRef_File_Episode_Hash_EpisodeID ON CrossRef_File_Episode;"),
        new(166, 12, "ALTER TABLE CrossRef_File_Episode ALTER COLUMN Hash varchar(50) COLLATE SQL_Latin1_General_CP1_CS_AS NULL"),
        new(166, 13, "ALTER TABLE CrossRef_File_Episode ALTER COLUMN FileName nvarchar(500) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166, 14, "CREATE UNIQUE INDEX UIX_CrossRef_File_Episode_Hash_EpisodeID ON CrossRef_File_Episode(Hash, EpisodeID);"),
        new(166, 15, "ALTER TABLE StoredReleaseInfo ALTER COLUMN ED2K NVARCHAR(40) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166, 16, "ALTER TABLE StoredReleaseInfo ALTER COLUMN ReleaseURI NVARCHAR(1024) COLLATE SQL_Latin1_General_CP1_CS_AS NULL"),
        new(166, 17, "ALTER TABLE StoredReleaseInfo_MatchAttempt ALTER COLUMN ED2K NVARCHAR(40) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166, 18, "ALTER TABLE VideoLocal_HashDigest ALTER COLUMN Type NVARCHAR(32) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(166, 19, "ALTER TABLE VideoLocal_HashDigest ALTER COLUMN Value NVARCHAR(MAX) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL"),
        new(167,  1, "ALTER TABLE AniDB_Anime ADD AirDate_new varchar(10) NULL"),
        new(167,  2, "ALTER TABLE AniDB_Anime ADD EndDate_new varchar(10) NULL"),
        new(167,  3, "UPDATE AniDB_Anime SET AirDate_new = CONVERT(varchar(10), AirDate, 120), EndDate_new = CONVERT(varchar(10), EndDate, 120)"),
        new(167,  4, "ALTER TABLE AniDB_Anime DROP COLUMN AirDate; ALTER TABLE AniDB_Anime DROP COLUMN EndDate"),
        new(167,  5, "EXEC sp_rename 'AniDB_Anime.AirDate_new', 'AirDate', 'COLUMN'"),
        new(167,  6, "EXEC sp_rename 'AniDB_Anime.EndDate_new', 'EndDate', 'COLUMN'"),
        new(168,  1, "ALTER TABLE AuthTokens ADD ExpiresAt datetime2 NULL"),
        new(169,  1, "UPDATE ShokoImage_Entity SET PrimaryImageID = ImageID WHERE PrimaryImageID IS NULL OR PrimaryImageID = '00000000-0000-0000-0000-000000000000'"),
        new(170,  1, "ALTER TABLE AnimeGroup_User ADD UserTags nvarchar(max) NULL"),
        new(170,  2, "ALTER TABLE AnimeGroup_User ADD LastUpdated datetime2 NULL"),
        new(171,  1, "ALTER TABLE StoredReleaseInfo_MatchAttempt ADD IsCompleted BIT NOT NULL DEFAULT 0"),
        new(171,  2, "UPDATE StoredReleaseInfo_MatchAttempt SET IsCompleted = 1 WHERE ProviderID IS NOT NULL OR AttemptStartedAt != AttemptEndedAt"),
        new(171,  3, "ALTER TABLE StoredReleaseInfo ADD DeferToNext BIT NOT NULL DEFAULT 0"),
        new(172,  1, "IF (SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()) < 130 BEGIN DECLARE @db NVARCHAR(128) = QUOTENAME(DB_NAME()); EXEC('ALTER DATABASE ' + @db + ' SET COMPATIBILITY_LEVEL = 130') END"),
        new(172,  2, """
                     UPDATE sri
                     SET CrossReferences = (
                         SELECT
                             JSON_QUERY(
                                 '{"AniDB_Episode":"' + JSON_VALUE(x.value, '$.AnidbEpisodeID') + '"' +
                                 CASE
                                     WHEN ISNULL(TRY_CAST(JSON_VALUE(x.value, '$.AnidbAnimeID') AS int), 0) > 0
                                     THEN ',"AniDB_Anime":"' + JSON_VALUE(x.value, '$.AnidbAnimeID') + '"'
                                     ELSE ''
                                 END + '}'
                             ) AS ProviderIDs,
                             CAST(JSON_VALUE(x.value, '$.PercentageStart') AS int) AS PercentageStart,
                             CAST(JSON_VALUE(x.value, '$.PercentageEnd') AS int) AS PercentageEnd
                         FROM OPENJSON(sri.CrossReferences) AS x
                         FOR JSON PATH
                     )
                     FROM StoredReleaseInfo sri
                     WHERE sri.CrossReferences LIKE '%AnidbEpisodeID%'
                     """),
        new(173,  1, "ALTER TABLE CrossRef_File_Episode DROP COLUMN FileName;"),
        new(174,  1, "CREATE INDEX IX_CrossRef_File_Episode_EpisodeID ON CrossRef_File_Episode(EpisodeID);"),
        new(174,  2, "CREATE INDEX IX_AniDB_Episode_EpisodeType_AirDate ON AniDB_Episode(EpisodeType, AirDate);"),
        new(174,  3, "CREATE INDEX IX_AnimeEpisode_IsHidden_AniDB_EpisodeID ON AnimeEpisode(IsHidden, AniDB_EpisodeID);"),
        new(174,  4, "CREATE INDEX IX_StoredReleaseInfo_ED2K ON StoredReleaseInfo(ED2K);"),
        new(174,  5, "CREATE INDEX IX_AniDB_Episode_AnimeID_EpisodeType ON AniDB_Episode(AnimeID, EpisodeType);"),
        new(175,  1, "ALTER TABLE ShokoImage ADD IsAvailable BIT NOT NULL DEFAULT 0;"),
        new(175,  2),
        new(176,  1, "ALTER TABLE TMDB_Person ADD ImdbPersonID NVARCHAR(12) NULL DEFAULT NULL;"),
        new(177,  1, "ALTER TABLE AniDB_Anime_Relation ADD Verified BIT NOT NULL DEFAULT 1;"),
        new(177,  2, "UPDATE AniDB_Anime_Relation SET Verified = 0 WHERE RelationType IN ('alternative setting', 'alternative version');"),
        new(178,  1, "ALTER TABLE TMDB_Show ALTER COLUMN Genres NVARCHAR(MAX) NOT NULL;"),
        new(178,  2, "ALTER TABLE TMDB_Movie ALTER COLUMN Genres NVARCHAR(MAX) NOT NULL;"),
        // Re-run of the 172.2 CrossReferences fixup: some databases still carry
        // StoredReleaseInfo rows in the legacy flat shape (e.g. restored from a
        // backup taken before 172.2 first ran), which desync AnidbEpisodeID from
        // the ProviderIDs-based lookup every current reader expects.
        new(179,  1, """
                     UPDATE sri
                     SET CrossReferences = (
                         SELECT
                             JSON_QUERY(
                                 '{"AniDB_Episode":"' + JSON_VALUE(x.value, '$.AnidbEpisodeID') + '"' +
                                 CASE
                                     WHEN ISNULL(TRY_CAST(JSON_VALUE(x.value, '$.AnidbAnimeID') AS int), 0) > 0
                                     THEN ',"AniDB_Anime":"' + JSON_VALUE(x.value, '$.AnidbAnimeID') + '"'
                                     ELSE ''
                                 END + '}'
                             ) AS ProviderIDs,
                             CAST(JSON_VALUE(x.value, '$.PercentageStart') AS int) AS PercentageStart,
                             CAST(JSON_VALUE(x.value, '$.PercentageEnd') AS int) AS PercentageEnd
                         FROM OPENJSON(sri.CrossReferences) AS x
                         FOR JSON PATH
                     )
                     FROM StoredReleaseInfo sri
                     WHERE sri.CrossReferences LIKE '%AnidbEpisodeID%'
                     """),
        // These tables were created without a primary key on SQL Server only — SQLite and MySQL
        // both declare PRIMARY KEY on the identity column already. Left as heaps, they force RID
        // lookups instead of clustered-key seeks for every query on the ID column; confirmed via
        // sys.dm_db_missing_index_details against a live instance (TMDB_Episode_Cast/TMDB_Episode
        // alone accounted for the two highest-impact missing-index entries).
        new(180,  1, "ALTER TABLE AniDB_Anime_Character ADD CONSTRAINT PK_AniDB_Anime_Character PRIMARY KEY CLUSTERED (AniDB_Anime_CharacterID);"),
        new(180,  2, "ALTER TABLE AniDB_Anime_Character_Creator ADD CONSTRAINT PK_AniDB_Anime_Character_Creator PRIMARY KEY CLUSTERED (AniDB_Anime_Character_CreatorID);"),
        new(180,  3, "ALTER TABLE AniDB_Anime_Staff ADD CONSTRAINT PK_AniDB_Anime_Staff PRIMARY KEY CLUSTERED (AniDB_Anime_StaffID);"),
        new(180,  4, "ALTER TABLE AniDB_AnimeUpdate ADD CONSTRAINT PK_AniDB_AnimeUpdate PRIMARY KEY CLUSTERED (AniDB_AnimeUpdateID);"),
        new(180,  5, "ALTER TABLE AniDB_Character ADD CONSTRAINT PK_AniDB_Character PRIMARY KEY CLUSTERED (AniDB_CharacterID);"),
        new(180,  6, "ALTER TABLE AniDB_Episode_Title ADD CONSTRAINT PK_AniDB_Episode_Title PRIMARY KEY CLUSTERED (AniDB_Episode_TitleID);"),
        new(180,  7, "ALTER TABLE AniDB_Message ADD CONSTRAINT PK_AniDB_Message PRIMARY KEY CLUSTERED (AniDB_MessageID);"),
        new(180,  8, "ALTER TABLE AniDB_NotifyQueue ADD CONSTRAINT PK_AniDB_NotifyQueue PRIMARY KEY CLUSTERED (AniDB_NotifyQueueID);"),
        new(180,  9, "ALTER TABLE CrossRef_AniDB_TMDB_Episode ADD CONSTRAINT PK_CrossRef_AniDB_TMDB_Episode PRIMARY KEY CLUSTERED (CrossRef_AniDB_TMDB_EpisodeID);"),
        new(180, 10, "ALTER TABLE CrossRef_AniDB_TMDB_Movie ADD CONSTRAINT PK_CrossRef_AniDB_TMDB_Movie PRIMARY KEY CLUSTERED (CrossRef_AniDB_TMDB_MovieID);"),
        new(180, 11, "ALTER TABLE CrossRef_AniDB_TMDB_Show ADD CONSTRAINT PK_CrossRef_AniDB_TMDB_Show PRIMARY KEY CLUSTERED (CrossRef_AniDB_TMDB_ShowID);"),
        new(180, 12, "ALTER TABLE FilterPreset ADD CONSTRAINT PK_FilterPreset PRIMARY KEY CLUSTERED (FilterPresetID);"),
        new(180, 13, "ALTER TABLE Scan ADD CONSTRAINT PK_Scan PRIMARY KEY CLUSTERED (ScanID);"),
        new(180, 14, "ALTER TABLE ScanFile ADD CONSTRAINT PK_ScanFile PRIMARY KEY CLUSTERED (ScanFileID);"),
        new(180, 15, "ALTER TABLE StoredReleaseInfo ADD CONSTRAINT PK_StoredReleaseInfo PRIMARY KEY CLUSTERED (StoredReleaseInfoID);"),
        new(180, 16, "ALTER TABLE StoredReleaseInfo_MatchAttempt ADD CONSTRAINT PK_StoredReleaseInfo_MatchAttempt PRIMARY KEY CLUSTERED (StoredReleaseInfo_MatchAttemptID);"),
        new(180, 17, "ALTER TABLE StoredRelocationPreset ADD CONSTRAINT PK_StoredRelocationPreset PRIMARY KEY CLUSTERED (StoredRelocationPresetID);"),
        new(180, 18, "ALTER TABLE TMDB_AlternateOrdering ADD CONSTRAINT PK_TMDB_AlternateOrdering PRIMARY KEY CLUSTERED (TMDB_AlternateOrderingID);"),
        new(180, 19, "ALTER TABLE TMDB_AlternateOrdering_Episode ADD CONSTRAINT PK_TMDB_AlternateOrdering_Episode PRIMARY KEY CLUSTERED (TMDB_AlternateOrdering_EpisodeID);"),
        new(180, 20, "ALTER TABLE TMDB_AlternateOrdering_Season ADD CONSTRAINT PK_TMDB_AlternateOrdering_Season PRIMARY KEY CLUSTERED (TMDB_AlternateOrdering_SeasonID);"),
        new(180, 21, "ALTER TABLE TMDB_Collection ADD CONSTRAINT PK_TMDB_Collection PRIMARY KEY CLUSTERED (TMDB_CollectionID);"),
        new(180, 22, "ALTER TABLE TMDB_Collection_Movie ADD CONSTRAINT PK_TMDB_Collection_Movie PRIMARY KEY CLUSTERED (TMDB_Collection_MovieID);"),
        new(180, 23, "ALTER TABLE TMDB_Company ADD CONSTRAINT PK_TMDB_Company PRIMARY KEY CLUSTERED (TMDB_CompanyID);"),
        new(180, 24, "ALTER TABLE TMDB_Company_Entity ADD CONSTRAINT PK_TMDB_Company_Entity PRIMARY KEY CLUSTERED (TMDB_Company_EntityID);"),
        new(180, 25, "ALTER TABLE TMDB_Episode ADD CONSTRAINT PK_TMDB_Episode PRIMARY KEY CLUSTERED (TMDB_EpisodeID);"),
        new(180, 26, "ALTER TABLE TMDB_Episode_Cast ADD CONSTRAINT PK_TMDB_Episode_Cast PRIMARY KEY CLUSTERED (TMDB_Episode_CastID);"),
        new(180, 27, "ALTER TABLE TMDB_Episode_Crew ADD CONSTRAINT PK_TMDB_Episode_Crew PRIMARY KEY CLUSTERED (TMDB_Episode_CrewID);"),
        new(180, 28, "ALTER TABLE TMDB_Movie ADD CONSTRAINT PK_TMDB_Movie PRIMARY KEY CLUSTERED (TMDB_MovieID);"),
        new(180, 29, "ALTER TABLE TMDB_Movie_Cast ADD CONSTRAINT PK_TMDB_Movie_Cast PRIMARY KEY CLUSTERED (TMDB_Movie_CastID);"),
        new(180, 30, "ALTER TABLE TMDB_Movie_Crew ADD CONSTRAINT PK_TMDB_Movie_Crew PRIMARY KEY CLUSTERED (TMDB_Movie_CrewID);"),
        new(180, 31, "ALTER TABLE TMDB_Network ADD CONSTRAINT PK_TMDB_Network PRIMARY KEY CLUSTERED (TMDB_NetworkID);"),
        new(180, 32, "ALTER TABLE TMDB_Overview ADD CONSTRAINT PK_TMDB_Overview PRIMARY KEY CLUSTERED (TMDB_OverviewID);"),
        new(180, 33, "ALTER TABLE TMDB_Person ADD CONSTRAINT PK_TMDB_Person PRIMARY KEY CLUSTERED (TMDB_PersonID);"),
        new(180, 34, "ALTER TABLE TMDB_Season ADD CONSTRAINT PK_TMDB_Season PRIMARY KEY CLUSTERED (TMDB_SeasonID);"),
        new(180, 35, "ALTER TABLE TMDB_Show ADD CONSTRAINT PK_TMDB_Show PRIMARY KEY CLUSTERED (TMDB_ShowID);"),
        new(180, 36, "ALTER TABLE TMDB_Show_Network ADD CONSTRAINT PK_TMDB_Show_Network PRIMARY KEY CLUSTERED (TMDB_Show_NetworkID);"),
        new(180, 37, "ALTER TABLE TMDB_Title ADD CONSTRAINT PK_TMDB_Title PRIMARY KEY CLUSTERED (TMDB_TitleID);"),
        new(180, 38, "ALTER TABLE VideoLocal_HashDigest ADD CONSTRAINT PK_VideoLocal_HashDigest PRIMARY KEY CLUSTERED (VideoLocal_HashDigestID);"),
        new(181,  1, DropVideoLocalMylistID),
        // Seven tables were created before the version 180 sweep but missed by it, leaving them
        // without a primary key on SQL Server while SQLite and MySQL both declare one. Every one of
        // them keys off an IDENTITY column, so the values are already unique and non-null.
        // Five of them were since dropped by the 150.4 and 157.3 fixes, so on any database past
        // those the alter must be skipped rather than fail the whole patch run.
        new(182,  1, "IF OBJECT_ID(N'[dbo].[AniDB_Anime_PreferredImage]', 'U') IS NOT NULL ALTER TABLE AniDB_Anime_PreferredImage ADD CONSTRAINT PK_AniDB_Anime_PreferredImage PRIMARY KEY CLUSTERED (AniDB_Anime_PreferredImageID);"),
        new(182,  2, "IF OBJECT_ID(N'[dbo].[AniDB_Episode_PreferredImage]', 'U') IS NOT NULL ALTER TABLE AniDB_Episode_PreferredImage ADD CONSTRAINT PK_AniDB_Episode_PreferredImage PRIMARY KEY CLUSTERED (AniDB_Episode_PreferredImageID);"),
        new(182,  3, "IF OBJECT_ID(N'[dbo].[AniDB_FileUpdate]', 'U') IS NOT NULL ALTER TABLE AniDB_FileUpdate ADD CONSTRAINT PK_AniDB_FileUpdate PRIMARY KEY CLUSTERED (AniDB_FileUpdateID);"),
        new(182,  4, "ALTER TABLE AuthTokens ADD CONSTRAINT PK_AuthTokens PRIMARY KEY CLUSTERED (AuthID);"),
        new(182,  5, "ALTER TABLE ShokoImage_Entity ADD CONSTRAINT PK_ShokoImage_Entity PRIMARY KEY CLUSTERED (ID);"),
        new(182,  6, "IF OBJECT_ID(N'[dbo].[TMDB_Image]', 'U') IS NOT NULL ALTER TABLE TMDB_Image ADD CONSTRAINT PK_TMDB_Image PRIMARY KEY CLUSTERED (TMDB_ImageID);"),
        new(182,  7, "IF OBJECT_ID(N'[dbo].[TMDB_Image_Entity]', 'U') IS NOT NULL ALTER TABLE TMDB_Image_Entity ADD CONSTRAINT PK_TMDB_Image_Entity PRIMARY KEY CLUSTERED (TMDB_Image_EntityID);"),

        // These back non-nullable model properties, so a null could never have been read into one.
        // Rows are filled first, since a stored null would fail the alter.
        new(183,  1, "UPDATE AniDB_Creator SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE AniDB_Creator ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183,  2, "UPDATE AniDB_GroupStatus SET EpisodeRange = '' WHERE EpisodeRange IS NULL; ALTER TABLE AniDB_GroupStatus ALTER COLUMN EpisodeRange nvarchar(max) NOT NULL;"),
        new(183,  3, "UPDATE AniDB_GroupStatus SET GroupName = '' WHERE GroupName IS NULL; ALTER TABLE AniDB_GroupStatus ALTER COLUMN GroupName nvarchar(max) NOT NULL;"),
        new(183,  4, "UPDATE AniDB_GroupStatus SET Rating = 0 WHERE Rating IS NULL; ALTER TABLE AniDB_GroupStatus ALTER COLUMN Rating decimal(6, 2) NOT NULL;"),
        new(183,  5, "UPDATE AniDB_Message SET Body = '' WHERE Body IS NULL; ALTER TABLE AniDB_Message ALTER COLUMN Body nvarchar(max) NOT NULL;"),
        new(183,  6, "UPDATE AniDB_Message SET FromUserName = '' WHERE FromUserName IS NULL; ALTER TABLE AniDB_Message ALTER COLUMN FromUserName nvarchar(100) NOT NULL;"),
        new(183,  7, "UPDATE AniDB_Message SET Title = '' WHERE Title IS NULL; ALTER TABLE AniDB_Message ALTER COLUMN Title nvarchar(max) NOT NULL;"),
        new(183,  8, "UPDATE TMDB_AlternateOrdering SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_AlternateOrdering ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183,  9, "UPDATE TMDB_AlternateOrdering SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_AlternateOrdering ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 10, "UPDATE TMDB_AlternateOrdering_Episode SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_AlternateOrdering_Episode ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 11, "UPDATE TMDB_AlternateOrdering_Episode SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_AlternateOrdering_Episode ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 12, "UPDATE TMDB_AlternateOrdering_Season SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_AlternateOrdering_Season ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 13, "UPDATE TMDB_AlternateOrdering_Season SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_AlternateOrdering_Season ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 14, "UPDATE TMDB_Collection SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_Collection ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 15, "UPDATE TMDB_Collection SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_Collection ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 16, "UPDATE TMDB_Episode SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_Episode ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 17, "UPDATE TMDB_Episode SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_Episode ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 18, "UPDATE TMDB_Movie SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_Movie ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 19, "UPDATE TMDB_Movie SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_Movie ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 20, "UPDATE TMDB_Person SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_Person ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 21, "UPDATE TMDB_Person SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_Person ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 22, "UPDATE TMDB_Season SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_Season ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 23, "UPDATE TMDB_Season SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_Season ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),
        new(183, 24, "UPDATE TMDB_Show SET CreatedAt = '0001-01-01T00:00:00' WHERE CreatedAt IS NULL; ALTER TABLE TMDB_Show ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(183, 25, "UPDATE TMDB_Show SET LastUpdatedAt = '0001-01-01T00:00:00' WHERE LastUpdatedAt IS NULL; ALTER TABLE TMDB_Show ALTER COLUMN LastUpdatedAt datetime2 NOT NULL;"),

        // Widths MySQL already declares and SQL Server left at MAX. Nothing longer can have reached
        // these on MySQL, so the bound is what the data already is; each value is trimmed to it
        // first, since anything longer would fail the alter. Nullability and collation have to be
        // restated, because `ALTER COLUMN` drops whatever it does not name.
        new(184,  1, "UPDATE AniDB_Episode SET Rating = LEFT(Rating, 200) WHERE LEN(Rating) > 200; ALTER TABLE AniDB_Episode ALTER COLUMN Rating varchar(200) NOT NULL;"),
        new(184,  2, "UPDATE AniDB_Episode SET Votes = LEFT(Votes, 200) WHERE LEN(Votes) > 200; ALTER TABLE AniDB_Episode ALTER COLUMN Votes varchar(200) NOT NULL;"),
        new(184,  3, "UPDATE AnimeSeries SET DefaultAudioLanguage = LEFT(DefaultAudioLanguage, 50) WHERE LEN(DefaultAudioLanguage) > 50; ALTER TABLE AnimeSeries ALTER COLUMN DefaultAudioLanguage varchar(50) NULL;"),
        new(184,  4, "UPDATE AnimeSeries SET DefaultSubtitleLanguage = LEFT(DefaultSubtitleLanguage, 50) WHERE LEN(DefaultSubtitleLanguage) > 50; ALTER TABLE AnimeSeries ALTER COLUMN DefaultSubtitleLanguage varchar(50) NULL;"),
        new(184,  5, "UPDATE ImportFolder SET ImportFolderLocation = LEFT(ImportFolderLocation, 500) WHERE LEN(ImportFolderLocation) > 500; ALTER TABLE ImportFolder ALTER COLUMN ImportFolderLocation nvarchar(500) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL;"),
        new(184,  6, "UPDATE ImportFolder SET ImportFolderName = LEFT(ImportFolderName, 500) WHERE LEN(ImportFolderName) > 500; ALTER TABLE ImportFolder ALTER COLUMN ImportFolderName nvarchar(500) NOT NULL;"),
        new(184,  7, "UPDATE TMDB_Person SET PlaceOfBirth = LEFT(PlaceOfBirth, 128) WHERE LEN(PlaceOfBirth) > 128; ALTER TABLE TMDB_Person ALTER COLUMN PlaceOfBirth nvarchar(128) NULL;"),
        new(185,  1),
        new(185,  2),
        new(185,  3),
        new(185,  4),
        new(185,  5),
        new(185,  6),
        new(185,  7),
        new(185,  8),
        new(185,  9),
        new(185, 10),
        new(185, 11),
        new(185, 12),
        new(185, 13),
        new(185, 14),
        new(185, 15),
        new(185, 16),
        new(185, 17),
        new(185, 18),
        new(185, 19),
        new(185, 20),
        new(185, 21),
        new(185, 22),
        new(185, 23),
        new(185, 24),
        new(185, 25),
        new(185, 26),
        new(185, 27),
        new(185, 28),
        new(185, 29),
        new(185, 30),
        new(185, 31),
        new(185, 32),
        new(185, 33),
        new(185, 34),
        new(185, 35),
        new(185, 36),
        new(185, 37),
        new(185, 38),
        new(185, 39),
        new(185, 40),
        new(185, 41),
        new(186,  1, "CREATE TABLE AiringSchedule ( AiringScheduleID INT IDENTITY(1,1) NOT NULL, ProviderID NVARCHAR(40) NOT NULL, ProviderName NVARCHAR(128) NOT NULL, SeriesSource TINYINT NOT NULL, SeriesID NVARCHAR(64) NOT NULL, SeasonID NVARCHAR(64) NOT NULL, [Key] NVARCHAR(128) NOT NULL, ChannelID NVARCHAR(40) NULL, Tracks NVARCHAR(MAX) NOT NULL, FirstEpisodeNumber INT NULL, LastEpisodeNumber INT NULL, IsFinished BIT NOT NULL, TimeZoneID NVARCHAR(64) NULL, Url NVARCHAR(512) NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL, CONSTRAINT PK_AiringSchedule PRIMARY KEY CLUSTERED (AiringScheduleID) );"),
        new(186,  2, "CREATE TABLE EpisodeAiring ( EpisodeAiringID INT IDENTITY(1,1) NOT NULL, AiringScheduleID INT NOT NULL, [Key] NVARCHAR(128) NOT NULL, EpisodeSource TINYINT NOT NULL, EpisodeID NVARCHAR(64) NOT NULL, Url NVARCHAR(512) NULL, AiredAt DATETIME NULL, OriginalAiredAt DATETIME NULL, IsDelayed BIT NOT NULL, LinkedToID INT NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL, CONSTRAINT PK_EpisodeAiring PRIMARY KEY CLUSTERED (EpisodeAiringID) );"),
        new(186,  3, "CREATE TABLE AiringChannel ( AiringChannelID INT IDENTITY(1,1) NOT NULL, ChannelID NVARCHAR(40) NOT NULL, Name NVARCHAR(512) NOT NULL, NormalizedName NVARCHAR(512) NOT NULL, Type TINYINT NOT NULL, Aliases NVARCHAR(MAX) NOT NULL, CreatedAt DATETIME NOT NULL, CONSTRAINT PK_AiringChannel PRIMARY KEY CLUSTERED (AiringChannelID) );"),
        new(186,  4, "CREATE UNIQUE INDEX UIX_AiringSchedule_Provider_Series_Season_Key ON AiringSchedule(ProviderID, SeriesSource, SeriesID, SeasonID, [Key]);"),
        new(186,  5, "CREATE INDEX IX_AiringSchedule_ProviderID ON AiringSchedule(ProviderID);"),
        new(186,  6, "CREATE INDEX IX_AiringSchedule_SeriesSource_SeriesID ON AiringSchedule(SeriesSource, SeriesID);"),
        new(186,  7, "CREATE INDEX IX_AiringSchedule_ChannelID ON AiringSchedule(ChannelID);"),
        new(186,  8, "CREATE UNIQUE INDEX UIX_EpisodeAiring_AiringScheduleID_Key ON EpisodeAiring(AiringScheduleID, [Key]);"),
        new(186,  9, "CREATE INDEX IX_EpisodeAiring_EpisodeSource_EpisodeID ON EpisodeAiring(EpisodeSource, EpisodeID);"),
        new(186, 10, "CREATE INDEX IX_EpisodeAiring_LinkedToID ON EpisodeAiring(LinkedToID);"),
        new(186, 11, "CREATE UNIQUE INDEX UIX_AiringChannel_ChannelID ON AiringChannel(ChannelID);"),
        new(186, 12, "CREATE INDEX IX_AiringChannel_Type_NormalizedName ON AiringChannel(Type, NormalizedName);"),
        new(186, 13),
        new(187,  1, "CREATE TABLE AiringScheduleSweepState ( AiringScheduleSweepStateID INT IDENTITY(1,1) NOT NULL, ProviderID NVARCHAR(40) NOT NULL, [Cursor] NVARCHAR(512) NULL, LastRunAt DATETIME NOT NULL, LastOutcome TINYINT NOT NULL, NoProgressCount INT NOT NULL, CONSTRAINT PK_AiringScheduleSweepState PRIMARY KEY CLUSTERED (AiringScheduleSweepStateID) );"),
        new(187,  2, "CREATE UNIQUE INDEX UIX_AiringScheduleSweepState_ProviderID ON AiringScheduleSweepState(ProviderID);"),
        new(188,  1, "ALTER TABLE AniDB_Anime_Similar ADD Ordering INT NOT NULL CONSTRAINT DF_AniDB_Anime_Similar_Ordering DEFAULT 0;"),
        new(188,  2, DatabaseFixes.PopulateSimilarAnimeOrdering),
        new(189,  1, "CREATE TABLE TMDB_Suggestion ( TMDB_SuggestionID INT IDENTITY(1,1) NOT NULL, TmdbEntityType INT NOT NULL, TmdbEntityID INT NOT NULL, SuggestedTmdbEntityID INT NOT NULL, Kind INT NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_TMDB_Suggestion PRIMARY KEY CLUSTERED (TMDB_SuggestionID) );"),
        new(189,  2, "CREATE UNIQUE INDEX UIX_TMDB_Suggestion_Entity_Suggested_Kind ON TMDB_Suggestion(TmdbEntityType, TmdbEntityID, SuggestedTmdbEntityID, Kind);"),
        new(189,  3, "CREATE INDEX IX_TMDB_Suggestion_SuggestedTmdbEntityID ON TMDB_Suggestion(TmdbEntityType, SuggestedTmdbEntityID);"),
        new(190,  1),
        new(190,  2),
        new(190,  3),
        new(191,  1, DropUserPlayedAndStoppedCounts),
        new(191,  2, "DROP TABLE ScanFile;"),
        new(191,  3, "DROP TABLE Scan;"),
        new(191,  4, "DROP TABLE Playlist;"),
        new(191,  5, "ALTER TABLE StoredReleaseInfo ADD IsDeprecated INT NOT NULL CONSTRAINT DF_StoredReleaseInfo_IsDeprecated DEFAULT 0;"),
        new(191,  6, "UPDATE StoredReleaseInfo SET IsDeprecated = 1, IsCorrupted = 0 WHERE IsCorrupted <> 0 AND (ProviderName = 'AniDB' OR ProviderName LIKE 'AniDB+%' OR ProviderName LIKE '%+AniDB');"),
        new(192,  1, "DROP TABLE IF EXISTS CrossRef_AniDB_Anilist_Episode;"),
        new(192,  2, "DROP TABLE IF EXISTS CrossRef_AniDB_Anilist_Anime;"),
        new(192,  3, "DROP TABLE IF EXISTS Anilist_Anime_Suggestion;"),
        new(192,  4, "DROP TABLE IF EXISTS Anilist_Anime_ExternalLink;"),
        new(192,  5, "DROP TABLE IF EXISTS Anilist_Anime_Relation;"),
        new(192,  6, "DROP TABLE IF EXISTS Anilist_Anime_Staff;"),
        new(192,  7, "DROP TABLE IF EXISTS Anilist_Anime_Character_Creator;"),
        new(192,  8, "DROP TABLE IF EXISTS Anilist_Anime_Character;"),
        new(192,  9, "DROP TABLE IF EXISTS Anilist_Creator;"),
        new(192, 10, "DROP TABLE IF EXISTS Anilist_Character;"),
        new(192, 11, "DROP TABLE IF EXISTS Anilist_Anime_Studio;"),
        new(192, 12, "DROP TABLE IF EXISTS Anilist_Studio;"),
        new(192, 13, "DROP TABLE IF EXISTS Anilist_Anime_Tag;"),
        new(192, 14, "DROP TABLE IF EXISTS Anilist_Tag;"),
        new(192, 15, "DROP TABLE IF EXISTS Anilist_Episode;"),
        new(192, 16, "DROP TABLE IF EXISTS Anilist_Anime;"),
        new(192, 17, "ALTER TABLE AnimeSeries ADD DisabledAutoMatchSources nvarchar(max) NULL;"),
        new(192, 18, "UPDATE AnimeSeries SET DisabledAutoMatchSources = '[' + STUFF((CASE WHEN DisableAutoMatchFlags & 4 <> 0 THEN ',\"tmdb\"' ELSE '' END) + (CASE WHEN DisableAutoMatchFlags & 32 <> 0 THEN ',\"anilist\"' ELSE '' END), 1, 1, '') + ']' WHERE (DisableAutoMatchFlags & 36) <> 0;"),
        new(192, 19, "CREATE TABLE CrossRef_AniDB_Metadata_Series (CrossRef_AniDB_Metadata_SeriesID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, AnidbAnimeID INT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, MatchRating INT NOT NULL DEFAULT 0, Ordering INT NOT NULL DEFAULT 0, WrittenBy UNIQUEIDENTIFIER NULL, ProviderType TINYINT NOT NULL CONSTRAINT DF_CrossRef_AniDB_Metadata_Series_ProviderType DEFAULT 2, CONSTRAINT PK_CrossRef_AniDB_Metadata_Series PRIMARY KEY CLUSTERED (CrossRef_AniDB_Metadata_SeriesID));"),
        new(192, 20, "CREATE INDEX IX_CrossRef_AniDB_Metadata_Series_AnidbAnimeID ON CrossRef_AniDB_Metadata_Series(AnidbAnimeID, Source);"),
        new(192, 21, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Series_Link ON CrossRef_AniDB_Metadata_Series(Source, AnidbAnimeID, ProviderID, ProviderType);"),
        new(192, 22, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Series_Ordering ON CrossRef_AniDB_Metadata_Series(Source, AnidbAnimeID, Ordering);"),
        new(192, 23, "INSERT INTO CrossRef_AniDB_Metadata_Series (Source, AnidbAnimeID, ProviderID, MatchRating, Ordering) SELECT 1, x.AnidbAnimeID, CAST(x.TmdbShowID AS NVARCHAR(128)), x.MatchRating, (SELECT COUNT(*) FROM CrossRef_AniDB_TMDB_Show y WHERE y.AnidbAnimeID = x.AnidbAnimeID AND y.TmdbShowID <> 0 AND y.CrossRef_AniDB_TMDB_ShowID < x.CrossRef_AniDB_TMDB_ShowID AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_TMDB_Show w WHERE w.AnidbAnimeID = y.AnidbAnimeID AND w.TmdbShowID = y.TmdbShowID AND w.CrossRef_AniDB_TMDB_ShowID < y.CrossRef_AniDB_TMDB_ShowID)) FROM CrossRef_AniDB_TMDB_Show x WHERE x.TmdbShowID <> 0 AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_TMDB_Show z WHERE z.AnidbAnimeID = x.AnidbAnimeID AND z.TmdbShowID = x.TmdbShowID AND z.CrossRef_AniDB_TMDB_ShowID < x.CrossRef_AniDB_TMDB_ShowID);"),
        new(192, 24, "CREATE TABLE CrossRef_AniDB_Metadata_Movie (CrossRef_AniDB_Metadata_MovieID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, AnidbAnimeID INT NOT NULL, AnidbEpisodeID INT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, MatchRating INT NOT NULL DEFAULT 0, Ordering INT NOT NULL DEFAULT 0, WrittenBy UNIQUEIDENTIFIER NULL, CONSTRAINT PK_CrossRef_AniDB_Metadata_Movie PRIMARY KEY CLUSTERED (CrossRef_AniDB_Metadata_MovieID));"),
        new(192, 25, "CREATE INDEX IX_CrossRef_AniDB_Metadata_Movie_AnidbAnimeID ON CrossRef_AniDB_Metadata_Movie(AnidbAnimeID, Source);"),
        new(192, 26, "CREATE INDEX IX_CrossRef_AniDB_Metadata_Movie_AnidbEpisodeID ON CrossRef_AniDB_Metadata_Movie(AnidbEpisodeID, Source);"),
        new(192, 27, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Movie_Link ON CrossRef_AniDB_Metadata_Movie(Source, AnidbAnimeID, AnidbEpisodeID, ProviderID);"),
        new(192, 28, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Movie_Ordering ON CrossRef_AniDB_Metadata_Movie(Source, AnidbAnimeID, AnidbEpisodeID, Ordering);"),
        new(192, 29, "INSERT INTO CrossRef_AniDB_Metadata_Movie (Source, AnidbAnimeID, AnidbEpisodeID, ProviderID, MatchRating, Ordering) SELECT 1, x.AnidbAnimeID, x.AnidbEpisodeID, CAST(x.TmdbMovieID AS NVARCHAR(128)), x.MatchRating, (SELECT COUNT(*) FROM CrossRef_AniDB_TMDB_Movie y WHERE y.AnidbAnimeID = x.AnidbAnimeID AND y.AnidbEpisodeID = x.AnidbEpisodeID AND y.TmdbMovieID <> 0 AND y.CrossRef_AniDB_TMDB_MovieID < x.CrossRef_AniDB_TMDB_MovieID AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_TMDB_Movie w WHERE w.AnidbAnimeID = y.AnidbAnimeID AND w.AnidbEpisodeID = y.AnidbEpisodeID AND w.TmdbMovieID = y.TmdbMovieID AND w.CrossRef_AniDB_TMDB_MovieID < y.CrossRef_AniDB_TMDB_MovieID)) FROM CrossRef_AniDB_TMDB_Movie x WHERE x.TmdbMovieID <> 0 AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_TMDB_Movie z WHERE z.AnidbAnimeID = x.AnidbAnimeID AND z.AnidbEpisodeID = x.AnidbEpisodeID AND z.TmdbMovieID = x.TmdbMovieID AND z.CrossRef_AniDB_TMDB_MovieID < x.CrossRef_AniDB_TMDB_MovieID);"),
        new(192, 30, "CREATE TABLE CrossRef_AniDB_Metadata_Episode (CrossRef_AniDB_Metadata_EpisodeID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, AnidbAnimeID INT NOT NULL, AnidbEpisodeID INT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, ProviderParentID NVARCHAR(128) NOT NULL DEFAULT '', MatchRating INT NOT NULL DEFAULT 0, Ordering INT NOT NULL DEFAULT 0, WrittenBy UNIQUEIDENTIFIER NULL, ProviderSeasonID NVARCHAR(128) NULL, SeasonNumber INT NULL, EpisodeNumber INT NULL, CONSTRAINT PK_CrossRef_AniDB_Metadata_Episode PRIMARY KEY CLUSTERED (CrossRef_AniDB_Metadata_EpisodeID));"),
        new(192, 31, "CREATE INDEX IX_CrossRef_AniDB_Metadata_Episode_AnidbAnimeID ON CrossRef_AniDB_Metadata_Episode(AnidbAnimeID, Source);"),
        new(192, 32, "CREATE INDEX IX_CrossRef_AniDB_Metadata_Episode_AnidbEpisodeID ON CrossRef_AniDB_Metadata_Episode(AnidbEpisodeID, Source);"),
        new(192, 33, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Episode_Link ON CrossRef_AniDB_Metadata_Episode(Source, AnidbAnimeID, AnidbEpisodeID, ProviderID);"),
        new(192, 34, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Episode_Ordering ON CrossRef_AniDB_Metadata_Episode(Source, AnidbAnimeID, AnidbEpisodeID, Ordering);"),
        new(192, 35, "INSERT INTO CrossRef_AniDB_Metadata_Episode (Source, AnidbAnimeID, AnidbEpisodeID, ProviderID, ProviderParentID, MatchRating, Ordering) SELECT 1, x.AnidbAnimeID, x.AnidbEpisodeID, CASE WHEN x.TmdbEpisodeID = 0 THEN '' ELSE CAST(x.TmdbEpisodeID AS NVARCHAR(128)) END, CASE WHEN x.TmdbShowID = 0 THEN '' ELSE CAST(x.TmdbShowID AS NVARCHAR(128)) END, x.MatchRating, (SELECT COUNT(*) FROM CrossRef_AniDB_TMDB_Episode y WHERE y.AnidbAnimeID = x.AnidbAnimeID AND y.AnidbEpisodeID = x.AnidbEpisodeID AND (y.Ordering < x.Ordering OR (y.Ordering = x.Ordering AND y.CrossRef_AniDB_TMDB_EpisodeID < x.CrossRef_AniDB_TMDB_EpisodeID)) AND NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_TMDB_Episode w WHERE w.AnidbAnimeID = y.AnidbAnimeID AND w.AnidbEpisodeID = y.AnidbEpisodeID AND w.TmdbEpisodeID = y.TmdbEpisodeID AND (w.Ordering < y.Ordering OR (w.Ordering = y.Ordering AND w.CrossRef_AniDB_TMDB_EpisodeID < y.CrossRef_AniDB_TMDB_EpisodeID)))) FROM CrossRef_AniDB_TMDB_Episode x WHERE NOT EXISTS (SELECT 1 FROM CrossRef_AniDB_TMDB_Episode z WHERE z.AnidbAnimeID = x.AnidbAnimeID AND z.AnidbEpisodeID = x.AnidbEpisodeID AND z.TmdbEpisodeID = x.TmdbEpisodeID AND (z.Ordering < x.Ordering OR (z.Ordering = x.Ordering AND z.CrossRef_AniDB_TMDB_EpisodeID < x.CrossRef_AniDB_TMDB_EpisodeID)));"),
        new(192, 36, "CREATE TABLE Metadata_Creator (Metadata_CreatorID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, Name NVARCHAR(MAX) NOT NULL, OriginalName NVARCHAR(MAX) NULL, Description NVARCHAR(MAX) NULL, Type TINYINT NOT NULL, BirthDay NVARCHAR(10) NULL, CreatedAt DATETIME NOT NULL CONSTRAINT DF_Metadata_Creator_CreatedAt DEFAULT '1970-01-01 00:00:00', LastUpdatedAt DATETIME NOT NULL, Gender INT NOT NULL DEFAULT 0, Resources NVARCHAR(MAX) NULL, LastOrphanedAt DATETIME NULL, DeathDay NVARCHAR(10) NULL, CONSTRAINT PK_Metadata_Creator PRIMARY KEY CLUSTERED (Metadata_CreatorID));"),
        new(192, 37, "CREATE UNIQUE INDEX UIX_Metadata_Creator_ProviderID ON Metadata_Creator(Source, ProviderID);"),
        new(192, 38, "CREATE TABLE Metadata_Character (Metadata_CharacterID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, Name NVARCHAR(MAX) NOT NULL, OriginalName NVARCHAR(MAX) NULL, Description NVARCHAR(MAX) NULL, Type TINYINT NOT NULL, CreatedAt DATETIME NOT NULL CONSTRAINT DF_Metadata_Character_CreatedAt DEFAULT '1970-01-01 00:00:00', LastUpdatedAt DATETIME NOT NULL, Gender INT NOT NULL DEFAULT 0, BirthDay NVARCHAR(10) NULL, Resources NVARCHAR(MAX) NULL, LastOrphanedAt DATETIME NULL, CONSTRAINT PK_Metadata_Character PRIMARY KEY CLUSTERED (Metadata_CharacterID));"),
        new(192, 39, "CREATE UNIQUE INDEX UIX_Metadata_Character_ProviderID ON Metadata_Character(Source, ProviderID);"),
        new(192, 40, "CREATE TABLE Metadata_Cast (Metadata_CastID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, CreatorID INT NULL, CharacterID INT NULL, Name NVARCHAR(MAX) NOT NULL, RoleType TINYINT NOT NULL, LanguageCode NVARCHAR(32) NULL, Ordering INT NOT NULL, RoleNotes NVARCHAR(MAX) NULL, DubGroup NVARCHAR(MAX) NULL, CONSTRAINT PK_Metadata_Cast PRIMARY KEY CLUSTERED (Metadata_CastID));"),
        new(192, 41, "CREATE INDEX IX_Metadata_Cast_Entry ON Metadata_Cast(Source, EntityType, EntityID);"),
        new(192, 42, "CREATE INDEX IX_Metadata_Cast_CreatorID ON Metadata_Cast(CreatorID);"),
        new(192, 43, "CREATE INDEX IX_Metadata_Cast_CharacterID ON Metadata_Cast(CharacterID);"),
        new(192, 44, "CREATE TABLE Metadata_Crew (Metadata_CrewID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, CreatorID INT NOT NULL, Name NVARCHAR(MAX) NOT NULL, RoleType TINYINT NOT NULL, LanguageCode NVARCHAR(32) NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Crew PRIMARY KEY CLUSTERED (Metadata_CrewID));"),
        new(192, 45, "CREATE INDEX IX_Metadata_Crew_Entry ON Metadata_Crew(Source, EntityType, EntityID);"),
        new(192, 46, "CREATE INDEX IX_Metadata_Crew_CreatorID ON Metadata_Crew(CreatorID);"),
        new(192, 47, "CREATE TABLE Metadata_Tag (Metadata_TagID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, Name NVARCHAR(MAX) NOT NULL, Description NVARCHAR(MAX) NOT NULL, Kind TINYINT NOT NULL, Category NVARCHAR(MAX) NULL, IsSpoiler BIT NOT NULL, IsRestricted BIT NOT NULL, LastUpdatedAt DATETIME NOT NULL, CONSTRAINT PK_Metadata_Tag PRIMARY KEY CLUSTERED (Metadata_TagID));"),
        new(192, 48, "CREATE UNIQUE INDEX UIX_Metadata_Tag_ProviderID ON Metadata_Tag(Source, ProviderID);"),
        new(192, 49, "CREATE TABLE Metadata_Tag_Entry (Metadata_Tag_EntryID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, TagID INT NOT NULL, Weight INT NULL, IsSpoiler BIT NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Tag_Entry PRIMARY KEY CLUSTERED (Metadata_Tag_EntryID));"),
        new(192, 50, "CREATE UNIQUE INDEX UIX_Metadata_Tag_Entry_Link ON Metadata_Tag_Entry(Source, EntityType, EntityID, TagID);"),
        new(192, 51, "CREATE INDEX IX_Metadata_Tag_Entry_TagID ON Metadata_Tag_Entry(TagID);"),
        new(192, 52, "CREATE TABLE Metadata_Studio (Metadata_StudioID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, Name NVARCHAR(MAX) NOT NULL, OriginalName NVARCHAR(MAX) NULL, LastUpdatedAt DATETIME NOT NULL, LastOrphanedAt DATETIME NULL, CONSTRAINT PK_Metadata_Studio PRIMARY KEY CLUSTERED (Metadata_StudioID));"),
        new(192, 53, "CREATE UNIQUE INDEX UIX_Metadata_Studio_ProviderID ON Metadata_Studio(Source, ProviderID);"),
        new(192, 54, "CREATE TABLE Metadata_Studio_Entry (Metadata_Studio_EntryID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, StudioID INT NOT NULL, StudioType TINYINT NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Studio_Entry PRIMARY KEY CLUSTERED (Metadata_Studio_EntryID));"),
        new(192, 55, "CREATE UNIQUE INDEX UIX_Metadata_Studio_Entry_Link ON Metadata_Studio_Entry(Source, EntityType, EntityID, StudioID, StudioType);"),
        new(192, 56, "CREATE INDEX IX_Metadata_Studio_Entry_StudioID ON Metadata_Studio_Entry(StudioID);"),
        new(192, 57, "CREATE TABLE Metadata_Relation (Metadata_RelationID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, BaseType TINYINT NOT NULL, BaseID NVARCHAR(128) NOT NULL, RelatedType TINYINT NOT NULL, RelatedID NVARCHAR(128) NOT NULL, RelationType TINYINT NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Relation PRIMARY KEY CLUSTERED (Metadata_RelationID));"),
        new(192, 58, "CREATE UNIQUE INDEX UIX_Metadata_Relation_Link ON Metadata_Relation(Source, BaseType, BaseID, RelatedType, RelatedID, RelationType);"),
        new(192, 59, "CREATE INDEX IX_Metadata_Relation_Related ON Metadata_Relation(Source, RelatedType, RelatedID);"),
        new(192, 60, "CREATE TABLE Metadata_Suggestion (Metadata_SuggestionID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, BaseType TINYINT NOT NULL, BaseID NVARCHAR(128) NOT NULL, SuggestedType TINYINT NOT NULL, SuggestedID NVARCHAR(128) NOT NULL, Kind INT NOT NULL, Ranking INT NULL, ApprovalRating DECIMAL(6,2) NULL, Votes INT NULL, Score INT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Suggestion PRIMARY KEY CLUSTERED (Metadata_SuggestionID));"),
        new(192, 61, "CREATE UNIQUE INDEX UIX_Metadata_Suggestion_Link ON Metadata_Suggestion(Source, BaseType, BaseID, SuggestedType, SuggestedID, Kind);"),
        new(192, 62, "CREATE INDEX IX_Metadata_Suggestion_Suggested ON Metadata_Suggestion(Source, SuggestedType, SuggestedID);"),
        new(192, 63, "DELETE FROM EpisodeAiring WHERE AiringScheduleID IN (SELECT AiringScheduleID FROM AiringSchedule WHERE ProviderID = '281C9311-6A19-5915-90B5-0E59B3D19C45');"),
        new(192, 64, "DELETE FROM AiringSchedule WHERE ProviderID = '281C9311-6A19-5915-90B5-0E59B3D19C45';"),
        new(192, 65, "DELETE FROM AiringScheduleSweepState WHERE ProviderID = '281C9311-6A19-5915-90B5-0E59B3D19C45';"),
        new(192, 66, DatabaseFixes.MoveImagesToSourceValueFolders),
        new(192, 67, DatabaseFixes.PopulateImageAvailability),
        new(192, 68, "UPDATE ShokoImage_Entity SET EntityType = 15 WHERE EntitySource = 255 AND EntityType = 8;"),
        new(192, 69, "UPDATE ShokoImage_Entity SET EntitySource = 255 WHERE EntitySource = 0 AND EntityType = 3 AND EntityID LIKE '%:%:%';"),
        new(192, 70, "UPDATE ShokoImage_Entity SET EntityType = 3 WHERE EntitySource = 0 AND EntityType = 0 AND EntityID LIKE '%:%:%';"),
        new(192, 71, DatabaseFixes.MoveImageCrossReferencesToEntityIDs),
        new(192, 72, "CREATE TABLE Metadata_Series (Metadata_SeriesID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, Type INT NOT NULL, AirDate NVARCHAR(10) NULL, EndDate NVARCHAR(10) NULL, Rating DECIMAL(6,2) NOT NULL, RatingVotes INT NOT NULL, IsRestricted BIT NOT NULL, ReleaseStatus INT NOT NULL, SourceMaterial INT NOT NULL, OriginalLanguageCode NVARCHAR(32) NULL, Popularity FLOAT NULL, FavoriteCount INT NULL, Resources NVARCHAR(MAX) NULL, CrossSourceIDs NVARCHAR(MAX) NULL, LastUpdatedAt DATETIME NOT NULL, PreferredOrderingID NVARCHAR(256) NULL, CONSTRAINT PK_Metadata_Series PRIMARY KEY CLUSTERED (Metadata_SeriesID));"),
        new(192, 73, "CREATE UNIQUE INDEX UIX_Metadata_Series_ProviderID ON Metadata_Series(Source, ProviderID);"),
        new(192, 74, "CREATE TABLE Metadata_Season (Metadata_SeasonID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, SeriesID NVARCHAR(128) NOT NULL, SeasonNumber INT NOT NULL, LastUpdatedAt DATETIME NOT NULL, CONSTRAINT PK_Metadata_Season PRIMARY KEY CLUSTERED (Metadata_SeasonID));"),
        new(192, 75, "CREATE UNIQUE INDEX UIX_Metadata_Season_ProviderID ON Metadata_Season(Source, ProviderID);"),
        new(192, 76, "CREATE INDEX IX_Metadata_Season_SeriesID ON Metadata_Season(Source, SeriesID);"),
        new(192, 77, "CREATE TABLE Metadata_Episode (Metadata_EpisodeID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, SeriesID NVARCHAR(128) NOT NULL, SeasonID NVARCHAR(128) NULL, SeasonNumber INT NULL, EpisodeNumber INT NOT NULL, Type INT NOT NULL, Rating DECIMAL(6,2) NOT NULL, RatingVotes INT NOT NULL, Runtime INT NOT NULL, AirDate DATE NULL, AirDateWithTime DATETIME NULL, LastUpdatedAt DATETIME NOT NULL, Resources NVARCHAR(MAX) NULL, CrossSourceIDs NVARCHAR(MAX) NULL, IsHidden BIT NOT NULL CONSTRAINT DF_Metadata_Episode_IsHidden DEFAULT 0, CONSTRAINT PK_Metadata_Episode PRIMARY KEY CLUSTERED (Metadata_EpisodeID));"),
        new(192, 78, "CREATE UNIQUE INDEX UIX_Metadata_Episode_ProviderID ON Metadata_Episode(Source, ProviderID);"),
        new(192, 79, "CREATE INDEX IX_Metadata_Episode_SeriesID ON Metadata_Episode(Source, SeriesID);"),
        new(192, 80, "CREATE INDEX IX_Metadata_Episode_SeasonID ON Metadata_Episode(Source, SeasonID);"),
        new(192, 81, "CREATE TABLE Metadata_Movie (Metadata_MovieID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, ReleasedAt DATE NULL, IsRestricted BIT NOT NULL, IsVideo BIT NOT NULL, Rating DECIMAL(6,2) NOT NULL, RatingVotes INT NOT NULL, Resources NVARCHAR(MAX) NULL, CrossSourceIDs NVARCHAR(MAX) NULL, LastUpdatedAt DATETIME NOT NULL, OriginalLanguageCode NVARCHAR(32) NULL, CONSTRAINT PK_Metadata_Movie PRIMARY KEY CLUSTERED (Metadata_MovieID));"),
        new(192, 82, "CREATE UNIQUE INDEX UIX_Metadata_Movie_ProviderID ON Metadata_Movie(Source, ProviderID);"),
        new(192, 83, "CREATE TABLE Metadata_Collection (Metadata_CollectionID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, LastUpdatedAt DATETIME NOT NULL, CONSTRAINT PK_Metadata_Collection PRIMARY KEY CLUSTERED (Metadata_CollectionID));"),
        new(192, 84, "CREATE UNIQUE INDEX UIX_Metadata_Collection_ProviderID ON Metadata_Collection(Source, ProviderID);"),
        new(192, 85, "CREATE TABLE Metadata_Collection_Member (Metadata_Collection_MemberID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, CollectionID NVARCHAR(128) NOT NULL, MemberType TINYINT NOT NULL, MemberID NVARCHAR(128) NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Collection_Member PRIMARY KEY CLUSTERED (Metadata_Collection_MemberID));"),
        new(192, 86, "CREATE UNIQUE INDEX UIX_Metadata_Collection_Member_Link ON Metadata_Collection_Member(Source, CollectionID, MemberType, MemberID);"),
        new(192, 87, "CREATE INDEX IX_Metadata_Collection_Member_Member ON Metadata_Collection_Member(Source, MemberType, MemberID);"),
        new(192, 88, "CREATE TABLE Metadata_Refresh (Metadata_RefreshID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, LastRefreshedAt DATETIME NOT NULL, CONSTRAINT PK_Metadata_Refresh PRIMARY KEY CLUSTERED (Metadata_RefreshID));"),
        new(192, 89, "CREATE UNIQUE INDEX UIX_Metadata_Refresh_Entry ON Metadata_Refresh(Source, EntityType, ProviderID);"),
        new(192, 90, "CREATE TABLE Metadata_Ordering (Metadata_OrderingID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, SeriesSource TINYINT NOT NULL, SeriesID NVARCHAR(128) NOT NULL, Type INT NOT NULL, Name NVARCHAR(MAX) NOT NULL, Description NVARCHAR(MAX) NULL, CreatedAt DATETIME NOT NULL, LastUpdatedAt DATETIME NOT NULL, CONSTRAINT PK_Metadata_Ordering PRIMARY KEY CLUSTERED (Metadata_OrderingID));"),
        new(192, 91, "CREATE UNIQUE INDEX UIX_Metadata_Ordering_ProviderID ON Metadata_Ordering(Source, ProviderID);"),
        new(192, 92, "CREATE INDEX IX_Metadata_Ordering_SeriesID ON Metadata_Ordering(SeriesSource, SeriesID);"),
        new(192, 93, "CREATE TABLE Metadata_Ordering_Group (Metadata_Ordering_GroupID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, OrderingID NVARCHAR(128) NOT NULL, Position INT NOT NULL, Name NVARCHAR(MAX) NOT NULL, Description NVARCHAR(MAX) NULL, IsSpecial BIT NOT NULL CONSTRAINT DF_Metadata_Ordering_Group_IsSpecial DEFAULT 0, CONSTRAINT PK_Metadata_Ordering_Group PRIMARY KEY CLUSTERED (Metadata_Ordering_GroupID));"),
        new(192, 94, "CREATE UNIQUE INDEX UIX_Metadata_Ordering_Group_ProviderID ON Metadata_Ordering_Group(Source, ProviderID);"),
        new(192, 95, "CREATE INDEX IX_Metadata_Ordering_Group_OrderingID ON Metadata_Ordering_Group(Source, OrderingID);"),
        new(192, 96, "CREATE TABLE Metadata_Ordering_Entry (Metadata_Ordering_EntryID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, OrderingID NVARCHAR(128) NOT NULL, GroupID NVARCHAR(128) NOT NULL, Position INT NOT NULL, EpisodeSource TINYINT NOT NULL, EpisodeID NVARCHAR(128) NOT NULL, CONSTRAINT PK_Metadata_Ordering_Entry PRIMARY KEY CLUSTERED (Metadata_Ordering_EntryID));"),
        new(192, 97, "CREATE INDEX IX_Metadata_Ordering_Entry_OrderingID ON Metadata_Ordering_Entry(Source, OrderingID);"),
        new(192, 98, "CREATE INDEX IX_Metadata_Ordering_Entry_EpisodeID ON Metadata_Ordering_Entry(EpisodeSource, EpisodeID);"),
        new(192, 99, "ALTER TABLE AnimeSeries ADD PreferredOrderingID NVARCHAR(256) NULL;"),
        new(192, 100, "ALTER TABLE AniDB_Anime ADD PreferredOrderingID NVARCHAR(256) NULL;"),
        new(192, 101, "ALTER TABLE AniDB_Episode ADD IsHidden BIT NOT NULL CONSTRAINT DF_AniDB_Episode_IsHidden DEFAULT 0;"),
        new(192, 102, "ALTER TABLE TMDB_Show ADD PreferredOrderingID NVARCHAR(256) NULL;"),
        new(192, 103, "UPDATE TMDB_Show SET PreferredOrderingID = 'tmdb://ordering/' + PreferredAlternateOrderingID WHERE PreferredAlternateOrderingID <> '' AND PreferredAlternateOrderingID <> CAST(TmdbShowID AS NVARCHAR(64));"),
        new(192, 104, DropTmdbShowPreferredAlternateOrderingID),
        new(192, 105, "CREATE TABLE Metadata_ContentRating (Metadata_ContentRatingID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, CountryCode NVARCHAR(32) NOT NULL, LanguageCode NVARCHAR(32) NOT NULL, Rating NVARCHAR(128) NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_ContentRating PRIMARY KEY CLUSTERED (Metadata_ContentRatingID));"),
        new(192, 106, "CREATE UNIQUE INDEX UIX_Metadata_ContentRating_Country ON Metadata_ContentRating(Source, EntityType, EntityID, CountryCode);"),
        new(192, 107, "CREATE TABLE Metadata_Network (Metadata_NetworkID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, ProviderID NVARCHAR(128) NOT NULL, Name NVARCHAR(MAX) NOT NULL, LastUpdatedAt DATETIME NOT NULL, LastOrphanedAt DATETIME NULL, CONSTRAINT PK_Metadata_Network PRIMARY KEY CLUSTERED (Metadata_NetworkID));"),
        new(192, 108, "CREATE UNIQUE INDEX UIX_Metadata_Network_ProviderID ON Metadata_Network(Source, ProviderID);"),
        new(192, 109, "CREATE TABLE Metadata_Network_Entry (Metadata_Network_EntryID INT IDENTITY(1,1) NOT NULL, Source TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, NetworkID INT NOT NULL, Ordering INT NOT NULL, CONSTRAINT PK_Metadata_Network_Entry PRIMARY KEY CLUSTERED (Metadata_Network_EntryID));"),
        new(192, 110, "CREATE UNIQUE INDEX UIX_Metadata_Network_Entry_Link ON Metadata_Network_Entry(Source, EntityType, EntityID, NetworkID);"),
        new(192, 111, "CREATE INDEX IX_Metadata_Network_Entry_NetworkID ON Metadata_Network_Entry(NetworkID);"),
        new(192, 112, "UPDATE StoredReleaseInfo SET IsDeprecated = 1, IsCorrupted = 0 WHERE IsCorrupted <> 0 AND ProviderName LIKE '%+AniDB+%';"),
        new(192, 113, "CREATE TABLE Metadata_Title (Metadata_TitleID INT IDENTITY(1,1) NOT NULL, EntitySource TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, Source TINYINT NOT NULL, Language NVARCHAR(32) NOT NULL, LanguageCode NVARCHAR(32) NOT NULL, CountryCode NVARCHAR(32) NULL, ScriptCode NVARCHAR(8) NULL, TitleType TINYINT NOT NULL, Value NVARCHAR(MAX) NOT NULL, IsEnabled BIT NOT NULL, Preference TINYINT NOT NULL, Ordering INT NOT NULL, ReferenceID INT NULL, CONSTRAINT PK_Metadata_Title PRIMARY KEY CLUSTERED (Metadata_TitleID));"),
        new(192, 114, "CREATE TABLE Metadata_Overview (Metadata_OverviewID INT IDENTITY(1,1) NOT NULL, EntitySource TINYINT NOT NULL, EntityType TINYINT NOT NULL, EntityID NVARCHAR(128) NOT NULL, Source TINYINT NOT NULL, Language NVARCHAR(32) NOT NULL, LanguageCode NVARCHAR(32) NOT NULL, CountryCode NVARCHAR(32) NULL, ScriptCode NVARCHAR(8) NULL, Value NVARCHAR(MAX) NOT NULL, IsEnabled BIT NOT NULL, Preference TINYINT NOT NULL, Ordering INT NOT NULL, ReferenceID INT NULL, CONSTRAINT PK_Metadata_Overview PRIMARY KEY CLUSTERED (Metadata_OverviewID));"),
        new(192, 115, "ALTER TABLE TMDB_Show ADD EnglishTitleListed BIT NOT NULL CONSTRAINT DF_TMDB_Show_EnglishTitleListed DEFAULT 0;"),
        new(192, 116, "ALTER TABLE TMDB_Show ADD EnglishOverviewListed BIT NOT NULL CONSTRAINT DF_TMDB_Show_EnglishOverviewListed DEFAULT 0;"),
        new(192, 117, "ALTER TABLE TMDB_Season ADD EnglishTitleListed BIT NOT NULL CONSTRAINT DF_TMDB_Season_EnglishTitleListed DEFAULT 0;"),
        new(192, 118, "ALTER TABLE TMDB_Season ADD EnglishOverviewListed BIT NOT NULL CONSTRAINT DF_TMDB_Season_EnglishOverviewListed DEFAULT 0;"),
        new(192, 119, "ALTER TABLE TMDB_Episode ADD EnglishTitleListed BIT NOT NULL CONSTRAINT DF_TMDB_Episode_EnglishTitleListed DEFAULT 0;"),
        new(192, 120, "ALTER TABLE TMDB_Episode ADD EnglishOverviewListed BIT NOT NULL CONSTRAINT DF_TMDB_Episode_EnglishOverviewListed DEFAULT 0;"),
        new(192, 121, "ALTER TABLE TMDB_Movie ADD EnglishTitleListed BIT NOT NULL CONSTRAINT DF_TMDB_Movie_EnglishTitleListed DEFAULT 0;"),
        new(192, 122, "ALTER TABLE TMDB_Movie ADD EnglishOverviewListed BIT NOT NULL CONSTRAINT DF_TMDB_Movie_EnglishOverviewListed DEFAULT 0;"),
        new(192, 123, "ALTER TABLE TMDB_Collection ADD EnglishTitleListed BIT NOT NULL CONSTRAINT DF_TMDB_Collection_EnglishTitleListed DEFAULT 0;"),
        new(192, 124, "ALTER TABLE TMDB_Collection ADD EnglishOverviewListed BIT NOT NULL CONSTRAINT DF_TMDB_Collection_EnglishOverviewListed DEFAULT 0;"),
        new(192, 125, "ALTER TABLE TMDB_Person ADD EnglishOverviewListed BIT NOT NULL CONSTRAINT DF_TMDB_Person_EnglishOverviewListed DEFAULT 0;"),
        new(192, 126, DatabaseFixes.MigrateTmdbTitles),
        new(192, 127, DatabaseFixes.MigrateTmdbOverviews),
        new(192, 128, DatabaseFixes.MigrateTmdbPersonAliases),
        new(192, 129, DatabaseFixes.MigrateAnidbAnimeTitles),
        new(192, 130, DatabaseFixes.MigrateAnidbEpisodeTitles),
        new(192, 131, DatabaseFixes.MigrateAnidbTagOverrides),
        new(192, 132, DatabaseFixes.MigrateShokoTexts),
        new(192, 133, "DROP TABLE AniDB_Anime_Title;"),
        new(192, 134, "DROP TABLE AniDB_Episode_Title;"),
        new(192, 135, "DROP TABLE TMDB_Title;"),
        new(192, 136, "DROP TABLE TMDB_Overview;"),
        new(192, 137, "DROP TABLE CrossRef_AniDB_TMDB_Show;"),
        new(192, 138, "DROP TABLE CrossRef_AniDB_TMDB_Movie;"),
        new(192, 139, "DROP TABLE CrossRef_AniDB_TMDB_Episode;"),
        new(192, 140, DropAniDB_AnimeAllTitles),
        new(192, 141, DropAniDB_TagTagNameOverride),
        new(192, 142, DropTMDB_PersonAliases),
        new(192, 143, DropAnimeSeriesSeriesNameOverride),
        new(192, 144, DropAnimeEpisodeEpisodeNameOverride),
        new(192, 145, DropAnimeGroupGroupName),
        new(192, 146, DropAnimeGroupDescription),
        new(192, 147, DropAnimeGroupIsManuallyNamed),
        new(192, 148, DropAnimeGroupOverrideDescription),
        new(192, 149, "CREATE TABLE AniDB_Resource (AniDB_ResourceID INT IDENTITY(1,1) NOT NULL, AnimeID INT NOT NULL, EpisodeID INT NULL, ResourceType INT NOT NULL, Ordering INT NOT NULL, Identifiers NVARCHAR(MAX) NOT NULL, Urls NVARCHAR(MAX) NOT NULL, CONSTRAINT PK_AniDB_Resource PRIMARY KEY CLUSTERED (AniDB_ResourceID));"),
        new(192, 150, "CREATE INDEX IX_AniDB_Resource_AnimeID ON AniDB_Resource(AnimeID);"),
        new(192, 151, "CREATE INDEX IX_AniDB_Resource_EpisodeID ON AniDB_Resource(EpisodeID);"),
        new(192, 152, DropAniDB_AnimeANNID),
        new(192, 153, DropAniDB_AnimeAllCinemaID),
        new(192, 154, DropAniDB_AnimeAnisonID),
        new(192, 155, DropAniDB_AnimeSyoboiID),
        new(192, 156, DropAniDB_AnimeVNDBID),
        new(192, 157, DropAniDB_AnimeBangumiID),
        new(192, 158, DropAniDB_AnimeLainID),
        new(192, 159, DropAniDB_AnimeSiteJP),
        new(192, 160, DropAniDB_AnimeSiteEN),
        new(192, 161, DropAniDB_AnimeWikipediaID),
        new(192, 162, DropAniDB_AnimeWikipediaJPID),
        new(192, 163, DropAniDB_AnimeCrunchyrollID),
        new(192, 164, DropAniDB_AnimeFunimationID),
        new(192, 165, DropAniDB_AnimeHiDiveID),
        new(192, 166, DatabaseFixes.PopulateAnidbResources),
        new(192, 167, "CREATE TABLE ScheduledAction ( ScheduledActionID INT IDENTITY(1,1) NOT NULL, ActionID NVARCHAR(40) NOT NULL, Triggers NVARCHAR(MAX) NULL, LastRunAt DATETIME NULL, CreatedAt DATETIME NOT NULL, CONSTRAINT PK_ScheduledAction PRIMARY KEY CLUSTERED (ScheduledActionID) );"),
        new(192, 168, "CREATE UNIQUE INDEX UIX_ScheduledAction_ActionID ON ScheduledAction(ActionID);"),
        new(192, 169, "ALTER TABLE EpisodeAiring ADD Kind TINYINT NOT NULL DEFAULT 0;"),
        new(192, 170, "ALTER TABLE ScheduledAction ADD LastScheduledRunAt DATETIME NULL;"),
        // Whether a stored last run came from a trigger or by hand is not known, so every one
        // is taken as a trigger's.
        new(192, 171, "UPDATE ScheduledAction SET LastScheduledRunAt = LastRunAt;"),
        new(192, 172, "CREATE INDEX IX_FileNameHash_Hash ON FileNameHash(Hash);"),
        // TMDB's episode groups are read by episode for every episode's orderings, which
        // without an index meant a full scan each time.
        new(192, 173, "CREATE INDEX IX_TMDB_AlternateOrdering_Episode_TmdbEpisodeID ON TMDB_AlternateOrdering_Episode(TmdbEpisodeID);"),
        new(192, 174, "CREATE INDEX IX_TMDB_AlternateOrdering_Episode_TmdbShowID ON TMDB_AlternateOrdering_Episode(TmdbShowID);"),
        new(192, 175, "CREATE INDEX IX_TMDB_AlternateOrdering_Episode_TmdbEpisodeGroupID ON TMDB_AlternateOrdering_Episode(TmdbEpisodeGroupID);"),
        new(192, 176, "CREATE INDEX IX_TMDB_AlternateOrdering_Episode_TmdbEpisodeGroupCollectionID ON TMDB_AlternateOrdering_Episode(TmdbEpisodeGroupCollectionID);"),
        // Clears what interrupted purges left of unlinked entries, and has the orphan purge
        // refresh the linked ones soon after start.
        new(192, 177, DatabaseFixes.PurgeMetadataLeftovers),
        new(192, 178, "ALTER TABLE Metadata_Episode ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 179, "ALTER TABLE Metadata_Network ADD CountryOfOrigin NVARCHAR(MAX) NULL;"),
        // A network a user's ordering names before its source wrote it is a stub,
        // never written by its source.
        new(192, 180, "ALTER TABLE Metadata_Network ALTER COLUMN LastUpdatedAt DATETIME NULL;"),
        new(192, 181, "ALTER TABLE Metadata_Series ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 182, "ALTER TABLE Metadata_Movie ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 183, "ALTER TABLE Metadata_Suggestion ADD ApprovalVotes INT NULL;"),
        // A stored entry's creation date. Every existing row has a last update,
        // as the column is not nullable, so it stands in for the creation date.
        new(192, 184, "ALTER TABLE Metadata_Series ADD CreatedAt DATETIME NULL;"),
        new(192, 185, "UPDATE Metadata_Series SET CreatedAt = LastUpdatedAt;"),
        new(192, 186, "ALTER TABLE Metadata_Series ALTER COLUMN CreatedAt DATETIME NOT NULL;"),
        new(192, 187, "ALTER TABLE Metadata_Season ADD CreatedAt DATETIME NULL;"),
        new(192, 188, "UPDATE Metadata_Season SET CreatedAt = LastUpdatedAt;"),
        new(192, 189, "ALTER TABLE Metadata_Season ALTER COLUMN CreatedAt DATETIME NOT NULL;"),
        new(192, 190, "ALTER TABLE Metadata_Episode ADD CreatedAt DATETIME NULL;"),
        new(192, 191, "UPDATE Metadata_Episode SET CreatedAt = LastUpdatedAt;"),
        new(192, 192, "ALTER TABLE Metadata_Episode ALTER COLUMN CreatedAt DATETIME NOT NULL;"),
        new(192, 193, "ALTER TABLE Metadata_Movie ADD CreatedAt DATETIME NULL;"),
        new(192, 194, "UPDATE Metadata_Movie SET CreatedAt = LastUpdatedAt;"),
        new(192, 195, "ALTER TABLE Metadata_Movie ALTER COLUMN CreatedAt DATETIME NOT NULL;"),
        new(192, 196, "ALTER TABLE Metadata_Collection ADD CreatedAt DATETIME NULL;"),
        new(192, 197, "UPDATE Metadata_Collection SET CreatedAt = LastUpdatedAt;"),
        new(192, 198, "ALTER TABLE Metadata_Collection ALTER COLUMN CreatedAt DATETIME NOT NULL;"),
        new(192, 199, "ALTER TABLE Metadata_Movie ADD Runtime INT NULL;"),
        new(192, 200, "ALTER TABLE Metadata_Studio ADD CountryOfOrigin NVARCHAR(MAX) NULL;"),
        new(192, 201, "ALTER TABLE Metadata_Creator ADD IsRestricted BIT NOT NULL DEFAULT 0;"),
        new(192, 202, "ALTER TABLE Metadata_Creator ADD ExtraData NVARCHAR(MAX) NULL;"),
        // When an AniDB anime or episode was first stored. The epoch marks the rows
        // stored before the column, which the fix after fills from what is known.
        new(192, 203, "ALTER TABLE AniDB_Anime ADD CreatedAt DATETIME NOT NULL CONSTRAINT DF_AniDB_Anime_CreatedAt DEFAULT '1970-01-01 00:00:00';"),
        new(192, 204, "ALTER TABLE AniDB_Episode ADD CreatedAt DATETIME NOT NULL CONSTRAINT DF_AniDB_Episode_CreatedAt DEFAULT '1970-01-01 00:00:00';"),
        new(192, 205, DatabaseFixes.BackfillAnidbCreationDates),
        // A creator, character or studio a credit or link names before its source
        // wrote it is a stub, never written by its source.
        new(192, 206, "ALTER TABLE Metadata_Creator ALTER COLUMN LastUpdatedAt DATETIME NULL;"),
        new(192, 207, "ALTER TABLE Metadata_Character ALTER COLUMN LastUpdatedAt DATETIME NULL;"),
        new(192, 208, "ALTER TABLE Metadata_Studio ALTER COLUMN LastUpdatedAt DATETIME NULL;"),
        // When the core last refreshed an entry of a plugin source, now kept on the entry's own row: a
        // series, movie or collection after a full refresh, a person, studio or network after every
        // attempt. The times move over from Metadata_Refresh; those of no stored entry go with it.
        new(192, 209, "ALTER TABLE Metadata_Series ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 210, "ALTER TABLE Metadata_Movie ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 211, "ALTER TABLE Metadata_Collection ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 212, "ALTER TABLE Metadata_Creator ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 213, "ALTER TABLE Metadata_Character ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 214, "ALTER TABLE Metadata_Studio ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 215, "ALTER TABLE Metadata_Network ADD LastRefreshedAt DATETIME NULL;"),
        new(192, 216, "UPDATE Metadata_Series SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Series.Source AND r.EntityType = 2 AND r.ProviderID = Metadata_Series.ProviderID);"),
        new(192, 217, "UPDATE Metadata_Movie SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Movie.Source AND r.EntityType = 5 AND r.ProviderID = Metadata_Movie.ProviderID);"),
        new(192, 218, "UPDATE Metadata_Collection SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Collection.Source AND r.EntityType = 1 AND r.ProviderID = Metadata_Collection.ProviderID);"),
        new(192, 219, "UPDATE Metadata_Creator SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Creator.Source AND r.EntityType = 9 AND r.ProviderID = Metadata_Creator.ProviderID);"),
        new(192, 220, "UPDATE Metadata_Character SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Character.Source AND r.EntityType = 10 AND r.ProviderID = Metadata_Character.ProviderID);"),
        new(192, 221, "UPDATE Metadata_Studio SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Studio.Source AND r.EntityType = 7 AND r.ProviderID = Metadata_Studio.ProviderID);"),
        new(192, 222, "UPDATE Metadata_Network SET LastRefreshedAt = (SELECT r.LastRefreshedAt FROM Metadata_Refresh r WHERE r.Source = Metadata_Network.Source AND r.EntityType = 8 AND r.ProviderID = Metadata_Network.ProviderID);"),
        new(192, 223, "DROP TABLE Metadata_Refresh;"),
        new(192, 224, DatabaseFixes.MoveWebAOMPresetsToPlugin),
        // A country may be rated more than once, and every entry with images gets extra data, which pins
        // its default images.
        new(192, 225, "DROP INDEX UIX_Metadata_ContentRating_Country ON Metadata_ContentRating;"),
        new(192, 226, "CREATE INDEX IX_Metadata_ContentRating_Entry ON Metadata_ContentRating(Source, EntityType, EntityID);"),
        new(192, 227, "ALTER TABLE Metadata_Season ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 228, "ALTER TABLE Metadata_Collection ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 229, "ALTER TABLE Metadata_Character ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 230, "ALTER TABLE Metadata_Studio ADD ExtraData NVARCHAR(MAX) NULL;"),
        new(192, 231, "ALTER TABLE Metadata_Network ADD ExtraData NVARCHAR(MAX) NULL;"),
        // TMDB moves out of the core: its shows, seasons, episodes, movies, collections, people,
        // companies, networks, credits, orderings, suggestions and default texts are copied into the
        // shared tables under the same IDs, show and season credits are gathered from the episodes',
        // choices naming a show's default ordering take the default ordering ID of other sources, and
        // the episode links record the numbers TMDB's tables gave them.
        new(192, 232, DatabaseFixes.CopyTmdbShows),
        new(192, 233, DatabaseFixes.CopyTmdbSeasons),
        new(192, 234, DatabaseFixes.CopyTmdbEpisodes),
        new(192, 235, DatabaseFixes.CopyTmdbMovies),
        new(192, 236, DatabaseFixes.CopyTmdbCollections),
        new(192, 237, DatabaseFixes.CopyTmdbCollectionMovies),
        new(192, 238, DatabaseFixes.CopyTmdbContentRatings),
        new(192, 239, DatabaseFixes.CopyTmdbTags),
        new(192, 240, DatabaseFixes.CopyTmdbPeople),
        new(192, 241, DatabaseFixes.CopyTmdbCompanies),
        new(192, 242, DatabaseFixes.CopyTmdbCompanyLinks),
        new(192, 243, DatabaseFixes.CopyTmdbNetworks),
        new(192, 244, DatabaseFixes.CopyTmdbShowNetworks),
        new(192, 245, DatabaseFixes.CopyTmdbEpisodeCast),
        new(192, 246, DatabaseFixes.CopyTmdbEpisodeCrew),
        new(192, 247, DatabaseFixes.CopyTmdbMovieCast),
        new(192, 248, DatabaseFixes.CopyTmdbMovieCrew),
        new(192, 249, DatabaseFixes.AggregateTmdbShowCast),
        new(192, 250, DatabaseFixes.AggregateTmdbShowCrew),
        new(192, 251, DatabaseFixes.CopyTmdbOrderings),
        new(192, 252, DatabaseFixes.CopyTmdbOrderingGroups),
        new(192, 253, DatabaseFixes.CopyTmdbOrderingEpisodes),
        new(192, 254, DatabaseFixes.CopyTmdbOrderingNetworks),
        new(192, 255, DatabaseFixes.CopyTmdbSuggestions),
        new(192, 256, DatabaseFixes.CopyTmdbDefaultTitles),
        new(192, 257, DatabaseFixes.CopyTmdbDefaultOverviews),
        new(192, 258, DatabaseFixes.RewriteTmdbDefaultOrderingIDs),
        new(192, 259, DatabaseFixes.FillTmdbEpisodeLinkNumbers),
        new(192, 260, DatabaseFixes.CopyTmdbDefaultImages),
        // TMDB's own tables go once everything in them is in the shared ones.
        new(192, 261, "DROP TABLE TMDB_AlternateOrdering_Episode;"),
        new(192, 262, "DROP TABLE TMDB_AlternateOrdering_Season;"),
        new(192, 263, "DROP TABLE TMDB_AlternateOrdering;"),
        new(192, 264, "DROP TABLE TMDB_Collection_Movie;"),
        new(192, 265, "DROP TABLE TMDB_Collection;"),
        new(192, 266, "DROP TABLE TMDB_Company_Entity;"),
        new(192, 267, "DROP TABLE TMDB_Company;"),
        new(192, 268, "DROP TABLE TMDB_Episode_Cast;"),
        new(192, 269, "DROP TABLE TMDB_Episode_Crew;"),
        new(192, 270, "DROP TABLE TMDB_Movie_Cast;"),
        new(192, 271, "DROP TABLE TMDB_Movie_Crew;"),
        new(192, 272, "DROP TABLE TMDB_Show_Network;"),
        new(192, 273, "DROP TABLE TMDB_Network;"),
        new(192, 274, "DROP TABLE TMDB_Suggestion;"),
        new(192, 275, "DROP TABLE TMDB_Episode;"),
        new(192, 276, "DROP TABLE TMDB_Season;"),
        new(192, 277, "DROP TABLE TMDB_Movie;"),
        new(192, 278, "DROP TABLE TMDB_Show;"),
        new(192, 279, "DROP TABLE TMDB_Person;"),
        // An AniDB anime's or episode's creation date takes any date, as its other dates do.
        new(192, 280, "ALTER TABLE AniDB_Anime DROP CONSTRAINT DF_AniDB_Anime_CreatedAt;"),
        new(192, 281, "ALTER TABLE AniDB_Anime ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        new(192, 282, "ALTER TABLE AniDB_Episode DROP CONSTRAINT DF_AniDB_Episode_CreatedAt;"),
        new(192, 283, "ALTER TABLE AniDB_Episode ALTER COLUMN CreatedAt datetime2 NOT NULL;"),
        // When an AniDB or stored character or creator was first saved. Rows saved before the
        // column take their last update; a creator or stub never fetched keeps the epoch.
        new(192, 284, "ALTER TABLE AniDB_Character ADD CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_AniDB_Character_CreatedAt DEFAULT '1970-01-01 00:00:00';"),
        new(192, 285, "ALTER TABLE AniDB_Creator ADD CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_AniDB_Creator_CreatedAt DEFAULT '1970-01-01 00:00:00';"),
        new(192, 286, AddMetadata_CharacterCreatedAt),
        new(192, 287, AddMetadata_CreatorCreatedAt),
        new(192, 288, "UPDATE AniDB_Character SET CreatedAt = LastUpdated;"),
        new(192, 289, "UPDATE AniDB_Creator SET CreatedAt = LastUpdatedAt WHERE LastUpdatedAt > '1970-01-01 00:00:00';"),
        new(192, 290, "UPDATE Metadata_Character SET CreatedAt = LastUpdatedAt WHERE CreatedAt = '1970-01-01 00:00:00' AND LastUpdatedAt IS NOT NULL;"),
        new(192, 291, "UPDATE Metadata_Creator SET CreatedAt = LastUpdatedAt WHERE CreatedAt = '1970-01-01 00:00:00' AND LastUpdatedAt IS NOT NULL;"),
        new(192, 292, DatabaseFixes.RemoveTmdbGenericSeasonTitles),
        new(192, 293, DatabaseFixes.AddOrderingGroupSeasonNumber),
        new(192, 294, DatabaseFixes.FixAnidbTitleLanguageCodeCasing),
        new(192, 295, DatabaseFixes.RemoveGenericTitles),
        new(192, 296, DatabaseFixes.CopyOrderingTexts),
        new(192, 297, "ALTER TABLE Metadata_Ordering DROP COLUMN Name;"),
        new(192, 298, "ALTER TABLE Metadata_Ordering DROP COLUMN Description;"),
        new(192, 299, "ALTER TABLE Metadata_Ordering_Group DROP COLUMN Name;"),
        new(192, 300, "ALTER TABLE Metadata_Ordering_Group DROP COLUMN Description;"),
        new(192, 301, "DROP INDEX IX_AniDB_Episode_EpisodeType_AirDate ON AniDB_Episode;"),
        new(192, 302, "ALTER TABLE AniDB_Episode ALTER COLUMN AirDate INT NULL;"),
        new(192, 303, "CREATE INDEX IX_AniDB_Episode_EpisodeType_AirDate ON AniDB_Episode(EpisodeType, AirDate);"),
        new(192, 304, "UPDATE AniDB_Episode SET AirDate = NULL WHERE AirDate = 0;"),
        new(192, 305, DatabaseFixes.RestoreAnidbPlaceholderAirDates),
        new(192, 306, "ALTER TABLE AiringChannel ADD CountryCode NVARCHAR(2) NULL;"),
        new(192, 307, DatabaseFixes.KeyAiringChannelsByCountry),
        new(192, 308, "CREATE TABLE AniDB_Anime_StartSeasonOverride ( AniDB_Anime_StartSeasonOverrideID INT IDENTITY(1,1) NOT NULL, AnimeID INT NOT NULL, Year INT NOT NULL, Season TINYINT NOT NULL, UserID INT NULL, CreatedAt DATETIME NOT NULL, UpdatedAt DATETIME NOT NULL, CONSTRAINT PK_AniDB_Anime_StartSeasonOverride PRIMARY KEY CLUSTERED (AniDB_Anime_StartSeasonOverrideID) );"),
        new(192, 309, "CREATE UNIQUE INDEX UIX_AniDB_Anime_StartSeasonOverride_AnimeID ON AniDB_Anime_StartSeasonOverride(AnimeID);"),
        new(192, 310, "ALTER TABLE AiringChannel ADD IsHidden BIT NOT NULL DEFAULT 0;"),
        new(192, 311, DatabaseFixes.RestoreAnidbAnimeDates),
        new(192, 312, "UPDATE AiringSchedule SET FirstEpisodeNumber = 1 WHERE FirstEpisodeNumber IS NULL;"),
        new(192, 313, "ALTER TABLE AiringSchedule ALTER COLUMN FirstEpisodeNumber INT NOT NULL;"),
        new(192, 314, "ALTER TABLE EpisodeAiring ADD SequenceNumber INT NULL;"),
        new(192, 315, "DROP INDEX IX_EpisodeAiring_EpisodeSource_EpisodeID ON EpisodeAiring;"),
        new(192, 316, "ALTER TABLE EpisodeAiring ALTER COLUMN EpisodeSource TINYINT NULL;"),
        new(192, 317, "ALTER TABLE EpisodeAiring ALTER COLUMN EpisodeID NVARCHAR(64) NULL;"),
        new(192, 318, "CREATE INDEX IX_EpisodeAiring_EpisodeSource_EpisodeID ON EpisodeAiring(EpisodeSource, EpisodeID);"),
        new(192, 319, "CREATE INDEX IX_EpisodeAiring_AiringScheduleID_SequenceNumber ON EpisodeAiring(AiringScheduleID, SequenceNumber);"),
        new(192, 320, DatabaseFixes.AssignEpisodeAiringSequenceNumbers),
        new(193,   1, DatabaseFixes.RepairExternalSubtitleLanguages),
        new(193,   2, DatabaseFixes.RepairRegionTaggedStreamLanguages),
        new(194,   1, "WITH Ranked AS (SELECT ROW_NUMBER() OVER (PARTITION BY EntitySource, EntityType, EntityID, ImageID, ImageType, Source ORDER BY IsPreferred DESC, ID) AS RowNumber FROM ShokoImage_Entity) DELETE FROM Ranked WHERE RowNumber > 1;"),
        new(194,   2, "CREATE UNIQUE INDEX UIX_ShokoImage_Entity_Entity_Image ON ShokoImage_Entity(EntitySource, EntityType, EntityID, ImageID, ImageType, Source);"),
        new(195,   1, "ALTER TABLE JMMUser DROP COLUMN CanEditServerSettings;"),
        new(195,   2, "CREATE TABLE UserConfiguration ( UserConfigurationID INT IDENTITY(1,1) NOT NULL, JMMUserID INT NOT NULL, ConfigurationID NVARCHAR(64) NOT NULL, PluginID NVARCHAR(40) NOT NULL, Configuration NVARCHAR(MAX) NOT NULL, UpdatedAt DATETIME NOT NULL, CONSTRAINT PK_UserSettings PRIMARY KEY CLUSTERED (UserConfigurationID) );"),
        new(195,   3, "CREATE UNIQUE INDEX UIX_UserConfiguration_JMMUserID_ConfigurationID ON UserConfiguration(JMMUserID, ConfigurationID);"),
        new(196,   1, "DROP INDEX IF EXISTS IX_AiringSchedule_SeriesSource_SeriesID ON AiringSchedule;"),
        new(196,   2, "DROP INDEX IF EXISTS UIX_AiringSchedule_Provider_Series_Season_Key ON AiringSchedule;"),
        new(196,   3, "ALTER TABLE AiringSchedule ALTER COLUMN SeriesID NVARCHAR(64) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,   4, "ALTER TABLE AiringSchedule ALTER COLUMN SeasonID NVARCHAR(64) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,   5, "ALTER TABLE AiringSchedule ALTER COLUMN [Key] NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,   6, "CREATE INDEX IX_AiringSchedule_SeriesSource_SeriesID ON AiringSchedule(SeriesSource, SeriesID);"),
        new(196,   7, "CREATE UNIQUE INDEX UIX_AiringSchedule_Provider_Series_Season_Key ON AiringSchedule(ProviderID, SeriesSource, SeriesID, SeasonID, [Key]);"),
        new(196,   8, "DROP INDEX IF EXISTS IX_EpisodeAiring_EpisodeSource_EpisodeID ON EpisodeAiring;"),
        new(196,   9, "DROP INDEX IF EXISTS UIX_EpisodeAiring_AiringScheduleID_Key ON EpisodeAiring;"),
        new(196,  10, "ALTER TABLE EpisodeAiring ALTER COLUMN [Key] NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  11, "ALTER TABLE EpisodeAiring ALTER COLUMN EpisodeID NVARCHAR(64) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(196,  12, "CREATE INDEX IX_EpisodeAiring_EpisodeSource_EpisodeID ON EpisodeAiring(EpisodeSource, EpisodeID);"),
        new(196,  13, "CREATE UNIQUE INDEX UIX_EpisodeAiring_AiringScheduleID_Key ON EpisodeAiring(AiringScheduleID, [Key]);"),
        new(196,  14, "ALTER TABLE AniDB_Anime ALTER COLUMN PreferredOrderingID NVARCHAR(256) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(196,  15, "ALTER TABLE AnimeSeries ALTER COLUMN PreferredOrderingID NVARCHAR(256) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(196,  16, "DROP INDEX IF EXISTS UIX_CrossRef_AniDB_Metadata_Series_Link ON CrossRef_AniDB_Metadata_Series;"),
        new(196,  17, "ALTER TABLE CrossRef_AniDB_Metadata_Series ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  18, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Series_Link ON CrossRef_AniDB_Metadata_Series(Source, AnidbAnimeID, ProviderID, ProviderType);"),
        new(196,  19, "DROP INDEX IF EXISTS UIX_CrossRef_AniDB_Metadata_Movie_Link ON CrossRef_AniDB_Metadata_Movie;"),
        new(196,  20, "ALTER TABLE CrossRef_AniDB_Metadata_Movie ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  21, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Movie_Link ON CrossRef_AniDB_Metadata_Movie(Source, AnidbAnimeID, AnidbEpisodeID, ProviderID);"),
        new(196,  22, "DROP INDEX IF EXISTS UIX_CrossRef_AniDB_Metadata_Episode_Link ON CrossRef_AniDB_Metadata_Episode;"),
        new(196,  23, "ALTER TABLE CrossRef_AniDB_Metadata_Episode ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  24, "ALTER TABLE CrossRef_AniDB_Metadata_Episode ALTER COLUMN ProviderParentID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  25, "ALTER TABLE CrossRef_AniDB_Metadata_Episode ALTER COLUMN ProviderSeasonID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(196,  26, "CREATE UNIQUE INDEX UIX_CrossRef_AniDB_Metadata_Episode_Link ON CrossRef_AniDB_Metadata_Episode(Source, AnidbAnimeID, AnidbEpisodeID, ProviderID);"),
        new(196,  27, "DROP INDEX IF EXISTS IX_Metadata_Cast_Entry ON Metadata_Cast;"),
        new(196,  28, "ALTER TABLE Metadata_Cast ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  29, "CREATE INDEX IX_Metadata_Cast_Entry ON Metadata_Cast(Source, EntityType, EntityID);"),
        new(196,  30, "DROP INDEX IF EXISTS UIX_Metadata_Character_ProviderID ON Metadata_Character;"),
        new(196,  31, "ALTER TABLE Metadata_Character ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  32, "CREATE UNIQUE INDEX UIX_Metadata_Character_ProviderID ON Metadata_Character(Source, ProviderID);"),
        new(196,  33, "DROP INDEX IF EXISTS UIX_Metadata_Collection_ProviderID ON Metadata_Collection;"),
        new(196,  34, "ALTER TABLE Metadata_Collection ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  35, "CREATE UNIQUE INDEX UIX_Metadata_Collection_ProviderID ON Metadata_Collection(Source, ProviderID);"),
        new(196,  36, "DROP INDEX IF EXISTS IX_Metadata_Collection_Member_Member ON Metadata_Collection_Member;"),
        new(196,  37, "DROP INDEX IF EXISTS UIX_Metadata_Collection_Member_Link ON Metadata_Collection_Member;"),
        new(196,  38, "ALTER TABLE Metadata_Collection_Member ALTER COLUMN CollectionID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  39, "ALTER TABLE Metadata_Collection_Member ALTER COLUMN MemberID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  40, "CREATE INDEX IX_Metadata_Collection_Member_Member ON Metadata_Collection_Member(Source, MemberType, MemberID);"),
        new(196,  41, "CREATE UNIQUE INDEX UIX_Metadata_Collection_Member_Link ON Metadata_Collection_Member(Source, CollectionID, MemberType, MemberID);"),
        new(196,  42, "DROP INDEX IF EXISTS IX_Metadata_ContentRating_Entry ON Metadata_ContentRating;"),
        new(196,  43, "ALTER TABLE Metadata_ContentRating ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  44, "CREATE INDEX IX_Metadata_ContentRating_Entry ON Metadata_ContentRating(Source, EntityType, EntityID);"),
        new(196,  45, "DROP INDEX IF EXISTS UIX_Metadata_Creator_ProviderID ON Metadata_Creator;"),
        new(196,  46, "ALTER TABLE Metadata_Creator ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  47, "CREATE UNIQUE INDEX UIX_Metadata_Creator_ProviderID ON Metadata_Creator(Source, ProviderID);"),
        new(196,  48, "DROP INDEX IF EXISTS IX_Metadata_Crew_Entry ON Metadata_Crew;"),
        new(196,  49, "ALTER TABLE Metadata_Crew ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  50, "CREATE INDEX IX_Metadata_Crew_Entry ON Metadata_Crew(Source, EntityType, EntityID);"),
        new(196,  51, "DROP INDEX IF EXISTS IX_Metadata_Episode_SeasonID ON Metadata_Episode;"),
        new(196,  52, "DROP INDEX IF EXISTS IX_Metadata_Episode_SeriesID ON Metadata_Episode;"),
        new(196,  53, "DROP INDEX IF EXISTS UIX_Metadata_Episode_ProviderID ON Metadata_Episode;"),
        new(196,  54, "ALTER TABLE Metadata_Episode ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  55, "ALTER TABLE Metadata_Episode ALTER COLUMN SeriesID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  56, "ALTER TABLE Metadata_Episode ALTER COLUMN SeasonID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(196,  57, "CREATE INDEX IX_Metadata_Episode_SeasonID ON Metadata_Episode(Source, SeasonID);"),
        new(196,  58, "CREATE INDEX IX_Metadata_Episode_SeriesID ON Metadata_Episode(Source, SeriesID);"),
        new(196,  59, "CREATE UNIQUE INDEX UIX_Metadata_Episode_ProviderID ON Metadata_Episode(Source, ProviderID);"),
        new(196,  60, "DROP INDEX IF EXISTS UIX_Metadata_Movie_ProviderID ON Metadata_Movie;"),
        new(196,  61, "ALTER TABLE Metadata_Movie ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  62, "CREATE UNIQUE INDEX UIX_Metadata_Movie_ProviderID ON Metadata_Movie(Source, ProviderID);"),
        new(196,  63, "DROP INDEX IF EXISTS UIX_Metadata_Network_ProviderID ON Metadata_Network;"),
        new(196,  64, "ALTER TABLE Metadata_Network ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  65, "CREATE UNIQUE INDEX UIX_Metadata_Network_ProviderID ON Metadata_Network(Source, ProviderID);"),
        new(196,  66, "DROP INDEX IF EXISTS UIX_Metadata_Network_Entry_Link ON Metadata_Network_Entry;"),
        new(196,  67, "ALTER TABLE Metadata_Network_Entry ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  68, "CREATE UNIQUE INDEX UIX_Metadata_Network_Entry_Link ON Metadata_Network_Entry(Source, EntityType, EntityID, NetworkID);"),
        new(196,  69, "DROP INDEX IF EXISTS IX_Metadata_Ordering_SeriesID ON Metadata_Ordering;"),
        new(196,  70, "DROP INDEX IF EXISTS UIX_Metadata_Ordering_ProviderID ON Metadata_Ordering;"),
        new(196,  71, "ALTER TABLE Metadata_Ordering ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  72, "ALTER TABLE Metadata_Ordering ALTER COLUMN SeriesID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  73, "CREATE INDEX IX_Metadata_Ordering_SeriesID ON Metadata_Ordering(SeriesSource, SeriesID);"),
        new(196,  74, "CREATE UNIQUE INDEX UIX_Metadata_Ordering_ProviderID ON Metadata_Ordering(Source, ProviderID);"),
        new(196,  75, "DROP INDEX IF EXISTS IX_Metadata_Ordering_Entry_EpisodeID ON Metadata_Ordering_Entry;"),
        new(196,  76, "DROP INDEX IF EXISTS IX_Metadata_Ordering_Entry_OrderingID ON Metadata_Ordering_Entry;"),
        new(196,  77, "ALTER TABLE Metadata_Ordering_Entry ALTER COLUMN OrderingID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  78, "ALTER TABLE Metadata_Ordering_Entry ALTER COLUMN GroupID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  79, "ALTER TABLE Metadata_Ordering_Entry ALTER COLUMN EpisodeID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  80, "CREATE INDEX IX_Metadata_Ordering_Entry_EpisodeID ON Metadata_Ordering_Entry(EpisodeSource, EpisodeID);"),
        new(196,  81, "CREATE INDEX IX_Metadata_Ordering_Entry_OrderingID ON Metadata_Ordering_Entry(Source, OrderingID);"),
        new(196,  82, "DROP INDEX IF EXISTS IX_Metadata_Ordering_Group_OrderingID ON Metadata_Ordering_Group;"),
        new(196,  83, "DROP INDEX IF EXISTS UIX_Metadata_Ordering_Group_ProviderID ON Metadata_Ordering_Group;"),
        new(196,  84, "ALTER TABLE Metadata_Ordering_Group ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  85, "ALTER TABLE Metadata_Ordering_Group ALTER COLUMN OrderingID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  86, "CREATE INDEX IX_Metadata_Ordering_Group_OrderingID ON Metadata_Ordering_Group(Source, OrderingID);"),
        new(196,  87, "CREATE UNIQUE INDEX UIX_Metadata_Ordering_Group_ProviderID ON Metadata_Ordering_Group(Source, ProviderID);"),
        new(196,  88, "ALTER TABLE Metadata_Overview ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  89, "DROP INDEX IF EXISTS IX_Metadata_Relation_Related ON Metadata_Relation;"),
        new(196,  90, "DROP INDEX IF EXISTS UIX_Metadata_Relation_Link ON Metadata_Relation;"),
        new(196,  91, "ALTER TABLE Metadata_Relation ALTER COLUMN BaseID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  92, "ALTER TABLE Metadata_Relation ALTER COLUMN RelatedID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  93, "CREATE INDEX IX_Metadata_Relation_Related ON Metadata_Relation(Source, RelatedType, RelatedID);"),
        new(196,  94, "CREATE UNIQUE INDEX UIX_Metadata_Relation_Link ON Metadata_Relation(Source, BaseType, BaseID, RelatedType, RelatedID, RelationType);"),
        new(196,  95, "DROP INDEX IF EXISTS IX_Metadata_Season_SeriesID ON Metadata_Season;"),
        new(196,  96, "DROP INDEX IF EXISTS UIX_Metadata_Season_ProviderID ON Metadata_Season;"),
        new(196,  97, "ALTER TABLE Metadata_Season ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  98, "ALTER TABLE Metadata_Season ALTER COLUMN SeriesID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196,  99, "CREATE INDEX IX_Metadata_Season_SeriesID ON Metadata_Season(Source, SeriesID);"),
        new(196, 100, "CREATE UNIQUE INDEX UIX_Metadata_Season_ProviderID ON Metadata_Season(Source, ProviderID);"),
        new(196, 101, "DROP INDEX IF EXISTS UIX_Metadata_Series_ProviderID ON Metadata_Series;"),
        new(196, 102, "ALTER TABLE Metadata_Series ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 103, "ALTER TABLE Metadata_Series ALTER COLUMN PreferredOrderingID NVARCHAR(256) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(196, 104, "CREATE UNIQUE INDEX UIX_Metadata_Series_ProviderID ON Metadata_Series(Source, ProviderID);"),
        new(196, 105, "DROP INDEX IF EXISTS UIX_Metadata_Studio_ProviderID ON Metadata_Studio;"),
        new(196, 106, "ALTER TABLE Metadata_Studio ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 107, "CREATE UNIQUE INDEX UIX_Metadata_Studio_ProviderID ON Metadata_Studio(Source, ProviderID);"),
        new(196, 108, "DROP INDEX IF EXISTS UIX_Metadata_Studio_Entry_Link ON Metadata_Studio_Entry;"),
        new(196, 109, "ALTER TABLE Metadata_Studio_Entry ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 110, "CREATE UNIQUE INDEX UIX_Metadata_Studio_Entry_Link ON Metadata_Studio_Entry(Source, EntityType, EntityID, StudioID, StudioType);"),
        new(196, 111, "DROP INDEX IF EXISTS IX_Metadata_Suggestion_Suggested ON Metadata_Suggestion;"),
        new(196, 112, "DROP INDEX IF EXISTS UIX_Metadata_Suggestion_Link ON Metadata_Suggestion;"),
        new(196, 113, "ALTER TABLE Metadata_Suggestion ALTER COLUMN BaseID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 114, "ALTER TABLE Metadata_Suggestion ALTER COLUMN SuggestedID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 115, "CREATE INDEX IX_Metadata_Suggestion_Suggested ON Metadata_Suggestion(Source, SuggestedType, SuggestedID);"),
        new(196, 116, "CREATE UNIQUE INDEX UIX_Metadata_Suggestion_Link ON Metadata_Suggestion(Source, BaseType, BaseID, SuggestedType, SuggestedID, Kind);"),
        new(196, 117, "DROP INDEX IF EXISTS UIX_Metadata_Tag_ProviderID ON Metadata_Tag;"),
        new(196, 118, "ALTER TABLE Metadata_Tag ALTER COLUMN ProviderID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 119, "CREATE UNIQUE INDEX UIX_Metadata_Tag_ProviderID ON Metadata_Tag(Source, ProviderID);"),
        new(196, 120, "DROP INDEX IF EXISTS UIX_Metadata_Tag_Entry_Link ON Metadata_Tag_Entry;"),
        new(196, 121, "ALTER TABLE Metadata_Tag_Entry ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 122, "CREATE UNIQUE INDEX UIX_Metadata_Tag_Entry_Link ON Metadata_Tag_Entry(Source, EntityType, EntityID, TagID);"),
        new(196, 123, "ALTER TABLE Metadata_Title ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 124, "ALTER TABLE ShokoImage ALTER COLUMN ResourceID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 125, "DROP INDEX IF EXISTS UIX_ShokoImage_Entity_Entity_Image ON ShokoImage_Entity;"),
        new(196, 126, "ALTER TABLE ShokoImage_Entity ALTER COLUMN EntityID NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 127, "CREATE UNIQUE INDEX UIX_ShokoImage_Entity_Entity_Image ON ShokoImage_Entity(EntitySource, EntityType, EntityID, ImageID, ImageType, Source);"),
        new(196, 128, "DROP INDEX IF EXISTS UIX_UserConfiguration_JMMUserID_ConfigurationID ON UserConfiguration;"),
        new(196, 129, "ALTER TABLE UserConfiguration ALTER COLUMN ConfigurationID NVARCHAR(64) COLLATE Latin1_General_100_BIN2 NOT NULL;"),
        new(196, 130, "CREATE UNIQUE INDEX UIX_UserConfiguration_JMMUserID_ConfigurationID ON UserConfiguration(JMMUserID, ConfigurationID);"),
        new(197,   1, DatabaseFixes.RepairRegionTaggedStreamLanguages),
        new(198,   1, DatabaseFixes.CopyPeopleTexts),
        new(198,   2, "ALTER TABLE Metadata_Creator DROP COLUMN Name;"),
        new(198,   3, "ALTER TABLE Metadata_Creator DROP COLUMN OriginalName;"),
        new(198,   4, "ALTER TABLE Metadata_Creator DROP COLUMN Description;"),
        new(198,   5, "ALTER TABLE Metadata_Character DROP COLUMN Name;"),
        new(198,   6, "ALTER TABLE Metadata_Character DROP COLUMN OriginalName;"),
        new(198,   7, "ALTER TABLE Metadata_Character DROP COLUMN Description;"),
        new(199,   1, "ALTER TABLE StoredReleaseInfo ALTER COLUMN AudioLanguages NVARCHAR(1024) NULL;"),
        new(199,   2, "ALTER TABLE StoredReleaseInfo ALTER COLUMN SubtitleLanguages NVARCHAR(1024) NULL;"),
        new(200,   1, DatabaseFixes.MigrateStoredFilterParameters),
        new(201,   1, "ALTER TABLE ScheduledAction ADD PluginID NVARCHAR(40) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(202,   1, "ALTER TABLE AiringScheduleSweepState ADD SweepID NVARCHAR(40) COLLATE Latin1_General_100_BIN2 NULL;"),
        new(202,   2, "ALTER TABLE AiringScheduleSweepState ADD SweepStartedAt DATETIME NULL;"),
        new(202,   3, "ALTER TABLE AiringScheduleSweepState ADD ChunkIndex INT NOT NULL CONSTRAINT DF_AiringScheduleSweepState_ChunkIndex DEFAULT 0;"),
        new(203,   1, """
                       UPDATE sri
                       SET CrossReferences = (
                           SELECT
                               JSON_QUERY(
                                   '[' + CONCAT_WS(',',
                                       CASE
                                           WHEN TRY_CAST(JSON_VALUE(x.value, '$.ProviderIDs.AniDB_Episode') AS int) > 0
                                           THEN '"anidb://episode/' + CAST(TRY_CAST(JSON_VALUE(x.value, '$.ProviderIDs.AniDB_Episode') AS int) AS nvarchar(11)) + '"'
                                       END,
                                       CASE
                                           WHEN TRY_CAST(JSON_VALUE(x.value, '$.ProviderIDs.AniDB_Anime') AS int) > 0
                                           THEN '"anidb://series/' + CAST(TRY_CAST(JSON_VALUE(x.value, '$.ProviderIDs.AniDB_Anime') AS int) AS nvarchar(11)) + '"'
                                       END
                                   ) + ']'
                               ) AS IDs,
                               CAST(JSON_VALUE(x.value, '$.PercentageStart') AS int) AS PercentageStart,
                               CAST(JSON_VALUE(x.value, '$.PercentageEnd') AS int) AS PercentageEnd
                           FROM OPENJSON(sri.CrossReferences) AS x
                           FOR JSON PATH
                       )
                       FROM StoredReleaseInfo sri
                       WHERE sri.CrossReferences LIKE '%"ProviderIDs"%'
                       """),
        new(203,   2, "ALTER TABLE VideoLocal_User DROP COLUMN ClientData;"),
        new(203,   3, "ALTER TABLE VideoLocal_User ADD UserTags nvarchar(max) NOT NULL CONSTRAINT DF_VideoLocal_User_UserTags DEFAULT '';"),
        new(203,   4, "ALTER TABLE Metadata_Season ADD Resources NVARCHAR(MAX) NULL;"),
        new(204,   1, DatabaseFixes.EnsureNoOrphanedGroupsOrSeries),
        new(205,   1, "ALTER TABLE ImportFolder ADD IsNetworkShare int NULL;"),
        new(205,   2, "EXEC sp_rename 'ImportFolder', 'ShokoManagedFolder';"),
        new(205,   3, "EXEC sp_rename 'PK_ImportFolder', 'PK_ShokoManagedFolder';"),
        new(205,   4, "EXEC sp_rename 'ShokoManagedFolder.ImportFolderID', 'ID', 'COLUMN';"),
        new(205,   5, "EXEC sp_rename 'ShokoManagedFolder.ImportFolderName', 'Name', 'COLUMN';"),
        new(205,   6, "EXEC sp_rename 'ShokoManagedFolder.ImportFolderLocation', 'Path', 'COLUMN';"),
        new(205,   7, "EXEC sp_rename 'VideoLocal_Place.VideoLocal_Place_ID', 'ID', 'COLUMN';"),
        new(205,   8, "EXEC sp_rename 'VideoLocal_Place.VideoLocalID', 'VideoID', 'COLUMN';"),
        new(205,   9, "EXEC sp_rename 'VideoLocal_Place.ImportFolderID', 'ManagedFolderID', 'COLUMN';"),
        new(205,  10, "EXEC sp_rename 'VideoLocal_Place.FilePath', 'RelativePath', 'COLUMN';"),
        new(205,  11, "EXEC sp_rename 'AniDB_Tag.TagName', 'TagNameSource', 'COLUMN';"),
        new(205,  12, "EXEC sp_rename 'JMMUser', 'ShokoUser';"),
        new(205,  13, "EXEC sp_rename 'PK_JMMUser', 'PK_ShokoUser';"),
        new(205,  14, "EXEC sp_rename 'ShokoUser.JMMUserID', 'ID', 'COLUMN';"),
        new(205,  15, "EXEC sp_rename 'AnimeEpisode_User.JMMUserID', 'UserID', 'COLUMN';"),
        new(205,  16, "EXEC sp_rename 'AnimeSeries_User.JMMUserID', 'UserID', 'COLUMN';"),
        new(205,  17, "EXEC sp_rename 'AnimeGroup_User.JMMUserID', 'UserID', 'COLUMN';"),
        new(205,  18, "EXEC sp_rename 'VideoLocal_User.JMMUserID', 'UserID', 'COLUMN';"),
        new(205,  19, "EXEC sp_rename 'UserConfiguration.JMMUserID', 'UserID', 'COLUMN';"),
        new(205,  20, "EXEC sp_rename 'UserConfiguration.UIX_UserConfiguration_JMMUserID_ConfigurationID', 'UIX_UserConfiguration_UserID_ConfigurationID', 'INDEX';"),
        new(206,   1, "ALTER TABLE AuthTokens ADD CreatedAt datetime2 NULL;"),
        new(206,   2, "ALTER TABLE AuthTokens ADD LastUsedAt datetime2 NULL;"),
        new(207,   1, "ALTER TABLE VideoLocal_Place ADD IsKept BIT NOT NULL DEFAULT 0;"),
        new(207,   2, "ALTER TABLE VideoLocal_Place ADD PrimaryLocationID INT NOT NULL DEFAULT 0;"),
        new(207,   3, "ALTER TABLE VideoLocal_Place ADD IsSymbolicLink BIT NOT NULL DEFAULT 0;"),
        new(207,   4, "ALTER TABLE VideoLocal_Place ADD SymbolicLinkTarget NVARCHAR(MAX) NULL;"),
        new(207,   5, "UPDATE VideoLocal_Place SET PrimaryLocationID = ID;"),
        new(207,   6, "CREATE INDEX IX_VideoLocal_Place_PrimaryLocationID ON VideoLocal_Place(PrimaryLocationID);"),
        new(207,   7, DatabaseFixes.RepairVideoFileGroups),
        new(208,   1, "ALTER TABLE Metadata_Ordering ADD IsSourceDefault BIT NOT NULL DEFAULT 0;"),
        new(208,   2, "ALTER TABLE Metadata_Ordering ADD SourceDefaultCountries NVARCHAR(MAX) NULL;"),
        new(208,   3, "ALTER TABLE Metadata_Ordering ADD AbsoluteNumbering INT NOT NULL DEFAULT 0;"),
        new(208,   4, "ALTER TABLE Metadata_Ordering_Entry ADD EpisodeNumber INT NULL;"),
        new(209,   1, "CREATE INDEX IX_AniDB_Anime_Staff_AnimeID_RoleType ON AniDB_Anime_Staff(AnimeID, RoleType);"),
        new(210,   1, DatabaseFixes.RepairMixedUpPreferredPosters),
        new(211,   1, "ALTER TABLE VideoLocal_User ADD ResumeDuration BIGINT NULL;"),
        new(212,   1, "UPDATE StoredReleaseInfo SET PreventRescan = 1 WHERE ProviderName = 'User' OR ProviderName LIKE 'User+%' OR ProviderName LIKE '%+User' OR ProviderName LIKE '%+User+%';"),
        new(213,   1, "UPDATE ShokoImage_Entity SET EntityReleasedAt = NULL WHERE EntityReleasedAt < '0001-01-02';"),
    ];

    #endregion

    #region Tables | SQLServer Helpers

    private static void AlterImdbMovieIDType()
    {
        // A fix runs after every schema step, so a new database has dropped TMDB_Movie by then,
        // and the TMDB copy reads either type of the column.
        using var session = ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().SessionFactory.OpenStatelessSession();
        const string typeQuery = "SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'TMDB_Movie' AND COLUMN_NAME = 'ImdbMovieID';";
        var columnType = session.CreateSQLQuery(typeQuery).UniqueResult<string>();
        if (columnType is null || columnType.Equals("nvarchar", StringComparison.OrdinalIgnoreCase))
            return;

        DropColumnWithDefaultConstraint("TMDB_Movie", "ImdbMovieID");

        using var transaction = session.BeginTransaction();

        const string alterCommand = "ALTER TABLE TMDB_Movie ADD ImdbMovieID NVARCHAR(12) NULL DEFAULT NULL;";
        session.CreateSQLQuery(alterCommand).ExecuteUpdate();
        transaction.Commit();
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
            var conn = (SqlConnection)connection;
            var sqlServer = (SQLServer)ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().Instance!;
            var query = $"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'CreatedAt';";
            if (sqlServer.ExecuteScalar(conn, query) is 0)
                sqlServer.Execute(conn,
                    $"ALTER TABLE {tableName} ADD CreatedAt DATETIME NOT NULL CONSTRAINT DF_{tableName}_CreatedAt DEFAULT '1970-01-01 00:00:00';");
        }
        catch (Exception e)
        {
            return new Tuple<bool, string?>(false, e.ToString());
        }

        return new Tuple<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> DropDefaultsOnAnimeEpisode_User(object connection)
    {
        DropDefaultConstraint("AnimeEpisode_User", "ContractSize");
        DropDefaultConstraint("AnimeEpisode_User", "ContractVersion");
        return Tuple.Create<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> DropDefaultOnChaptered(object connection)
    {
        DropDefaultConstraint("AniDB_File", "IsChaptered");
        return Tuple.Create<bool, string?>(true, null);
    }

    private static void DropVideoLocalMylistID()
    {
        DropColumnWithDefaultConstraint("VideoLocal", "MyListID");
    }

    private static void DropVideoLocalMediaSize()
    {
        DropColumnWithDefaultConstraint("VideoLocal", "MediaSize");
    }

    private static void DropContracts()
    {
        string[] tables = ["AniDB_Anime", "AnimeSeries", "AnimeGroup"];
        string[] columns = ["ContractSize", "ContractVersion", "ContractBlob"];
        tables.ForEach(t => columns.ForEach(a => DropColumnWithDefaultConstraint(t, a)));
    }

    private static void DropPlexContractColumns()
    {
        var tables = new[]
        {
            "AnimeEpisode", "AnimeSeries_User",
            "AnimeGroup_User"
        };
        var columns = new[]
        {
            "PlexContractSize", "PlexContractVersion"
        };
        tables.ForEach(t => columns.ForEach(a => DropColumnWithDefaultConstraint(t, a)));
    }

    private static void DropVideoLocalMediaColumns()
    {
        string[] columns =
        {
            "VideoCodec", "VideoBitrate", "VideoBitDepth", "VideoFrameRate", "VideoResolution", "AudioCodec", "AudioBitrate",
            "Duration"
        };
        columns.ForEach(a => DropColumnWithDefaultConstraint("VideoLocal", a));
    }

    private static void DropColumnWithDefaultConstraint(string table, string column)
    {
        using var session = ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().SessionFactory.OpenStatelessSession();
        using var trans = session.BeginTransaction();
        var query = $@"SELECT Name FROM sys.default_constraints
                        WHERE PARENT_OBJECT_ID = OBJECT_ID('{table}')
                          AND PARENT_COLUMN_ID = (
                            SELECT column_id FROM sys.columns
                            WHERE NAME = N'{column}' AND object_id = OBJECT_ID(N'{table}')
                            )";
        var name = session.CreateSQLQuery(query).UniqueResult<string>();
        if (name != null)
        {
            query = $@"ALTER TABLE {table} DROP CONSTRAINT {name}";
            session.CreateSQLQuery(query).ExecuteUpdate();
        }

        query = $@"ALTER TABLE {table} DROP COLUMN {column}";
        session.CreateSQLQuery(query).ExecuteUpdate();
        trans.Commit();
    }

    private static void DropDefaultConstraint(string table, string column)
    {
        using var session = ISystemService.StaticServices.GetRequiredService<DatabaseFactory>().SessionFactory.OpenStatelessSession();
        using var trans = session.BeginTransaction();
        var query = $@"SELECT Name FROM sys.default_constraints
                        WHERE PARENT_OBJECT_ID = OBJECT_ID('{table}')
                          AND PARENT_COLUMN_ID = (
                            SELECT column_id FROM sys.columns
                            WHERE NAME = N'{column}' AND object_id = OBJECT_ID(N'{table}')
                            )";
        var name = session.CreateSQLQuery(query).UniqueResult<string>();
        query = $@"ALTER TABLE {table} DROP CONSTRAINT {name}";
        session.CreateSQLQuery(query).ExecuteUpdate();
        trans.Commit();
    }
    private static Tuple<bool, string?> DropDefaultOnCreatorLastUpdatedAt(object connection)
    {
        DropDefaultConstraint("AniDB_Creator", "LastUpdatedAt");
        return Tuple.Create<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> DropDefaultOnTMDBShowMovieKeywords(object connection)
    {
        DropDefaultConstraint("TMDB_Show", "Keywords");
        DropDefaultConstraint("TMDB_Movie", "Keywords");
        return Tuple.Create<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> DropLastEpisodeUpdateDefaultOnAnimeSeries_User(object connection)
    {
        DropDefaultConstraint("AnimeSeries_User", "LastEpisodeUpdate");
        return Tuple.Create<bool, string?>(true, null);
    }

    private static Tuple<bool, string?> DropUserPlayedAndStoppedCounts(object connection)
    {
        foreach (var table in new[] { "AnimeEpisode_User", "AnimeSeries_User", "AnimeGroup_User" })
        {
            DropColumnWithDefaultConstraint(table, "PlayedCount");
            DropColumnWithDefaultConstraint(table, "StoppedCount");
        }

        return Tuple.Create<bool, string?>(true, null);
    }

    /// <summary>
    ///   Drops the episode group a TMDB show had chosen, with the default
    ///   constraint its column was added with, once it moved to the show's
    ///   chosen ordering.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Success, with no message.</returns>
    private static Tuple<bool, string?> DropTmdbShowPreferredAlternateOrderingID(object connection)
    {
        DropColumnWithDefaultConstraint("TMDB_Show", "PreferredAlternateOrderingID");
        return Tuple.Create<bool, string?>(true, null);
    }

    /// <summary>
    ///   Drops <c>AniDB_Anime.AllTitles</c>, the titles of an anime joined in one column, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeAllTitles(object connection)
        => DropReplacedTextColumn("AniDB_Anime", "AllTitles");

    /// <summary>
    ///   Drops <c>AniDB_Tag.TagNameOverride</c>, the name the core gave a tag, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_TagTagNameOverride(object connection)
        => DropReplacedTextColumn("AniDB_Tag", "TagNameOverride");

    /// <summary>
    ///   Drops <c>TMDB_Person.Aliases</c>, the other names of a TMDB person, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropTMDB_PersonAliases(object connection)
        => DropReplacedTextColumn("TMDB_Person", "Aliases");

    /// <summary>
    ///   Drops <c>AnimeSeries.SeriesNameOverride</c>, the name a user gave a series, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeSeriesSeriesNameOverride(object connection)
        => DropReplacedTextColumn("AnimeSeries", "SeriesNameOverride");

    /// <summary>
    ///   Drops <c>AnimeEpisode.EpisodeNameOverride</c>, the name a user gave an episode, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeEpisodeEpisodeNameOverride(object connection)
        => DropReplacedTextColumn("AnimeEpisode", "EpisodeNameOverride");

    /// <summary>
    ///   Drops <c>AnimeGroup.GroupName</c>, the name of a group, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeGroupGroupName(object connection)
        => DropReplacedTextColumn("AnimeGroup", "GroupName");

    /// <summary>
    ///   Drops <c>AnimeGroup.Description</c>, the overview of a group, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeGroupDescription(object connection)
        => DropReplacedTextColumn("AnimeGroup", "Description");

    /// <summary>
    ///   Drops <c>AnimeGroup.IsManuallyNamed</c>, whether a user named a group, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeGroupIsManuallyNamed(object connection)
        => DropReplacedTextColumn("AnimeGroup", "IsManuallyNamed");

    /// <summary>
    ///   Drops <c>AnimeGroup.OverrideDescription</c>, whether a user gave a group its overview, with its default constraint,
    ///   once the text store holds what it kept.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeGroupOverrideDescription(object connection)
        => DropReplacedTextColumn("AnimeGroup", "OverrideDescription");

    /// <summary>
    ///   Drops <c>AniDB_Anime.ANNID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeANNID(object connection)
        => DropAnimeResourceColumn("ANNID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.AllCinemaID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeAllCinemaID(object connection)
        => DropAnimeResourceColumn("AllCinemaID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.AnisonID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeAnisonID(object connection)
        => DropAnimeResourceColumn("AnisonID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.SyoboiID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeSyoboiID(object connection)
        => DropAnimeResourceColumn("SyoboiID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.VNDBID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeVNDBID(object connection)
        => DropAnimeResourceColumn("VNDBID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.BangumiID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeBangumiID(object connection)
        => DropAnimeResourceColumn("BangumiID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.LainID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeLainID(object connection)
        => DropAnimeResourceColumn("LainID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.Site_JP</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeSiteJP(object connection)
        => DropAnimeResourceColumn("Site_JP");

    /// <summary>
    ///   Drops <c>AniDB_Anime.Site_EN</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeSiteEN(object connection)
        => DropAnimeResourceColumn("Site_EN");

    /// <summary>
    ///   Drops <c>AniDB_Anime.Wikipedia_ID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeWikipediaID(object connection)
        => DropAnimeResourceColumn("Wikipedia_ID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.WikipediaJP_ID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeWikipediaJPID(object connection)
        => DropAnimeResourceColumn("WikipediaJP_ID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.CrunchyrollID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeCrunchyrollID(object connection)
        => DropAnimeResourceColumn("CrunchyrollID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.FunimationID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeFunimationID(object connection)
        => DropAnimeResourceColumn("FunimationID");

    /// <summary>
    ///   Drops <c>AniDB_Anime.HiDiveID</c>, one resource value per type, with any default constraint,
    ///   now that <c>AniDB_Resource</c> keeps every resource.
    /// </summary>
    /// <param name="connection">The open connection, unused.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAniDB_AnimeHiDiveID(object connection)
        => DropAnimeResourceColumn("HiDiveID");

    /// <summary>
    ///   Drops an <c>AniDB_Anime</c> column that <c>AniDB_Resource</c>
    ///   replaced, with the default constraint older versions may have given it.
    /// </summary>
    /// <param name="column">The column to drop.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropAnimeResourceColumn(string column)
    {
        try
        {
            DropColumnWithDefaultConstraint("AniDB_Anime", column);
            return Tuple.Create<bool, string?>(true, null);
        }
        catch (Exception e)
        {
            return Tuple.Create<bool, string?>(false, e.ToString());
        }
    }

    /// <summary>
    ///   Drops a column the text store replaced, with the default constraint
    ///   older versions may have given it.
    /// </summary>
    /// <param name="table">The table holding the column.</param>
    /// <param name="column">The column to drop.</param>
    /// <returns>Whether the column was dropped, and the error when it was not.</returns>
    private static Tuple<bool, string?> DropReplacedTextColumn(string table, string column)
    {
        try
        {
            DropColumnWithDefaultConstraint(table, column);
            return Tuple.Create<bool, string?>(true, null);
        }
        catch (Exception e)
        {
            return Tuple.Create<bool, string?>(false, e.ToString());
        }
    }

    #endregion
}
