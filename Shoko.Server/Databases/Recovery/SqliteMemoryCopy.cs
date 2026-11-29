using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   The emergency copy of a corrupt database: what the cached repositories
///   held when it turned read-only, written into a fresh SQLite file next to
///   it, as plain rows without indexes, with the schema read at start-up so
///   the next start can make a database of it again.
/// </summary>
public sealed class SqliteMemoryCopy
{
    private const string InfoTable = "shoko_recovery_info";

    private const string TablesTable = "shoko_recovery_tables";

    private const string SkippedTable = "shoko_recovery_skipped";

    private const string LeftOutTable = "shoko_recovery_left_out";

    private const string LeftOutRowsTablePrefix = "shoko_recovery_left_out_rows_";

    /// <summary>
    ///   The column of a table of left-out rows holding each row's key, as
    ///   <see cref="LeftOut"/> names it.
    /// </summary>
    internal const string LeftOutKeyColumn = "shoko_recovery_key";

    private SqliteMemoryCopy(
        string path,
        string databasePath,
        DateTime writtenAt,
        int errorCode,
        IReadOnlyDictionary<string, MemoryCopyTable> tables,
        IReadOnlyList<(string Table, string Reason)> skipped,
        IReadOnlyList<(string Table, string Key)> leftOut,
        SqliteSchemaSnapshot? schema
    )
    {
        Path = path;
        DatabasePath = databasePath;
        WrittenAt = writtenAt;
        ErrorCode = errorCode;
        Tables = tables;
        Skipped = skipped;
        LeftOut = leftOut;
        Schema = schema;
    }

    /// <summary>
    ///   The copy's file.
    /// </summary>
    public string Path { get; }

    /// <summary>
    ///   The database it is a copy of.
    /// </summary>
    public string DatabasePath { get; }

    /// <summary>
    ///   When it was written, in UTC.
    /// </summary>
    public DateTime WrittenAt { get; }

    /// <summary>
    ///   The SQLite error code that turned the database read-only.
    /// </summary>
    public int ErrorCode { get; }

    /// <summary>
    ///   The tables it holds, by name, ignoring case.
    /// </summary>
    public IReadOnlyDictionary<string, MemoryCopyTable> Tables { get; }

    /// <summary>
    ///   The cached tables it could not hold, and why.
    /// </summary>
    public IReadOnlyList<(string Table, string Reason)> Skipped { get; }

    /// <summary>
    ///   The cached rows left out of the tables it holds, by table and
    ///   primary key: their saves were refused while the database was
    ///   read-only, so memory may hold changes the file never took, and the
    ///   file's version of them wins at the rebuild. Memory's version of them
    ///   is kept apart, in <see cref="LeftOutRowsTable"/>, as the fallback
    ///   for a row the file cannot give; copies written before that hold none.
    /// </summary>
    public IReadOnlyList<(string Table, string Key)> LeftOut { get; }

    /// <summary>
    ///   The database's schema as read at start-up, if it was.
    /// </summary>
    public SqliteSchemaSnapshot? Schema { get; }

    /// <summary>
    ///   The table of a copy holding memory's version of the rows left out
    ///   of a table, with their keys in <see cref="LeftOutKeyColumn"/>.
    /// </summary>
    /// <param name="table">The table the rows were left out of.</param>
    /// <returns>The table's name.</returns>
    internal static string LeftOutRowsTable(string table)
        => LeftOutRowsTablePrefix + table;

