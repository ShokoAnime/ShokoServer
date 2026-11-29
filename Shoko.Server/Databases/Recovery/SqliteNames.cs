using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   Names and small helpers the recovery shares.
/// </summary>
internal static class SqliteNames
{
    /// <summary>
    ///   The prefix of the folders the broken files and the copies from memory
    ///   are kept in, next to the database.
    /// </summary>
    internal const string CorruptFolderPrefix = "corrupt-";

    /// <summary>
    ///   The copy of the caches written when the database turned read-only.
    /// </summary>
    internal const string MemoryCopyFileName = "from-memory.db3";

    /// <summary>
    ///   What a recovery tells the admin, written into its folder.
    /// </summary>
    internal const string RecoveryReportFileName = "recovery.txt";

    /// <summary>
    ///   Written next to a copy from memory once a later start, or a repair,
    ///   left it behind the database.
    /// </summary>
    internal const string SupersededFileName = "superseded.txt";

    /// <summary>
    ///   The format of the time in a folder's name.
    /// </summary>
    internal const string TimestampFormat = "yyyyMMdd'T'HHmmss'Z'";

    /// <summary>
    ///   Quotes an identifier.
    /// </summary>
    /// <param name="name">The identifier.</param>
    /// <returns>It, quoted.</returns>
    internal static string Quote(string name)
        => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>
    ///   A list of quoted identifiers.
    /// </summary>
    /// <param name="names">The identifiers.</param>
    /// <returns>Them, quoted and separated by commas.</returns>
    internal static string QuoteAll(IEnumerable<string> names)
        => string.Join(", ", names.Select(Quote));

    /// <summary>
    ///   A connection string to a database file, without pooling, so the file
    ///   is let go of once the connection closes.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="mode">How to open it.</param>
    /// <returns>The connection string.</returns>
    internal static string ConnectionString(string path, SqliteOpenMode mode)
        => new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();

    /// <summary>
    ///   Runs a statement.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="sql">The statement.</param>
    internal static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        command.ExecuteNonQuery();
    }

    /// <summary>
    ///   Runs a statement returning one value.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="sql">The statement.</param>
    /// <returns>The value.</returns>
    internal static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        return command.ExecuteScalar();
    }

    /// <summary>
    ///   Runs a check pragma, <c>quick_check</c> or <c>integrity_check</c>,
    ///   and returns every line it reported.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="pragma">The pragma.</param>
    /// <param name="command">Set to the command while it runs, so it can be cancelled.</param>
    /// <returns>The lines; one <c>ok</c> line when all is well.</returns>
    internal static List<string> Check(SqliteConnection connection, string pragma, Action<SqliteCommand>? command = null)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"PRAGMA {pragma}";
        check.CommandTimeout = 0;
        command?.Invoke(check);
        using var reader = check.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read())
            lines.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
        return lines;
    }

    /// <summary>
    ///   Whether a check found nothing wrong.
    /// </summary>
    /// <param name="lines">What the check reported.</param>
    /// <returns><c>true</c> for a lone <c>ok</c>.</returns>
    internal static bool IsOk(IReadOnlyList<string> lines)
        => lines is [var line] && line.Equals("ok", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///   The table's columns.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="schema">The schema, <c>main</c> or an attached one.</param>
    /// <param name="table">The table.</param>
    /// <returns>Its columns, in order.</returns>
    internal static List<string> Columns(SqliteConnection connection, string schema, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {Quote(schema)}.table_info({Quote(table)})";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }
}
