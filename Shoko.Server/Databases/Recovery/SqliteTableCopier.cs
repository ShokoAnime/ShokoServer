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
/// <param name="LostRanges">The <c>rowid</c> ranges skipped over as unreadable.</param>
public sealed record TableCopyResult(long Copied, bool Failed, IReadOnlyList<(long From, long To)> LostRanges)
{
    /// <summary>
    ///   At most how many rows were lost: every <c>rowid</c> skipped over,
    ///   as if none of them had been deleted before.
    /// </summary>
    public long MostRowsLost => LostRanges.Sum(range => range.To - range.From + 1);
}

/// <summary>
///   Copies the readable rows of a table from a corrupt file into the new
///   database, in <c>rowid</c> order and in batches. When a read fails
///   part-way, it skips forward past the unreadable range, doubling its step
///   until a read works again and then narrowing it down, and counts what it
///   skipped.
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
            return new(0, true, []);

        if (table.IsWithoutRowID)
            return CopyWithoutRowID(source, target, table.Name, columns);

        var explicitRowID = !HasRowIDAlias(target, table.Name);
        using var insert = PrepareInsert(target, table.Name, explicitRowID ? ["rowid", .. columns] : columns);
        var lost = new List<(long, long)>();
        long? highest = null;
        long copied = 0;
        var last = long.MinValue;
        var failed = false;
        while (true)
        {
            var (batch, readFailed) = ReadBatch(source, table.Name, columns, last);
            copied += Insert(target, insert, batch, explicitRowID);
            if (batch.Count > 0)
                last = (long)batch[^1][0]!;
            if (!readFailed)
            {
                if (batch.Count < BatchSize)
                    return new(copied, failed, lost);
                continue;
            }

            failed = true;
            highest ??= TryReadHighestRowID(source, table.Name);
            var from = last == long.MinValue ? 1 : last + 1;
            if (SkipForward(source, table.Name, columns, last, highest) is not { } resume)
            {
                // Nothing reads past here: up to the highest rowid, when it reads, is lost.
                lost.Add((from, highest is { } max && max >= from ? max : from));
                return new(copied, failed, lost);
            }

            if (resume - 1 >= from)
                lost.Add((from, resume - 1));
            // Never read the same failing batch again.
            last = batch.Count is 0 && resume - 1 <= last ? last + 1 : resume - 1;
        }
    }

    /// <summary>
    ///   Finds the first readable <c>rowid</c> after an unreadable one:
    ///   steps forward by doubling until a read works, then narrows it down.
    /// </summary>
    /// <param name="source">An open connection to the corrupt file.</param>
    /// <param name="table">The table.</param>
    /// <param name="columns">Its columns.</param>
    /// <param name="last">The last <c>rowid</c> read; the one after it failed to read.</param>
    /// <param name="highest">The highest <c>rowid</c> of the table, if it reads.</param>
    /// <returns>The first <c>rowid</c> after the unreadable range that reads, or <c>null</c> when none does.</returns>
    internal static long? SkipForward(SqliteConnection source, string table, IReadOnlyList<string> columns, long last, long? highest)
    {
        var failing = last == long.MinValue ? 0 : last;
        long step = 1;
        while (true)
        {
            var probe = failing > long.MaxValue - step ? long.MaxValue : failing + step;
            if (highest is { } max && probe > max)
                probe = max;
            if (probe <= failing)
                return null;

            // Reading the rows after probe - 1 starts at probe.
            var (read, found) = TryReadFirstAfter(source, table, columns, probe - 1);
            if (read)
                return Narrow(source, table, columns, failing, probe) ?? found;

            if (probe == long.MaxValue || (highest is { } top && probe >= top))
                return null;
            failing = probe;
            step = step > long.MaxValue / 2 ? long.MaxValue : step * 2;
        }
    }

    /// <summary>
    ///   Narrows the first readable <c>rowid</c> down between one that fails
    ///   to read and one from which reading works.
    /// </summary>
    private static long? Narrow(SqliteConnection source, string table, IReadOnlyList<string> columns, long failing, long working)
    {
        var low = failing;
        var high = working;
        while (high - low > 1)
        {
            var middle = low + ((high - low) / 2);
            if (TryReadFirstAfter(source, table, columns, middle - 1).Read)
                high = middle;
            else
                low = middle;
        }

        return TryReadFirstAfter(source, table, columns, high - 1) is (true, { } first) ? first : null;
    }

    /// <summary>
    ///   Reads the first row after a <c>rowid</c>.
    /// </summary>
    /// <remarks>
    ///   Asks for <c>rowid &gt;= after + 1</c>, never <c>rowid &gt; after</c>:
    ///   SQLite seeks to the key it is given, and when that key divides an
    ///   unreadable page from the next one, a seek to it lands on the
    ///   unreadable page and fails, while a seek to the key after it lands on
    ///   the next page.
    /// </remarks>
    /// <returns>Whether the read worked, and the <c>rowid</c> it found, if any.</returns>
    private static (bool Read, long? RowID) TryReadFirstAfter(SqliteConnection source, string table, IReadOnlyList<string> columns, long after)
    {
        try
        {
            if (after == long.MaxValue)
                return (true, null);
            using var command = source.CreateCommand();
            command.CommandText = $"SELECT rowid, {SqliteNames.QuoteAll(columns)} FROM {SqliteNames.Quote(table)} WHERE rowid >= $from ORDER BY rowid LIMIT 1";
            command.Parameters.AddWithValue("$from", after + 1);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return (true, null);
            for (var index = 0; index < reader.FieldCount; index++)
                _ = reader.GetValue(index);
            return (true, reader.GetInt64(0));
        }
        catch (SqliteException)
        {
            return (false, null);
        }
    }

    private static long? TryReadHighestRowID(SqliteConnection source, string table)
    {
        try
        {
            return SqliteNames.Scalar(source, $"SELECT max(rowid) FROM {SqliteNames.Quote(table)}") is long highest ? highest : null;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>
    ///   Reads the rows after a <c>rowid</c>, the <c>rowid</c> first, as far
    ///   as they read, seeking as <see cref="TryReadFirstAfter"/> does.
    /// </summary>
    /// <returns>The rows read, and whether a read failed before the batch was full.</returns>
    internal static (List<object?[]> Rows, bool Failed) ReadBatch(SqliteConnection source, string table, IReadOnlyList<string> columns, long after)
    {
        var rows = new List<object?[]>();
        try
        {
            if (after == long.MaxValue)
                return (rows, false);
            using var command = source.CreateCommand();
            command.CommandText = $"SELECT rowid, {SqliteNames.QuoteAll(columns)} FROM {SqliteNames.Quote(table)} WHERE rowid >= $from ORDER BY rowid LIMIT {BatchSize}";
            command.Parameters.AddWithValue("$from", after + 1);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (var index = 0; index < row.Length; index++)
                    row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                rows.Add(row);
            }

            return (rows, false);
        }
        catch (SqliteException)
        {
            return (rows, true);
        }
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
            // Best-effort: what read before the failure is kept.
            copied += Insert(target, insert, batch, explicitRowID: false);
            return new(copied, true, []);
        }

        copied += Insert(target, insert, batch, explicitRowID: false);
        return new(copied, false, []);
    }
}
