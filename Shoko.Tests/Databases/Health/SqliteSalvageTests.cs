using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Server.Databases;
using Shoko.Server.Databases.Recovery;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Databases.Health;

public sealed class SqliteSalvageTests : IDisposable
{
    private const int Rows = 3000;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "shoko-salvage-" + Guid.NewGuid().ToString("N"));

    private readonly string _database;

    public SqliteSalvageTests()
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
    public void SalvagesTheReadableRowsAroundCorruptPages()
    {
        using (var connection = Open(_database))
        {
            Execute(connection, "PRAGMA journal_mode=DELETE");
            Execute(connection, "CREATE TABLE Versions (VersionsID INTEGER PRIMARY KEY AUTOINCREMENT, VersionType TEXT NOT NULL, VersionValue TEXT NOT NULL)");
            Execute(connection, "INSERT INTO Versions (VersionType, VersionValue) VALUES ('Database', '1')");
            Execute(connection, "CREATE TABLE Thing (ThingID INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL)");
            Execute(connection, "CREATE TABLE Pair (Left INTEGER NOT NULL, Right INTEGER NOT NULL, PRIMARY KEY (Left, Right)) WITHOUT ROWID");
            Execute(connection, "INSERT INTO Pair VALUES (1, 2), (3, 4)");
            using (var transaction = connection.BeginTransaction())
            {
                for (var id = 1; id <= Rows; id++)
                    Execute(connection, $"INSERT INTO Thing (ThingID, Name) VALUES ({id}, 'Thing {id} {new string('x', 300)}')");
                transaction.Commit();
            }

            // Made last, so its pages are at the end of the file, away from the table's.
            Execute(connection, "CREATE INDEX IX_Thing_Name ON Thing(Name)");
        }

        // Garble a run of the table's pages in the middle of the file.
        SqliteConnection.ClearAllPools();
        var pageSize = 4096;
        var pages = new FileInfo(_database).Length / pageSize;
        using (var stream = new FileStream(_database, FileMode.Open, FileAccess.Write))
        {
            stream.Position = pages / 3 * pageSize;
            stream.Write(Enumerable.Repeat((byte)0xA5, pageSize * 3).ToArray());
        }

        var failure = Assert.Throws<SqliteException>(() => Scalar(_database, "SELECT sum(length(Name)) FROM Thing"));
        Assert.True(SqliteCorruption.TryGetErrorCode(failure, out var errorCode));
        Assert.Equal(SqliteCorruption.CorruptErrorCode, errorCode);

        // Every row that reads by itself must be salvaged, the first one after the damage most of all.
        var readable = ReadableRowIDs(_database, Rows);
        var firstLost = Enumerable.Range(1, Rows).First(id => !readable.Contains(id));
        var firstAfterDamage = readable.Where(id => id > firstLost).Min();

        var outcome = new SqliteRecovery(NullLogger.Instance, _ => { }).Recover(_database, errorCode, DateTime.UtcNow);

        Assert.True(outcome.Succeeded, outcome.FailureReason);
        var salvaged = (long)Scalar(_database, "SELECT count(*) FROM Thing")!;
        Assert.InRange(salvaged, Rows / 2, Rows - 1);
        Assert.Equal(1L, Scalar(_database, $"SELECT count(*) FROM Thing WHERE ThingID = {firstAfterDamage}"));
        Assert.Equal(readable.Count, salvaged);
        Assert.Equal(readable.Order(), ReadableRowIDs(_database, Rows).Order());
        Assert.Equal(Rows, (long)Scalar(_database, "SELECT max(ThingID) FROM Thing")!);
        Assert.Equal(1L, Scalar(_database, "SELECT count(*) FROM Versions"));
        Assert.Equal(2L, Scalar(_database, "SELECT count(*) FROM Pair"));
        Assert.Equal("ok", Scalar(_database, "PRAGMA integrity_check"));
        Assert.Equal(1L, Scalar(_database, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_Thing_Name'"));

        var report = File.ReadAllText(Path.Combine(outcome.OriginalsFolder!, "recovery.txt"));
        Assert.Contains($"Thing\t{salvaged}\t{salvaged}\t0\tsalvage\treading the file failed part-way; unreadable rowids: ", report);
        Assert.Contains("Schema read from the corrupt file", report);
        Assert.True(File.Exists(Path.Combine(outcome.OriginalsFolder!, "Shoko.db3")));
    }

    [Fact]
    public void FailsWhenTheSchemaCannotBeRead()
    {
        SqliteRecoveryTests.CreateDatabase(_database, 10);
        SqliteRecoveryTests.DestroyHeader(_database);

        var outcome = new SqliteRecovery(NullLogger.Instance, _ => { }).Recover(_database, SqliteCorruption.CorruptErrorCode, DateTime.UtcNow);

        Assert.False(outcome.Succeeded);
        Assert.Contains("schema could not be read", outcome.FailureReason);
    }

    [Fact]
    public void ClassifiesIndexOnlyDamage()
    {
        Assert.Equal(["IX_A", "IX_B"], SqliteIndexRepair.FindBrokenIndexes([
            "row 5 missing from index IX_A",
            "row 6 missing from index IX_A",
            "wrong # of entries in index IX_B",
        ]));
        Assert.Empty(SqliteIndexRepair.FindBrokenIndexes(["ok"])!);
        Assert.Null(SqliteIndexRepair.FindBrokenIndexes([
            "row 5 missing from index IX_A",
            "*** in database main ***\nPage 12: btreeInitPage() returns error code 11",
        ]));
        Assert.Null(SqliteIndexRepair.FindBrokenIndexes(["NULL value in Thing.Name"]));
        Assert.Null(SqliteIndexRepair.FindBrokenIndexes(["non-unique entry in index UIX_A"]));
    }

    [Fact]
    public void RebuildsABrokenIndex()
    {
        using (var connection = Open(_database))
        {
            Execute(connection, "CREATE TABLE Thing (ThingID INTEGER PRIMARY KEY, A INTEGER NOT NULL, B INTEGER NOT NULL)");
            Execute(connection, "CREATE INDEX IX_Thing ON Thing(B)");
            for (var id = 1; id <= 20; id++)
                Execute(connection, $"INSERT INTO Thing VALUES ({id}, {id}, {100 + id})");

            // Point the index at another column, so its entries no longer match the rows.
            Execute(connection, "PRAGMA writable_schema=ON");
            Execute(connection, "UPDATE sqlite_master SET sql = 'CREATE INDEX IX_Thing ON Thing(A)' WHERE name = 'IX_Thing'");
            Execute(connection, "PRAGMA writable_schema=OFF");
        }

        SqliteConnection.ClearAllPools();
        var lines = Check(_database);
        Assert.Equal(["IX_Thing"], SqliteIndexRepair.FindBrokenIndexes(lines));

        var result = SqliteIndexRepair.TryRepair(_database, TestContext.Current.CancellationToken);

        Assert.True(result.Repaired, result.Reason);
        Assert.Equal(["IX_Thing"], result.Indexes);
        Assert.Equal(["ok"], Check(_database));
    }

    [Fact]
    public void RecreatesAnIndexWhoseDefinitionChangedFromTheStartUpSchema()
    {
        const string original = "CREATE INDEX IX_Thing ON Thing(B)";
        using (var connection = Open(_database))
        {
            Execute(connection, "CREATE TABLE Thing (ThingID INTEGER PRIMARY KEY, A INTEGER NOT NULL, B INTEGER NOT NULL)");
            Execute(connection, original);
            for (var id = 1; id <= 20; id++)
                Execute(connection, $"INSERT INTO Thing VALUES ({id}, {id}, {100 + id})");
        }

        var schema = SqliteRecoveryTests.ReadSchema(_database);
        using (var connection = Open(_database))
        {
            // Damage the definition itself, so a REINDEX would keep the wrong one.
            Execute(connection, "PRAGMA writable_schema=ON");
            Execute(connection, "UPDATE sqlite_master SET sql = 'CREATE INDEX IX_Thing ON Thing(A)' WHERE name = 'IX_Thing'");
            Execute(connection, "PRAGMA writable_schema=OFF");
        }

        SqliteConnection.ClearAllPools();
        var result = SqliteIndexRepair.TryRepair(_database, schema, TestContext.Current.CancellationToken);

        Assert.True(result.Repaired, result.Reason);
        Assert.Equal(["IX_Thing"], result.Indexes);
        Assert.Equal(["IX_Thing"], result.Recreated);
        Assert.Equal(original, Scalar(_database, "SELECT sql FROM sqlite_master WHERE name = 'IX_Thing'"));
        Assert.Equal(["ok"], Check(_database));
    }

    [Fact]
    public void LeavesDamageOutsideTheIndexes()
    {
        SqliteRecoveryTests.CreateDatabase(_database, 10);

        var result = SqliteIndexRepair.TryRepair(_database, TestContext.Current.CancellationToken);

        Assert.False(result.Repaired);
        Assert.Contains("found nothing wrong", result.Reason);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    /// <summary>
    ///   The rows of <c>Thing</c> that read one by one.
    /// </summary>
    internal static System.Collections.Generic.HashSet<int> ReadableRowIDs(string path, int rows)
    {
        var readable = new System.Collections.Generic.HashSet<int>();
        using var connection = Open(path);
        for (var id = 1; id <= rows; id++)
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT Name FROM Thing WHERE rowid = {id}";
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    _ = reader.GetValue(0);
                    readable.Add(id);
                }
            }
            catch (SqliteException)
            {
            }
        }

        return readable;
    }

    private static object? Scalar(string path, string sql)
        => SqliteRecoveryTests.Scalar(path, sql);

    private static string[] Check(string path)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        using var reader = command.ExecuteReader();
        var lines = new System.Collections.Generic.List<string>();
        while (reader.Read())
            lines.Add(reader.GetString(0));
        return [.. lines];
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
