using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   How one table of a rebuilt database was filled.
/// </summary>
/// <param name="Name">The table.</param>
public sealed class RebuiltTable(string Name)
{
    /// <summary>
    ///   The table.
    /// </summary>
    public string Name { get; } = Name;

    /// <summary>
    ///   The rows read from the corrupt file.
    /// </summary>
    public long FromFile { get; set; }

    /// <summary>
    ///   The rows taken from the copy from memory that the file did not give.
    /// </summary>
    public long FromMemory { get; set; }

    /// <summary>
    ///   The keys of the rows left out of the copy from memory, as their saves
    ///   were refused, whose version from the file was kept.
    /// </summary>
    public List<string> LeftOutKeptFromFile { get; } = [];

    /// <summary>
    ///   The keys of the rows left out of the copy from memory, as their saves
    ///   were refused, that the file could not give, so memory's version of
    ///   them was restored, with a change that may have been refused.
    /// </summary>
    public List<string> LeftOutRestoredFromMemory { get; } = [];

    /// <summary>
    ///   Whether reading the file failed before the end of the table.
    /// </summary>
    public bool ReadFailed { get; set; }

    /// <summary>
    ///   The <c>rowid</c> ranges that could not be read, skipped over.
    /// </summary>
    public List<(long From, long To)> LostRanges { get; } = [];

    /// <summary>
    ///   Why the table could not be made or filled, if it could not.
    /// </summary>
    public string? Problem { get; set; }

    /// <summary>
    ///   Where its rows came from.
    /// </summary>
    public string Source => (FromFile > 0, FromMemory > 0) switch
    {
        (true, true) => "salvage+memory",
        (false, true) => "memory",
        _ => "salvage",
    };
}

/// <summary>
///   What rebuilding a corrupt database gave.
/// </summary>
/// <param name="Succeeded">Whether the new database passed its checks.</param>
/// <param name="Path">The new database.</param>
/// <param name="FailureReason">Why it failed, if it did.</param>
/// <param name="SchemaSource">Where the schema came from: the corrupt file, or the copy from memory.</param>
/// <param name="Tables">How each table was filled.</param>
/// <param name="FailedStatements">The indexes, triggers and views that could not be made, and why.</param>
public sealed record SqliteRebuildResult(
    bool Succeeded,
    string Path,
    string? FailureReason,
    string SchemaSource,
    IReadOnlyList<RebuiltTable> Tables,
    IReadOnlyList<(string Name, string Error)> FailedStatements
);

/// <summary>
///   Builds a new database from a corrupt one: its schema, read from the file
///   or else from the copy from memory, the rows the file still gives, and
///   the rows of the copy from memory the file did not give.
/// </summary>
/// <param name="logger">The logger.</param>
public sealed class SqliteRebuild(ILogger logger)
{
    /// <summary>
    ///   The new database's name, in the folder of the set-aside files.
    /// </summary>
    internal const string RebuiltFileName = "recovered.db3";

    /// <summary>
    ///   Rebuilds a database.
    /// </summary>
    /// <param name="original">The corrupt database.</param>
    /// <param name="memoryCopy">The copy from memory, if there is one.</param>
    /// <param name="folder">The folder to build it in.</param>
    /// <param name="salvageWithoutMemoryCopy">Whether the file's readable rows alone may make the new database.</param>
    /// <returns>What it gave.</returns>
    public SqliteRebuildResult Build(string original, SqliteMemoryCopy? memoryCopy, string folder, bool salvageWithoutMemoryCopy)
    {
        var path = Path.Combine(folder, RebuiltFileName);
        var tables = new List<RebuiltTable>();
        var failedStatements = new List<(string, string)>();
        SqliteRebuildResult Fail(string reason, string schemaSource = "none")
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            return new(false, path, reason, schemaSource, tables, failedStatements);
        }