    /// <summary>
    ///   Writes an emergency copy.
    /// </summary>
    /// <param name="path">The file to write; it must not exist.</param>
    /// <param name="databasePath">The database it is a copy of.</param>
    /// <param name="errorCode">The SQLite error code that turned the database read-only.</param>
    /// <param name="schema">The database's schema as read at start-up, if it was.</param>
    /// <param name="tables">The tables to copy.</param>
    /// <param name="skipped">The cached tables left out, and why.</param>
    /// <param name="cancellationToken">Stops the copy; the partial file is removed.</param>
    /// <returns>The copy, read back.</returns>
    public static SqliteMemoryCopy Write(
        string path,
        string databasePath,
        int errorCode,
        SqliteSchemaSnapshot? schema,
        IReadOnlyList<MemoryTable> tables,
        IReadOnlyList<(string Table, string Reason)> skipped,
        CancellationToken cancellationToken = default
    )
    {
        var partial = path + ".partial";
        if (File.Exists(partial))
            File.Delete(partial);

        var allSkipped = skipped.ToList();
        try
        {
            using (var connection = new SqliteConnection(SqliteNames.ConnectionString(partial, SqliteOpenMode.ReadWriteCreate)))
            {
                connection.Open();
                SqliteNames.Execute(connection, "PRAGMA journal_mode=OFF");
                SqliteNames.Execute(connection, "PRAGMA synchronous=OFF");
                SqliteNames.Execute(connection, $"CREATE TABLE {InfoTable} (key TEXT PRIMARY KEY, value TEXT)");
                SqliteNames.Execute(connection, $"CREATE TABLE {TablesTable} (name TEXT PRIMARY KEY, source TEXT, row_count INTEGER, key_columns TEXT)");
                SqliteNames.Execute(connection, $"CREATE TABLE {SkippedTable} (name TEXT, reason TEXT)");
                SqliteNames.Execute(connection, $"CREATE TABLE {LeftOutTable} (name TEXT, key TEXT)");
                SqliteNames.Execute(connection, $"CREATE TABLE {SqliteSchemaSnapshot.SchemaTable} (type TEXT, name TEXT, tbl_name TEXT, sql TEXT)");

                using (var transaction = connection.BeginTransaction())
                {
                    foreach (var entry in schema?.Entries ?? [])
                        Insert(connection, SqliteSchemaSnapshot.SchemaTable, ["type", "name", "tbl_name", "sql"], [entry.Type, entry.Name, entry.TableName, entry.Sql]);
                    transaction.Commit();
                }

                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var table in tables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!written.Add(table.Name))
                    {
                        allSkipped.Add((table.Name, "more than one cache maps to it"));
                        continue;
                    }

                    try
                    {
                        var count = WriteTable(connection, table, cancellationToken);
                        if (table is { LeftOutKeys: { Count: > 0 } keys, LeftOutRows: { } rows } && rows.Count == keys.Count)
                            WriteLeftOutRows(connection, table, keys, rows, cancellationToken);
                        Insert(connection, TablesTable, ["name", "source", "row_count", "key_columns"], [table.Name, "memory", count, string.Join(',', table.KeyColumns)]);
                        foreach (var key in table.LeftOutKeys ?? [])
                            Insert(connection, LeftOutTable, ["name", "key"], [table.Name, key]);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        SqliteNames.Execute(connection, $"DROP TABLE IF EXISTS {SqliteNames.Quote(table.Name)}");
                        SqliteNames.Execute(connection, $"DROP TABLE IF EXISTS {SqliteNames.Quote(LeftOutRowsTable(table.Name))}");
                        written.Remove(table.Name);
                        allSkipped.Add((table.Name, $"its rows could not be written: {ex.Message}"));
                    }
                }

                // The versions are not cached; the copy read at start-up stands in for them.
                if (schema?.Versions is { } versions && !written.Contains(versions.Name))
                {
                    var table = MemoryTable.FromValues(versions.Name, versions.Columns, [], versions.Rows);
                    var count = WriteTable(connection, table, cancellationToken);
                    Insert(connection, TablesTable, ["name", "source", "row_count", "key_columns"], [versions.Name, "start-up", count, string.Empty]);
                }

                foreach (var (table, reason) in allSkipped)
                    Insert(connection, SkippedTable, ["name", "reason"], [table, reason]);

                Insert(connection, InfoTable, ["key", "value"], ["database_path", databasePath]);
                Insert(connection, InfoTable, ["key", "value"], ["error_code", errorCode.ToString(CultureInfo.InvariantCulture)]);
                if (schema?.Encoding is { } encoding)
                    Insert(connection, InfoTable, ["key", "value"], ["encoding", encoding]);
                Insert(connection, InfoTable, ["key", "value"], ["written_at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)]);
            }

            File.Move(partial, path);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }

        return Open(path) ?? throw new InvalidDataException($"The copy written to \"{path}\" could not be read back.");
    }

