using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentNHibernate.Cfg;
using FluentNHibernate.Cfg.Db;
using FluentNHibernate.Mapping;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NHibernate;
using Shoko.Server.Databases;
using Shoko.Server.Databases.Recovery;
using Shoko.Server.Repositories;
using Shoko.Server.Repositories.NHibernate;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Databases.Health;

public sealed class SqliteRecoveryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "shoko-recovery-" + Guid.NewGuid().ToString("N"));

    private readonly string _database;

    public SqliteRecoveryTests()
    {
        Directory.CreateDirectory(_folder);
        _database = Path.Combine(_folder, "Shoko.db3");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TemporaryDirectory.Delete(_folder);
    }

    [Fact]
    public void LeavesAHealthyFileUntouched()
    {
        CreateDatabase(_database, 50);
        var before = File.ReadAllBytes(_database);

        Assert.True(SqliteRecovery.QuickCheck(_database, out var readOnlyLines, out var readOnlyCode));
        Assert.Equal(["ok"], readOnlyLines);
        Assert.Null(readOnlyCode);
        Assert.True(SqliteRecovery.TryCheckpointAndQuickCheck(_database, out var lines));
        Assert.Equal(["ok"], lines);
        Assert.Equal(before, File.ReadAllBytes(_database));

        var outcome = Recover(SqliteCorruption.CorruptErrorCode);
        Assert.True(outcome.Succeeded);
        Assert.Equal(before, File.ReadAllBytes(_database));
        Assert.True(File.Exists(Path.Combine(outcome.OriginalsFolder!, "Shoko.db3")));
    }

    [Fact]
    public void ChecksAClosedWalDatabaseWithoutMakingFiles()
    {
        CreateDatabase(_database, 50);
        using (var connection = new SqliteConnection($"Data Source={_database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL";
            command.ExecuteNonQuery();
        }

        Assert.False(File.Exists(_database + "-wal"));
        Assert.True(SqliteRecovery.HasNoPendingLog(_database));
        Assert.True(SqliteRecovery.QuickCheck(_database, out var lines, out _));
        Assert.Equal(["ok"], lines);
        Assert.False(File.Exists(_database + "-wal"));
        Assert.False(File.Exists(_database + "-shm"));

        DestroyHeader(_database);
        Assert.False(SqliteRecovery.QuickCheck(_database, out _, out var errorCode));
        Assert.Equal(SqliteCorruption.NotADatabaseErrorCode, errorCode);
        Assert.False(File.Exists(_database + "-wal"));
        Assert.False(File.Exists(_database + "-shm"));
    }

    [Fact]
    public void KeepsTheOriginalsOfADestroyedHeaderWithoutACopyFromMemory()
    {
        CreateDatabase(_database, 50);
        DestroyHeader(_database);
        var broken = File.ReadAllBytes(_database);
        var backups = Path.Combine(_folder, "DatabaseBackup");
        Directory.CreateDirectory(backups);
        var backup = Path.Combine(backups, "_123_202611010000.db3");
        File.WriteAllBytes(backup, [1, 2, 3]);
        File.SetLastWriteTimeUtc(backup, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));

        var failure = Assert.Throws<SqliteException>(() => Count(_database, "Thing"));
        Assert.True(SqliteCorruption.TryGetErrorCode(failure, out var errorCode));
        Assert.Equal(SqliteCorruption.NotADatabaseErrorCode, errorCode);
        Assert.False(SqliteRecovery.QuickCheck(_database, out _, out var quickCheckCode));
        Assert.Equal(SqliteCorruption.NotADatabaseErrorCode, quickCheckCode);

        var outcome = Recover(errorCode);

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.Attempted);
        Assert.Equal(broken, File.ReadAllBytes(_database));
        Assert.Equal(broken, File.ReadAllBytes(Path.Combine(outcome.OriginalsFolder!, "Shoko.db3")));

        var newest = SqliteBackups.FindNewest(backups, DateTime.UtcNow);
        var exception = new DatabaseCorruptedException(errorCode, _database, outcome.OriginalsFolder, newest?.Path, newest?.WrittenAt, outcome.Attempted, outcome.FailureReason, failure);
        Assert.Equal(backup, exception.NewestBackupPath);
        Assert.Equal(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), exception.NewestBackupTime);
        Assert.Contains(_database, exception.Message);
        Assert.Contains(outcome.OriginalsFolder!, exception.Message);
        Assert.Contains(backup, exception.Message);
        Assert.Contains("2026-11-01 00:00 UTC", exception.Message);
        Assert.Contains("file is not a database", exception.Message);
        Assert.Same(failure, exception.InnerException);

        // A later start in failure mode copies nothing again.
        Assert.Equal(outcome.OriginalsFolder, SqliteRecovery.SetAsideOriginals(_database, DateTime.UtcNow.AddMinutes(1)));
    }

    [Fact]
    public void RebuildsADestroyedFileFromTheCopyFromMemory()
    {
        CreateDatabase(_database, 50);
        var schema = ReadSchema(_database);
        var corruptedAt = DateTime.UtcNow;
        var copyFolder = Path.Combine(_folder, "corrupt-" + corruptedAt.ToString("yyyyMMdd'T'HHmmss'Z'"));
        Directory.CreateDirectory(copyFolder);
        var rows = Enumerable.Range(1, 50).Select(id => new object?[] { id, $"Thing {id}", id % 2 }).ToList();
        var copy = SqliteMemoryCopy.Write(
            Path.Combine(copyFolder, "from-memory.db3"),
            _database,
            SqliteCorruption.NotADatabaseErrorCode,
            schema,
            [MemoryTable.FromValues("Thing", ["ThingID", "Name", "Flag"], ["ThingID"], rows)],
            [("Text", "its cache holds no mapped rows")],
            TestContext.Current.CancellationToken
        );
        Assert.Equal(50, copy.Tables["Thing"].RowCount);
        Assert.Equal("start-up", copy.Tables["Versions"].Source);
        DestroyHeader(_database);

        var outcome = Recover(SqliteCorruption.NotADatabaseErrorCode);

        Assert.True(outcome.Succeeded, outcome.FailureReason);
        Assert.Equal(copyFolder, outcome.OriginalsFolder);
        Assert.Equal(50, Count(_database, "Thing"));
        Assert.Equal(2, Count(_database, "Versions"));
        Assert.Equal(0, Count(_database, "Uncached"));
        Assert.Equal("Thing 7", Scalar(_database, "SELECT Name FROM Thing WHERE ThingID = 7"));
        Assert.Equal(1L, Scalar(_database, "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_Thing_Name'"));
        var report = File.ReadAllText(Path.Combine(copyFolder, "recovery.txt"));
        Assert.Contains("Thing\t50\t0\t50\tmemory", report);
        Assert.Contains("Schema read from the copy from memory", report);
        Assert.Contains("Text\tits cache holds no mapped rows", report);
        Assert.True(File.Exists(Path.Combine(copyFolder, "Shoko.db3")));
        Assert.True(File.Exists(Path.Combine(copyFolder, "Shoko.db3.replaced")));

        // Used once; a later corruption never goes back to it.
        Assert.Null(SqliteMemoryCopy.FindUsable(_database));
    }

    [Fact]
    public void LeavesACopyBehindOnceTheDatabaseLoadsAgain()
    {
        CreateDatabase(_database, 5);
        var copyFolder = Path.Combine(_folder, "corrupt-20261101T000000Z");
        Directory.CreateDirectory(copyFolder);
        SqliteMemoryCopy.Write(Path.Combine(copyFolder, "from-memory.db3"), _database, 11, ReadSchema(_database), [], [], TestContext.Current.CancellationToken);
        Assert.NotNull(SqliteMemoryCopy.FindUsable(_database));

        Assert.Single(SqliteMemoryCopy.MarkSuperseded(_database, "a test"));

        Assert.Null(SqliteMemoryCopy.FindUsable(_database));
    }

    [Fact]
    public void CopiesTheCachesThroughTheMapping()
    {
        CreateDatabase(_database, 0);
        using var sessionFactory = Fluently.Configure()
            .Database(MsSqliteConfiguration.Standard.ConnectionString($"data source={_database}"))
            .Mappings(mappings => mappings.FluentMappings.Add<ThingMap>())
            .BuildSessionFactory();
        var things = new List<Thing>
        {
            new() { ThingID = 3, Name = "Three", Flag = true, Kind = ThingKind.Second, At = new DateTime(2026, 1, 2, 3, 4, 5) },
            new() { ThingID = 9, Name = "Nine", Flag = false, Kind = ThingKind.First, At = null },
        };
        using var session = sessionFactory.OpenStatelessSession();

        var (tables, skipped) = CachedRepositoryTables.Build(sessionFactory, session.GetSessionImplementation(), [new ThingCache(things), new UnmappedCache()]);

        var table = Assert.Single(tables);
        Assert.Equal("Thing", table.Name);
        Assert.Equal(["ThingID", "Name", "Flag", "Kind", "At"], table.Columns);
        Assert.Equal(["ThingID"], table.KeyColumns);
        Assert.Contains(skipped, entry => entry.Table == nameof(UnmappedCache));

        var copyPath = Path.Combine(_folder, "from-memory.db3");
        SqliteMemoryCopy.Write(copyPath, _database, 11, null, tables, skipped, TestContext.Current.CancellationToken);
        Assert.Equal(2L, Scalar(copyPath, "SELECT count(*) FROM Thing"));
        Assert.Equal("Three", Scalar(copyPath, "SELECT Name FROM Thing WHERE ThingID = 3"));
        Assert.Equal(1L, Scalar(copyPath, "SELECT Flag FROM Thing WHERE ThingID = 3"));
        Assert.Equal(1L, Scalar(copyPath, "SELECT Kind FROM Thing WHERE ThingID = 3"));
        Assert.Null(Scalar(copyPath, "SELECT At FROM Thing WHERE ThingID = 9"));

        // The values read back through the mapping as they were.
        SqliteConnection.ClearAllPools();
        File.Delete(_database);
        File.Copy(copyPath, _database);
        using var reader = sessionFactory.OpenSession();
        var three = reader.Get<Thing>(3);
        Assert.Equal("Three", three.Name);
        Assert.True(three.Flag);
        Assert.Equal(ThingKind.Second, three.Kind);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), three.At);
    }

    private SqliteRecoveryOutcome Recover(int errorCode)
        => new SqliteRecovery(NullLogger.Instance, _ => { }).Recover(_database, errorCode, DateTime.UtcNow);

    internal static void CreateDatabase(string path, int rows, int padding = 0)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        Execute(connection, "PRAGMA journal_mode=DELETE");
        Execute(connection, "CREATE TABLE Versions (VersionsID INTEGER PRIMARY KEY AUTOINCREMENT, VersionType TEXT NOT NULL, VersionValue TEXT NOT NULL)");
        Execute(connection, "INSERT INTO Versions (VersionType, VersionValue) VALUES ('Database', '1'), ('Database', '2')");
        Execute(connection, "CREATE TABLE Thing (ThingID INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Flag INTEGER NOT NULL, Kind INTEGER NULL, At DATETIME NULL)");
        Execute(connection, "CREATE INDEX IX_Thing_Name ON Thing(Name)");
        Execute(connection, "CREATE TABLE Uncached (UncachedID INTEGER PRIMARY KEY, Value TEXT)");
        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO Thing (ThingID, Name, Flag) VALUES ($id, $name, $flag)";
        var id = insert.Parameters.Add("$id", SqliteType.Integer);
        var name = insert.Parameters.Add("$name", SqliteType.Text);
        var flag = insert.Parameters.Add("$flag", SqliteType.Integer);
        for (var index = 1; index <= rows; index++)
        {
            id.Value = index;
            name.Value = $"Thing {index}" + new string('x', padding);
            flag.Value = index % 2;
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    internal static void DestroyHeader(string path)
    {
        SqliteConnection.ClearAllPools();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
        stream.Write(Enumerable.Repeat((byte)0x5A, 100).ToArray());
    }

    internal static long Count(string path, string table)
        => (long)Scalar(path, $"SELECT count(*) FROM {table}")!;

    internal static object? Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    internal static SqliteSchemaSnapshot ReadSchema(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return SqliteSchemaSnapshot.Read(connection);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public enum ThingKind
    {
        First = 0,
        Second = 1,
    }

    public class Thing
    {
        public virtual int ThingID { get; set; }

        public virtual string Name { get; set; } = string.Empty;

        public virtual bool Flag { get; set; }

        public virtual ThingKind Kind { get; set; }

        public virtual DateTime? At { get; set; }
    }

    public sealed class ThingMap : ClassMap<Thing>
    {
        public ThingMap()
        {
            Table("Thing");
            Not.LazyLoad();
            Id(x => x.ThingID);
            Map(x => x.Name).Not.Nullable();
            Map(x => x.Flag).Not.Nullable();
            Map(x => x.Kind).CustomType<ThingKind>();
            Map(x => x.At);
        }
    }

    private sealed class ThingCache(IReadOnlyList<Thing> rows) : ICachedRepository, ICachedRowSource
    {
        public Type EntityType => typeof(Thing);

        public IReadOnlyList<object> GetCachedRows() => rows;

        public void Populate(bool displayName = true, CancellationToken cancellationToken = default) { }

        public void Populate(ISessionWrapper session, bool displayName = true, CancellationToken cancellationToken = default) { }

        public void PopulateIndexes() { }

        public void RegenerateDb() { }

        public void PostProcess() { }
    }

    private sealed class UnmappedCache : ICachedRepository
    {
        public void Populate(bool displayName = true, CancellationToken cancellationToken = default) { }

        public void Populate(ISessionWrapper session, bool displayName = true, CancellationToken cancellationToken = default) { }

        public void PopulateIndexes() { }

        public void RegenerateDb() { }

        public void PostProcess() { }
    }
}