        SqliteConnection? source = null;
        try
        {
            SqliteSchemaSnapshot? schema = null;
            var schemaSource = "the corrupt file";
            try
            {
                source = new SqliteConnection(SqliteNames.ConnectionString(original, SqliteOpenMode.ReadOnly));
                source.Open();
                schema = new(SqliteSchemaSnapshot.ReadEntries(source, "sqlite_master"), null, SqliteSchemaSnapshot.ReadEncoding(source));
            }
            catch (SqliteException ex)
            {
                logger.LogWarning("The schema of the corrupt database could not be read: {Message}", ex.Message);
                source?.Dispose();
                source = null;
            }

            if (schema is null || !schema.Tables.Any())
            {
                if (memoryCopy?.Schema is not { } copied)
                    return Fail(memoryCopy is null
                        ? "its schema could not be read and no copy of it from memory was found"
                        : "its schema could not be read and the copy from memory holds none");
                schema = copied;
                schemaSource = "the copy from memory";
            }

            if (memoryCopy is null && !salvageWithoutMemoryCopy)
                return Fail("no copy of it from memory was found", schemaSource);

            TryDelete(path);
            using var target = new SqliteConnection(SqliteNames.ConnectionString(path, SqliteOpenMode.ReadWriteCreate));
            target.Open();
            // The core makes its database in UTF-16; a copy keeps the encoding of the file it replaces.
            var encoding = schema.Encoding ?? memoryCopy?.Schema?.Encoding ?? "UTF-16";
            SqliteNames.Execute(target, $"PRAGMA encoding = '{encoding.Replace("'", "''", StringComparison.Ordinal)}'");
            SqliteNames.Execute(target, "PRAGMA journal_mode=DELETE");
            SqliteNames.Execute(target, "PRAGMA synchronous=OFF");

            foreach (var entry in schema.Tables)
            {
                var table = new RebuiltTable(entry.Name);
                tables.Add(table);
                try
                {
                    SqliteNames.Execute(target, entry.Sql!);
                }
                catch (SqliteException ex)
                {
                    table.Problem = $"it could not be made: {ex.Message}";
                    logger.LogWarning("The table {Table} could not be made: {Message}", entry.Name, ex.Message);
                }
            }

            // Read on a connection of its own, as an attached database must share the encoding.
            using var memory = memoryCopy is null ? null : new SqliteConnection(SqliteNames.ConnectionString(memoryCopy.Path, SqliteOpenMode.ReadOnly));
            memory?.Open();

            foreach (var entry in schema.Tables)
            {
                var table = tables.First(table => table.Name == entry.Name);
                if (table.Problem is not null || entry.IsVirtual)
                    continue;

                if (source is not null)
                {
                    var copy = SqliteTableCopier.Copy(source, target, entry);
                    table.FromFile = copy.Copied;
                    table.ReadFailed = copy.Failed;
                    table.LostRanges.AddRange(copy.LostRanges);
                    if (copy.Failed)
                        logger.LogWarning("Reading {Table} from the corrupt file failed part-way; copied {Copied} rows, skipped up to {Lost} unreadable ones", entry.Name, copy.Copied, copy.MostRowsLost);
                }

                if (memory is not null && memoryCopy!.Tables.ContainsKey(entry.Name))
                {
                    table.FromMemory = MergeFromMemory(memory, target, entry.Name, table);
                    table.FromMemory += MergeLeftOutRows(memory, target, entry.Name, table);
                }
            }

            memory?.Close();

            foreach (var entry in schema.Others)
            {
                try
                {
                    SqliteNames.Execute(target, entry.Sql!);
                }
                catch (SqliteException ex)
                {
                    // A unique index over salvaged duplicates, say: logged, not fatal.
                    failedStatements.Add((entry.Name, ex.Message));
                    logger.LogWarning("The {Type} {Name} could not be made in the recovered database: {Message}", entry.Type, entry.Name, ex.Message);
                }
            }

            var check = SqliteNames.Check(target, "integrity_check");
            if (!SqliteNames.IsOk(check))
                return Fail($"the recovered database failed its integrity check: {string.Join("; ", check.Take(5))}", schemaSource);

            if (Convert.ToInt64(SqliteNames.Scalar(target, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'Versions'")) is 0)
                return Fail("the recovered database has no Versions table", schemaSource);
            if (Convert.ToInt64(SqliteNames.Scalar(target, "SELECT count(*) FROM Versions")) is 0)
                return Fail("no rows of the Versions table could be recovered", schemaSource);

            target.Close();
            source?.Dispose();
            source = null;
            SqliteConnection.ClearAllPools();
            return new(true, path, null, schemaSource, tables, failedStatements);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            source?.Dispose();
            source = null;
            return Fail($"building the recovered database failed: {ex.Message}");
        }
        finally
        {
            source?.Dispose();
        }
    }

    /// <summary>
    ///   Adds the rows of the copy from memory whose primary keys the table
    ///   does not have yet.
    /// </summary>
    /// <returns>The rows added.</returns>
    private long MergeFromMemory(SqliteConnection memory, SqliteConnection target, string table, RebuiltTable report)
    {
        var targetColumns = SqliteNames.Columns(target, "main", table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shared = SqliteNames.Columns(memory, "main", table).Where(targetColumns.Contains).ToList();
        if (shared.Count is 0)
            return 0;

        try
        {
            using var insert = SqliteTableCopier.PrepareInsert(target, table, shared);
            using var read = memory.CreateCommand();
            read.CommandText = $"SELECT 0, {SqliteNames.QuoteAll(shared)} FROM {SqliteNames.Quote(table)}";
            using var reader = read.ExecuteReader();
            long added = 0;
            var batch = new List<object?[]>(SqliteTableCopier.BatchSize);
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (var index = 0; index < row.Length; index++)
                    row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                batch.Add(row);
                if (batch.Count < SqliteTableCopier.BatchSize)
                    continue;
                added += SqliteTableCopier.Insert(target, insert, batch, explicitRowID: false);
                batch.Clear();
            }

            return added + SqliteTableCopier.Insert(target, insert, batch, explicitRowID: false);
        }
        catch (SqliteException ex)
        {
            report.Problem = $"the rows from memory could not be added: {ex.Message}";
            logger.LogWarning("The rows from memory of {Table} could not be added: {Message}", table, ex.Message);
            return 0;
        }
    }

    /// <summary>
    ///   Adds memory's version of the rows left out of the copy from memory,
    ///   last, for the keys neither the file nor the other rows from memory
    ///   gave, noting which were restored and which kept the file's version.
    /// </summary>
    /// <returns>The rows added.</returns>
    private long MergeLeftOutRows(SqliteConnection memory, SqliteConnection target, string table, RebuiltTable report)
    {
        // Copies written before the left-out rows were kept have no such table.
        var name = SqliteMemoryCopy.LeftOutRowsTable(table);
        if (Convert.ToInt64(SqliteNames.Scalar(memory, $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{name.Replace("'", "''", StringComparison.Ordinal)}'")) is 0)
            return 0;

        var targetColumns = SqliteNames.Columns(target, "main", table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shared = SqliteNames.Columns(memory, "main", name)
            .Where(column => !column.Equals(SqliteMemoryCopy.LeftOutKeyColumn, StringComparison.OrdinalIgnoreCase) && targetColumns.Contains(column))
            .ToList();
        if (shared.Count is 0)
            return 0;

        try
        {
            using var insert = SqliteTableCopier.PrepareInsert(target, table, shared);
            using var read = memory.CreateCommand();
            read.CommandText = $"SELECT {SqliteNames.Quote(SqliteMemoryCopy.LeftOutKeyColumn)}, {SqliteNames.QuoteAll(shared)} FROM {SqliteNames.Quote(name)}";
            using var reader = read.ExecuteReader();
            using var transaction = target.BeginTransaction();
            insert.Transaction = transaction;
            var restored = new List<string>();
            var kept = new List<string>();
            while (reader.Read())
            {
                var key = reader.IsDBNull(0) ? string.Empty : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty;
                for (var index = 0; index < shared.Count; index++)
                    insert.Parameters[index].Value = reader.IsDBNull(index + 1) ? DBNull.Value : reader.GetValue(index + 1);

                // Ignored when the file or the other rows from memory gave the key: their version wins.
                (insert.ExecuteNonQuery() > 0 ? restored : kept).Add(key);
            }

            transaction.Commit();
            insert.Transaction = null;
            report.LeftOutRestoredFromMemory.AddRange(restored);
            report.LeftOutKeptFromFile.AddRange(kept);
            return restored.Count;
        }
        catch (SqliteException ex)
        {
            report.Problem = $"the left-out rows from memory could not be added: {ex.Message}";
            logger.LogWarning("The left-out rows from memory of {Table} could not be added: {Message}", table, ex.Message);
            return 0;
        }
    }

    private static void TryDelete(string path)
    {
        foreach (var file in new[] { path, $"{path}-journal", $"{path}-wal", $"{path}-shm" })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