    /// <summary>
    ///   Reads an emergency copy.
    /// </summary>
    /// <param name="path">The copy.</param>
    /// <returns>The copy, or <c>null</c> when it is not a complete one.</returns>
    public static SqliteMemoryCopy? Open(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            using var connection = new SqliteConnection(SqliteNames.ConnectionString(path, SqliteOpenMode.ReadOnly));
            connection.Open();
            var info = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT key, value FROM {InfoTable}";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    info[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            }

            if (!info.TryGetValue("database_path", out var databasePath) || !info.TryGetValue("written_at", out var writtenAt))
                return null;

            var tables = new Dictionary<string, MemoryCopyTable>(StringComparer.OrdinalIgnoreCase);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT name, source, row_count, key_columns FROM {TablesTable}";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var keyColumns = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                    tables[reader.GetString(0)] = new(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetInt64(2),
                        keyColumns.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    );
                }
            }

            var skipped = new List<(string, string)>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT name, reason FROM {SkippedTable}";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    skipped.Add((reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
            }

            // Copies written before rows were left out have no such table.
            var leftOut = new List<(string, string)>();
            if (SqliteNames.Scalar(connection, $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{LeftOutTable}'") is long and > 0)
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT name, key FROM {LeftOutTable}";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    leftOut.Add((reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
            }

            var entries = SqliteSchemaSnapshot.ReadEntries(connection, SqliteSchemaSnapshot.SchemaTable);
            var errorCode = info.TryGetValue("error_code", out var code) && int.TryParse(code, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            return new(
                path,
                databasePath,
                DateTime.Parse(writtenAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                errorCode,
                tables,
                skipped,
                leftOut,
                entries.Count > 0 ? new(entries, null, info.GetValueOrDefault("encoding")) : null
            );
        }
        catch (SqliteException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    ///   Finds the newest emergency copy of a database that no start or
    ///   repair has left behind yet.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    /// <returns>The copy, or <c>null</c> when there is none.</returns>
    public static SqliteMemoryCopy? FindUsable(string databasePath)
    {
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(databasePath));
        if (folder is null || !Directory.Exists(folder))
            return null;

        foreach (var directory in new DirectoryInfo(folder).EnumerateDirectories(SqliteNames.CorruptFolderPrefix + "*").OrderByDescending(directory => directory.Name, StringComparer.Ordinal))
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, SqliteNames.SupersededFileName)) ||
                File.Exists(System.IO.Path.Combine(directory.FullName, SqliteNames.RecoveryReportFileName)))
                continue;

            if (Open(System.IO.Path.Combine(directory.FullName, SqliteNames.MemoryCopyFileName)) is { } copy &&
                string.Equals(System.IO.Path.GetFullPath(copy.DatabasePath), System.IO.Path.GetFullPath(databasePath), StringComparison.Ordinal))
                return copy;
        }

        return null;
    }

    /// <summary>
    ///   Marks every emergency copy of a database not used yet as left behind,
    ///   once the database is known good again, so a later corruption is
    ///   never recovered from an older state.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    /// <param name="reason">Why the copies are behind.</param>
    /// <returns>The folders marked.</returns>
    public static IReadOnlyList<string> MarkSuperseded(string databasePath, string reason)
    {
        var marked = new List<string>();
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(databasePath));
        if (folder is null || !Directory.Exists(folder))
            return marked;

        foreach (var directory in new DirectoryInfo(folder).EnumerateDirectories(SqliteNames.CorruptFolderPrefix + "*"))
        {
            var report = System.IO.Path.Combine(directory.FullName, SqliteNames.RecoveryReportFileName);
            var superseded = System.IO.Path.Combine(directory.FullName, SqliteNames.SupersededFileName);
            if (!File.Exists(System.IO.Path.Combine(directory.FullName, SqliteNames.MemoryCopyFileName)) || File.Exists(report) || File.Exists(superseded))
                continue;

            try
            {
                File.WriteAllText(superseded, $"{DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)}: {reason}{Environment.NewLine}");
                marked.Add(directory.FullName);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return marked;
    }

    private static long WriteTable(SqliteConnection connection, MemoryTable table, CancellationToken cancellationToken)
        => WriteRows(connection, table.Name, table.Columns, table.Rows, table.Bind, cancellationToken);

    /// <summary>
    ///   Writes memory's version of the rows left out of a table into a table
    ///   of their own, laid out as the table with their keys added.
    /// </summary>
    private static void WriteLeftOutRows(SqliteConnection connection, MemoryTable table, IReadOnlyList<string> keys, IReadOnlyList<object> rows, CancellationToken cancellationToken)
    {
        var keyIndex = table.Columns.Count;
        WriteRows(
            connection,
            LeftOutRowsTable(table.Name),
            [.. table.Columns, LeftOutKeyColumn],
            [.. rows.Select((row, index) => (object)(Key: keys[index], Row: row))],
            (entry, command) =>
            {
                var (key, row) = ((string Key, object Row))entry;
                table.Bind(row, command);
                command.Parameters[keyIndex].Value = key;
            },
            cancellationToken
        );
    }

    private static long WriteRows(
        SqliteConnection connection,
        string name,
        IReadOnlyList<string> columns,
        IReadOnlyList<object> rows,
        Action<object, SqliteCommand> bind,
        CancellationToken cancellationToken
    )
    {
        SqliteNames.Execute(connection, $"CREATE TABLE {SqliteNames.Quote(name)} ({SqliteNames.QuoteAll(columns)})");
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO {SqliteNames.Quote(name)} ({SqliteNames.QuoteAll(columns)}) VALUES ({string.Join(", ", columns.Select((_, index) => $"$p{index}"))})";
        for (var index = 0; index < columns.Count; index++)
            command.Parameters.Add(new SqliteParameter($"$p{index}", DBNull.Value));
        command.Prepare();

        long count = 0;
        foreach (var row in rows)
        {
            if ((count & 0x3FF) is 0)
                cancellationToken.ThrowIfCancellationRequested();
            foreach (SqliteParameter parameter in command.Parameters)
            {
                parameter.Value = DBNull.Value;
                parameter.ResetDbType();
            }

            bind(row, command);
            command.ExecuteNonQuery();
            count++;
        }

        transaction.Commit();
        return count;
    }

    private static void Insert(SqliteConnection connection, string table, IReadOnlyList<string> columns, IReadOnlyList<object?> values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO {SqliteNames.Quote(table)} ({SqliteNames.QuoteAll(columns)}) VALUES ({string.Join(", ", columns.Select((_, index) => $"$p{index}"))})";
        for (var index = 0; index < columns.Count; index++)
            command.Parameters.AddWithValue($"$p{index}", values[index] ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
///   A table held in an emergency copy.
/// </summary>
/// <param name="Name">The table.</param>
/// <param name="Source">Where its rows came from: <c>memory</c>, or <c>start-up</c> for the versions read then.</param>
/// <param name="RowCount">How many rows it holds.</param>
/// <param name="KeyColumns">Its primary key's columns, if known.</param>
public sealed record MemoryCopyTable(string Name, string Source, long RowCount, IReadOnlyList<string> KeyColumns);
