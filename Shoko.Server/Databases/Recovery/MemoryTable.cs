using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   The rows of one table as held in memory, written into the emergency copy.
/// </summary>
/// <param name="Name">The table.</param>
/// <param name="Columns">Its columns, primary key first.</param>
/// <param name="KeyColumns">The primary key's columns.</param>
/// <param name="Rows">The rows.</param>
/// <param name="Bind">
///   Sets a row's values on the insert's parameters, one per column, in the
///   order of <paramref name="Columns"/>.
/// </param>
public sealed record MemoryTable(
    string Name,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<object> Rows,
    Action<object, SqliteCommand> Bind
)
{
    /// <summary>
    ///   A table of plain values, one array per row.
    /// </summary>
    /// <param name="name">The table.</param>
    /// <param name="columns">Its columns.</param>
    /// <param name="keyColumns">The primary key's columns.</param>
    /// <param name="rows">The rows.</param>
    /// <returns>The table.</returns>
    public static MemoryTable FromValues(string name, IReadOnlyList<string> columns, IReadOnlyList<string> keyColumns, IReadOnlyList<object?[]> rows)
        => new(name, columns, keyColumns, rows, static (row, command) =>
        {
            var values = (object?[])row;
            for (var index = 0; index < values.Length; index++)
                command.Parameters[index].Value = values[index] ?? DBNull.Value;
        });
}
