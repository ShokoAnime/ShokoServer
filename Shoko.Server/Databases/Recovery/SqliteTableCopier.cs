using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   What copying one table from a corrupt file gave.
/// </summary>
/// <param name="Copied">The rows copied.</param>
/// <param name="Failed">Whether a read failed before the end of the table.</param>
public sealed record TableCopyResult(long Copied, bool Failed);

/// <summary>
///   Copies the readable rows of a table from a corrupt file into the new
///   database, in <c>rowid</c> order and in batches.
/// </summary>
internal static class SqliteTableCopier
{
    /// <summary>
    ///   How many rows one read takes.
    /// </summary>
    internal const int BatchSize = 500;

    /// <summary>
    ///   Copies a table. Rows the new table already has are kept.
    /// </summary>
    /// <param name="source">An open connection to the corrupt file.</param>
    /// <param name="target">An open connection to the new database.</param>
    /// <param name="table">The table's schema entry.</param>
    /// <returns>What was copied.</returns>
    internal static TableCopyResult Copy(SqliteConnection source, SqliteConnection target, SqliteSchemaEntry table)
    {
        var columns = SqliteNames.Columns(target, "main", table.Name);
        if (columns.Count is 0)
            return new(0, true);

        if (table.IsWithoutRowID)
            return CopyWithoutRowID(source, target, table.Name, columns);

        var explicitRowID = !HasRowIDAlias(target, table.Name);
        using var insert = PrepareInsert(target, table.Name, explicitRowID ? ["rowid", .. columns] : columns);
        long copied = 0;
        long last = long.MinValue;
        while (true)
        {
            List<object?[]> batch;
            try
            {
                batch = ReadBatch(source, table.Name, columns, last);
            }
            catch (SqliteException)
            {
                return new(copied, true);
            }

            if (batch.Count is 0)
                return new(copied, false);

            copied += Insert(target, insert, batch, explicitRowID);
            last = (long)batch[^1][0]!;
        }
    }

    /// <summary>
    ///   Reads the rows after a <c>rowid</c>, the <c>rowid</c> first.
    /// </summary>
    internal static List<object?[]> ReadBatch(SqliteConnection source, string table, IReadOnlyList<string> columns, long after)
    {
        using var command = source.CreateCommand();
        command.CommandText = $"SELECT rowid, {SqliteNames.QuoteAll(columns)} FROM {SqliteNames.Quote(table)} WHERE rowid > $after ORDER BY rowid LIMIT {BatchSize}";
        command.Parameters.AddWithValue("$after", after);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var index = 0; index < row.Length; index++)
                row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    ///   Inserts a batch read by <see cref="ReadBatch"/>.
    /// </summary>
    internal static long Insert(SqliteConnection target, SqliteCommand insert, IReadOnlyList<object?[]> batch, bool explicitRowID)
    {
        long copied = 0;
        using var transaction = target.BeginTransaction();
        insert.Transaction = transaction;
        foreach (var row in batch)
        {
            var offset = explicitRowID ? 0 : 1;
            for (var index = 0; index < insert.Parameters.Count; index++)
                insert.Parameters[index].Value = row[index + offset] ?? DBNull.Value;
            copied += insert.ExecuteNonQuery();
        }

        transaction.Commit();
        insert.Transaction = null;
        return copied;
    }

    /// <summary>
    ///   An insert into a table that keeps the rows it already has.
    /// </summary>
    internal static SqliteCommand PrepareInsert(SqliteConnection target, string table, IReadOnlyList<string> columns)
    {
        var command = target.CreateCommand();
        command.CommandText = $"INSERT OR IGNORE INTO {SqliteNames.Quote(table)} ({SqliteNames.QuoteAll(columns)}) VALUES ({string.Join(", ", columns.Select((_, index) => $"$p{index}"))})";
        for (var index = 0; index < columns.Count; index++)
            command.Parameters.Add(new SqliteParameter($"$p{index}", DBNull.Value));
        return command;
    }

    /// <summary>
    ///   Whether a table's <c>rowid</c> is one of its columns, an
    ///   <c>INTEGER PRIMARY KEY</c>, so it is copied with the columns.
    /// </summary>
    internal static bool HasRowIDAlias(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({SqliteNames.Quote(table)})";
        using var reader = command.ExecuteReader();
        var keys = new List<string>();
        while (reader.Read())
        {
            if (reader.GetInt64(5) > 0)
                keys.Add(reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
        }

        return keys is [var type] && type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///   Copies a table without a <c>rowid</c>, as far as it reads.
    /// </summary>
    private static TableCopyResult CopyWithoutRowID(SqliteConnection source, SqliteConnection target, string table, IReadOnlyList<string> columns)
    {
        using var insert = PrepareInsert(target, table, columns);
        long copied = 0;
        var batch = new List<object?[]>(BatchSize);
        try
        {
            using var command = source.CreateCommand();
            command.CommandText = $"SELECT 0, {SqliteNames.QuoteAll(columns)} FROM {SqliteNames.Quote(table)}";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (var index = 0; index < row.Length; index++)
                    row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                batch.Add(row);
                if (batch.Count < BatchSize)
                    continue;
                copied += Insert(target, insert, batch, explicitRowID: false);
                batch.Clear();
            }
        }
        catch (SqliteException)
        {
            copied += Insert(target, insert, batch, explicitRowID: false);
            return new(copied, true);
        }

        copied += Insert(target, insert, batch, explicitRowID: false);
        return new(copied, false);
    }
}
