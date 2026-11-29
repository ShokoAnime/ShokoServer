using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   What an online index repair gave.
/// </summary>
/// <param name="Repaired">Whether the database passed its quick check after the repair.</param>
/// <param name="Indexes">The indexes rebuilt.</param>
/// <param name="Reason">Why it was not repaired, if it was not.</param>
public sealed record SqliteIndexRepairResult(bool Repaired, IReadOnlyList<string> Indexes, string? Reason);

/// <summary>
///   Repairs a database whose only damage is in its indexes, while the
///   server runs: an integrity check, a <c>REINDEX</c> of each broken index
///   and a quick check.
/// </summary>
public static partial class SqliteIndexRepair
{
    [GeneratedRegex(@"^row \d+ missing from index (?<index>\S+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MissingFromIndex();

    [GeneratedRegex(@"^wrong # of entries in index (?<index>\S+)$", RegexOptions.CultureInvariant)]
    private static partial Regex WrongEntryCount();

    /// <summary>
    ///   Reads the indexes an integrity check found broken, when every
    ///   problem it found is in an index.
    /// </summary>
    /// <param name="lines">What <c>PRAGMA integrity_check</c> reported.</param>
    /// <returns>
    ///   The broken indexes, none when the check found nothing wrong, or
    ///   <c>null</c> when a problem is not in an index.
    /// </returns>
    public static IReadOnlyList<string>? FindBrokenIndexes(IReadOnlyList<string> lines)
    {
        if (SqliteNames.IsOk(lines))
            return [];

        var indexes = new List<string>();
        foreach (var line in lines)
        {
            var text = line.Trim();
            var match = MissingFromIndex().Match(text);
            if (!match.Success)
                match = WrongEntryCount().Match(text);
            if (!match.Success)
                return null;

            var index = match.Groups["index"].Value;
            if (!indexes.Contains(index, StringComparer.OrdinalIgnoreCase))
                indexes.Add(index);
        }

        return indexes.Count is 0 ? null : indexes;
    }

    /// <summary>
    ///   Checks a database and rebuilds its broken indexes, when only
    ///   indexes are broken.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    /// <param name="cancellationToken">Stops the check or the repair.</param>
    /// <returns>What it gave.</returns>
    public static SqliteIndexRepairResult TryRepair(string databasePath, CancellationToken cancellationToken)
    {
        try
        {
            using var connection = new SqliteConnection(SqliteNames.ConnectionString(databasePath, SqliteOpenMode.ReadWrite));
            connection.Open();
            SqliteNames.Execute(connection, "PRAGMA busy_timeout=30000");
            var lines = Check(connection, "integrity_check", cancellationToken);
            if (FindBrokenIndexes(lines) is not { } indexes)
                return new(false, [], $"the integrity check found damage outside the indexes: {string.Join("; ", lines.Take(5))}");
            if (indexes.Count is 0)
                return new(false, [], "the integrity check found nothing wrong, so the corruption is not in an index");

            foreach (var index in indexes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SqliteNames.Execute(connection, $"REINDEX {SqliteNames.Quote(index)}");
            }

            var after = Check(connection, "quick_check", cancellationToken);
            return SqliteNames.IsOk(after)
                ? new(true, indexes, null)
                : new(false, indexes, $"the quick check still failed after rebuilding the indexes: {string.Join("; ", after.Take(5))}");
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The index repair was stopped.", ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return new(false, [], $"the repair failed: {ex.Message}");
        }
    }

    private static List<string> Check(SqliteConnection connection, string pragma, CancellationToken cancellationToken)
    {
        CancellationTokenRegistration registration = default;
        try
        {
            return SqliteNames.Check(connection, pragma, command => registration = cancellationToken.Register(command.Cancel));
        }
        finally
        {
            registration.Dispose();
        }
    }
}
