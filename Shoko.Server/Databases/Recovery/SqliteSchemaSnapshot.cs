using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   One entry of <c>sqlite_master</c>: a table, an index, a trigger or a view.
/// </summary>
/// <param name="Type">The entry's type: <c>table</c>, <c>index</c>, <c>trigger</c> or <c>view</c>.</param>
/// <param name="Name">The entry's name.</param>
/// <param name="TableName">The table it belongs to.</param>
/// <param name="Sql">The SQL that creates it, or <c>null</c> for one SQLite made by itself.</param>
public sealed record SqliteSchemaEntry(string Type, string Name, string TableName, string? Sql)
{
    /// <summary>
    ///   Whether SQLite keeps the entry for itself, as <c>sqlite_sequence</c>
    ///   and the automatic indexes, which are made with the tables.
    /// </summary>
    public bool IsInternal => Sql is null || Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///   Whether the entry is a table without a <c>rowid</c>.
    /// </summary>
    public bool IsWithoutRowID => Type is "table" && Sql is not null && Sql.Replace(" ", string.Empty).Contains("WITHOUTROWID", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///   Whether the entry is a virtual table.
    /// </summary>
    public bool IsVirtual => Type is "table" && Sql is not null && Sql.TrimStart().StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
///   The rows of a table, read whole.
/// </summary>
/// <param name="Name">The table.</param>
/// <param name="Columns">Its columns.</param>
/// <param name="Rows">Its rows, one value per column.</param>
public sealed record SqliteTableRows(string Name, IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows);

/// <summary>
///   The schema of the core's SQLite database and its <c>Versions</c> table,
///   read once the start-up has loaded it, so a copy of the caches written
///   after the file turned corrupt can be made into a database again.
/// </summary>
/// <param name="Entries">The entries of <c>sqlite_master</c>.</param>
/// <param name="Versions">The rows of the <c>Versions</c> table, if it was read.</param>
/// <param name="Encoding">The database's text encoding, as <c>PRAGMA encoding</c> names it, if known.</param>
public sealed record SqliteSchemaSnapshot(IReadOnlyList<SqliteSchemaEntry> Entries, SqliteTableRows? Versions, string? Encoding = null)
{
    /// <summary>
    ///   The table holding the schema in a copy written from memory.
    /// </summary>
    internal const string SchemaTable = "shoko_recovery_schema";

    /// <summary>
    ///   The tables, in the order they were created.
    /// </summary>
    public IEnumerable<SqliteSchemaEntry> Tables => Entries.Where(entry => entry.Type is "table" && !entry.IsInternal);

    /// <summary>
    ///   The indexes, triggers and views, made once the rows are in.
    /// </summary>
    public IEnumerable<SqliteSchemaEntry> Others => Entries.Where(entry => entry.Type is "index" or "trigger" or "view" && !entry.IsInternal);

    /// <summary>
    ///   Reads the schema and the <c>Versions</c> table of a database.
    /// </summary>
    /// <param name="connection">An open connection to the database.</param>
    /// <returns>The snapshot.</returns>
    public static SqliteSchemaSnapshot Read(SqliteConnection connection)
    {
        var entries = ReadEntries(connection, "sqlite_master");
        SqliteTableRows? versions = null;
        if (entries.Any(entry => entry is { Type: "table", Name: "Versions" }))
            versions = ReadTable(connection, "Versions");
        return new(entries, versions, ReadEncoding(connection));
    }

    /// <summary>
    ///   Reads a database's text encoding.
    /// </summary>
    /// <param name="connection">An open connection.</param>
    /// <returns>The encoding, as <c>PRAGMA encoding</c> names it.</returns>
    internal static string? ReadEncoding(SqliteConnection connection)
        => SqliteNames.Scalar(connection, "PRAGMA encoding") as string;

    /// <summary>
    ///   Reads the schema entries of a table laid out as <c>sqlite_master</c>.
    /// </summary>
    /// <param name="connection">An open connection.</param>
    /// <param name="table">The table, <c>sqlite_master</c> or a copy of it.</param>
    /// <returns>The entries, in the order they were created.</returns>
    internal static List<SqliteSchemaEntry> ReadEntries(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT type, name, tbl_name, sql FROM {SqliteNames.Quote(table)} ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var entries = new List<SqliteSchemaEntry>();
        while (reader.Read())
            entries.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return entries;
    }

    /// <summary>
    ///   Reads a whole table.
    /// </summary>
    /// <param name="connection">An open connection.</param>
    /// <param name="table">The table.</param>
    /// <returns>Its rows.</returns>
    internal static SqliteTableRows ReadTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {SqliteNames.Quote(table)}";
        using var reader = command.ExecuteReader();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var index = 0; index < row.Length; index++)
                row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }

        return new(table, columns, rows);
    }
}
