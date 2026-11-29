using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   What a start-up recovery of a corrupt database gave.
/// </summary>
/// <param name="Succeeded">Whether the database can be used now.</param>
/// <param name="Attempted">Whether a recovery was tried, once the original files were set aside.</param>
/// <param name="OriginalsFolder">The folder the original files were copied into, if they were.</param>
/// <param name="FailureReason">Why it failed, if it did.</param>
/// <param name="Summary">What was done, for the log and the start-up messages.</param>
public sealed record SqliteRecoveryOutcome(bool Succeeded, bool Attempted, string? OriginalsFolder, string? FailureReason, string Summary);

/// <summary>
///   Recovers the core's SQLite database when the start-up finds it corrupt:
///   sets the original files aside, tries a checkpoint and a quick check,
///   and else builds a new database from what the file and the copy from
///   memory still give, and puts it in place.
/// </summary>
/// <param name="logger">The logger.</param>
/// <param name="progress">Told of each step, for the start-up messages.</param>
public sealed class SqliteRecovery(ILogger logger, Action<string> progress)
{
    private const string OriginalsListFileName = "originals.txt";

    private static readonly string[] _suffixes = [string.Empty, "-wal", "-shm"];

    /// <summary>
    ///   Recovers a corrupt database.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    /// <param name="errorCode">The SQLite error code it failed with.</param>
    /// <param name="now">The time, in UTC.</param>
    /// <param name="tryQuickCheck">Whether to try the checkpoint and quick check first.</param>
    /// <param name="originalsFolder">
    ///   The folder the original files were already copied into, before
    ///   anything opened them, if they were.
    /// </param>
    /// <returns>What it gave.</returns>
    public SqliteRecoveryOutcome Recover(string databasePath, int errorCode, DateTime now, bool tryQuickCheck = true, string? originalsFolder = null)
    {
        SqliteConnection.ClearAllPools();
        string folder;
        try
        {
            progress("Database - Corrupt - Copying the original files aside...");
            folder = originalsFolder ?? SetAsideOriginals(databasePath, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The original database files could not be copied aside");
            return new(false, false, null, $"the original files could not be copied aside ({ex.Message}), so nothing was changed", "Nothing was changed.");
        }

        if (tryQuickCheck)
        {
            progress("Database - Corrupt - Checking the file...");
            if (TryCheckpointAndQuickCheck(databasePath, out var lines))
            {
                var summary = "A checkpoint and a quick check found the database file sound; the start goes on with it.";
                WriteReport(folder, databasePath, errorCode, now, summary, null, null);
                return new(true, true, folder, null, summary);
            }

            logger.LogWarning("The quick check of the corrupt database failed: {Lines}", string.Join("; ", lines.Take(5)));
        }

        var memoryCopy = SqliteMemoryCopy.FindUsable(databasePath);
        if (memoryCopy is not null)
            logger.LogInformation("Found the copy of the database written from memory at {Path}, from {WrittenAt:u}", memoryCopy.Path, memoryCopy.WrittenAt);

        progress("Database - Corrupt - Rebuilding the database...");
        var rebuild = new SqliteRebuild(logger).Build(databasePath, memoryCopy, folder, salvageWithoutMemoryCopy: errorCode is SqliteCorruption.CorruptErrorCode);
        if (!rebuild.Succeeded)
            return new(false, true, folder, rebuild.FailureReason, "The original files were kept in place.");

        progress("Database - Corrupt - Putting the recovered database in place...");
        try
        {
            Swap(databasePath, rebuild.Path, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The recovered database could not be put in place");
            return new(false, true, folder, $"the recovered database could not be put in place: {ex.Message}", "The original files were kept in place.");
        }

        if (memoryCopy is { LeftOut.Count: > 0 } && SortLeftOut(rebuild, memoryCopy).Restored is { Count: > 0 } restored)
            logger.LogWarning(
                "Restored {Count} row(s) from memory whose saves were refused while the database was read-only, as the file's version of them could not be read; each may hold a change that was refused: {Rows}",
                restored.Count,
                string.Join(", ", restored.Take(50).Select(entry => $"{entry.Table} {entry.Key}")) + (restored.Count > 50 ? ", …" : string.Empty)
            );

        var lost = rebuild.Tables.Where(table => table.ReadFailed).Select(table => table.Name).ToList();
        var text = $"The database was rebuilt from {Describe(rebuild, memoryCopy)}, with {rebuild.Tables.Sum(table => table.FromFile + table.FromMemory)} rows in {rebuild.Tables.Count} tables" +
            (lost.Count > 0 ? $"; rows of {lost.Count} table(s) could not be read: {string.Join(", ", lost)}." : ".");
        WriteReport(folder, databasePath, errorCode, now, text, rebuild, memoryCopy);
        return new(true, true, folder, null, text);
    }

    /// <summary>
    ///   Copies the database and its <c>-wal</c> and <c>-shm</c> files into
    ///   a <c>corrupt-…</c> folder next to it, reusing the newest one when it
    ///   was written while the server ran and holds no copies yet, or when it
    ///   holds copies of these very files.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    /// <param name="now">The time, in UTC.</param>
    /// <returns>The folder.</returns>
    /// <exception cref="IOException">A file could not be copied, such as for want of space.</exception>
    public static string SetAsideOriginals(string databasePath, DateTime now)
    {
        var databaseFolder = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        var name = Path.GetFileName(databasePath);
        var originals = _suffixes
            .Select(suffix => new FileInfo(databasePath + suffix))
            .Where(file => file.Exists)
            .Select(file => (file.Name, file.Length, file.LastWriteTimeUtc))
            .ToList();
        var listing = string.Join(Environment.NewLine, originals.Select(file => $"{file.Name}\t{file.Length}\t{file.LastWriteTimeUtc.Ticks}"));

        var newest = Directory.Exists(databaseFolder)
            ? new DirectoryInfo(databaseFolder).EnumerateDirectories(SqliteNames.CorruptFolderPrefix + "*").OrderByDescending(directory => directory.Name, StringComparer.Ordinal).FirstOrDefault()
            : null;
        if (newest is not null && !File.Exists(Path.Combine(newest.FullName, SqliteNames.RecoveryReportFileName)))
        {
            var list = Path.Combine(newest.FullName, OriginalsListFileName);
            if (File.Exists(list) && File.ReadAllText(list).Trim() == listing.Trim())
                return newest.FullName;

            if (!File.Exists(list) && !File.Exists(Path.Combine(newest.FullName, name)) && File.Exists(Path.Combine(newest.FullName, SqliteNames.MemoryCopyFileName)))
            {
                CopyInto(newest.FullName, databasePath, listing);
                return newest.FullName;
            }
        }

        var folder = Path.Combine(databaseFolder, SqliteNames.CorruptFolderPrefix + now.ToString(SqliteNames.TimestampFormat, CultureInfo.InvariantCulture));
        for (var attempt = 1; Directory.Exists(folder); attempt++)
            folder = Path.Combine(databaseFolder, $"{SqliteNames.CorruptFolderPrefix}{now.ToString(SqliteNames.TimestampFormat, CultureInfo.InvariantCulture)}-{attempt}");
        Directory.CreateDirectory(folder);
        CopyInto(folder, databasePath, listing);
        return folder;
    }

    /// <summary>
    ///   Whether nothing beside the database holds changes a read must see:
    ///   no write-ahead log with anything in it, and no rollback journal.
    /// </summary>
    /// <param name="databasePath">The database.</param>
    /// <returns><c>true</c> if the file alone is the database.</returns>
    public static bool HasNoPendingLog(string databasePath)
        => new FileInfo(databasePath + "-wal") is not { Exists: true, Length: > 0 } && !File.Exists(databasePath + "-journal");

    /// <summary>
    ///   Runs a quick check on a database opened read-only, changing nothing.
    /// </summary>
    /// <remarks>
    ///   A read-only open of a database in WAL mode still makes its
    ///   <c>-wal</c> and <c>-shm</c> files. When nothing beside the file holds
    ///   changes (<see cref="HasNoPendingLog"/>), it is opened as immutable,
    ///   which makes no file; otherwise the log must be read, so the caller
    ///   copies the originals aside first.
    /// </remarks>
    /// <param name="databasePath">The database.</param>
    /// <param name="lines">What the quick check reported, or why it could not run.</param>
    /// <param name="errorCode">The corruption error code it failed with, if it failed with one.</param>
    /// <returns><c>true</c> if the quick check found nothing wrong.</returns>
    public static bool QuickCheck(string databasePath, out List<string> lines, out int? errorCode)
    {
        errorCode = null;
        try
        {
            var dataSource = HasNoPendingLog(databasePath)
                ? new Uri(Path.GetFullPath(databasePath)).AbsoluteUri + "?immutable=1"
                : databasePath;
            using var connection = new SqliteConnection(SqliteNames.ConnectionString(dataSource, SqliteOpenMode.ReadOnly));
            connection.Open();
            lines = SqliteNames.Check(connection, "quick_check");
            return SqliteNames.IsOk(lines);
        }
        catch (SqliteException ex)
        {
            lines = [ex.Message];
            if (SqliteCorruption.TryGetErrorCode(ex, out var code))
                errorCode = code;
            return false;
        }
    }

    /// <summary>
    ///   Opens the database, tries a WAL checkpoint, then a quick check.
    /// </summary>
    /// <remarks>
    ///   The file is opened for writing, as a checkpoint writes the log into
    ///   it; the originals have been copied aside first.
    /// </remarks>
    /// <param name="databasePath">The database.</param>
    /// <param name="lines">What the quick check reported, or why it could not run.</param>
    /// <returns><c>true</c> if the quick check found nothing wrong.</returns>
    public static bool TryCheckpointAndQuickCheck(string databasePath, out List<string> lines)
    {
        try
        {
            using var connection = new SqliteConnection(SqliteNames.ConnectionString(databasePath, SqliteOpenMode.ReadWrite));
            connection.Open();
            try
            {
                SqliteNames.Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
            }
            catch (SqliteException)
            {
                // A checkpoint is only an attempt; the quick check decides.
            }

            lines = SqliteNames.Check(connection, "quick_check");
            return SqliteNames.IsOk(lines);
        }
        catch (SqliteException ex)
        {
            lines = [ex.Message];
            return false;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>
    ///   Moves the original files out of the live location, into the
    ///   folder their copies are in, and puts the recovered database there.
    /// </summary>
    private static void Swap(string databasePath, string rebuiltPath, string folder)
    {
        SqliteConnection.ClearAllPools();
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var suffix in _suffixes)
            {
                var live = databasePath + suffix;
                if (!File.Exists(live))
                    continue;
                var aside = Path.Combine(folder, Path.GetFileName(live) + ".replaced");
                File.Move(live, aside, overwrite: true);
                moved.Add((live, aside));
            }

            File.Move(rebuiltPath, databasePath);
        }
        catch
        {
            foreach (var (from, to) in moved.AsEnumerable().Reverse())
            {
                try
                {
                    File.Move(to, from, overwrite: true);
                }
                catch (IOException)
                {
                }
            }

            throw;
        }
    }

    private static void CopyInto(string folder, string databasePath, string listing)
    {
        foreach (var suffix in _suffixes)
        {
            var source = databasePath + suffix;
            if (!File.Exists(source))
                continue;
            var target = Path.Combine(folder, Path.GetFileName(source));
            File.Copy(source, target, overwrite: true);
            if (new FileInfo(target).Length != new FileInfo(source).Length)
                throw new IOException($"The copy of \"{source}\" is incomplete.");
        }

        File.WriteAllText(Path.Combine(folder, OriginalsListFileName), listing);
    }

    /// <summary>
    ///   Sorts the rows the copy from memory left out by what the rebuild
    ///   kept of them: the file's version, memory's version, or, for a row
    ///   whose version from memory the copy did not keep, whatever the file
    ///   gave.
    /// </summary>
    private static (List<(string Table, string Key)> Kept, List<(string Table, string Key)> Restored, List<(string Table, string Key)> Unknown) SortLeftOut(
        SqliteRebuildResult rebuild,
        SqliteMemoryCopy memoryCopy
    )
    {
        var tables = rebuild.Tables.ToDictionary(table => table.Name, StringComparer.OrdinalIgnoreCase);
        var kept = new List<(string, string)>();
        var restored = new List<(string, string)>();
        var unknown = new List<(string, string)>();
        foreach (var (table, key) in memoryCopy.LeftOut)
        {
            if (tables.TryGetValue(table, out var rebuilt) && rebuilt.LeftOutRestoredFromMemory.Contains(key))
                restored.Add((table, key));
            else if (rebuilt is not null && rebuilt.LeftOutKeptFromFile.Contains(key))
                kept.Add((table, key));
            else
                unknown.Add((table, key));
        }

        return (kept, restored, unknown);
    }

    private static string Describe(SqliteRebuildResult rebuild, SqliteMemoryCopy? memoryCopy)
        => (rebuild.Tables.Any(table => table.FromFile > 0), memoryCopy is not null) switch
        {
            (true, true) => "the readable rows of the corrupt file and the copy written from memory",
            (false, true) => "the copy written from memory",
            _ => "the readable rows of the corrupt file",
        };

    private void WriteReport(string folder, string databasePath, int errorCode, DateTime now, string summary, SqliteRebuildResult? rebuild, SqliteMemoryCopy? memoryCopy)
    {
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"Shoko recovered its database at {now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC.");
        report.AppendLine(CultureInfo.InvariantCulture, $"Database: {databasePath}");
        report.AppendLine(CultureInfo.InvariantCulture, $"SQLite error: {errorCode} ({DatabaseCorruptedException.DescribeErrorCode(errorCode)})");
        report.AppendLine(CultureInfo.InvariantCulture, $"Original files, copied before anything changed: {folder}");
        if (memoryCopy is not null)
            report.AppendLine(CultureInfo.InvariantCulture, $"Copy written from memory: {memoryCopy.Path} ({memoryCopy.WrittenAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC)");
        report.AppendLine();
        report.AppendLine(summary);
        if (rebuild is not null)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"Schema read from {rebuild.SchemaSource}.");
            report.AppendLine();
            report.AppendLine("Table\tRows\tFrom file\tFrom memory\tSource\tNotes");
            foreach (var table in rebuild.Tables.OrderBy(table => table.Name, StringComparer.OrdinalIgnoreCase))
            {
                var notes = new List<string>();
                if (table.ReadFailed)
                    notes.Add("reading the file failed part-way");
                if (table.LostRanges.Count > 0)
                    notes.Add("unreadable rowids: " + string.Join(", ", table.LostRanges.Select(range => range.From == range.To ? $"{range.From}" : $"{range.From}-{range.To}")));
                if (table.Problem is not null)
                    notes.Add(table.Problem);
                report.AppendLine(CultureInfo.InvariantCulture, $"{table.Name}\t{table.FromFile + table.FromMemory}\t{table.FromFile}\t{table.FromMemory}\t{table.Source}\t{string.Join("; ", notes)}");
            }

            if (memoryCopy is { Skipped.Count: > 0 })
            {
                report.AppendLine();
                report.AppendLine("Cached tables the copy from memory left out:");
                foreach (var (table, reason) in memoryCopy.Skipped)
                    report.AppendLine(CultureInfo.InvariantCulture, $"{table}\t{reason}");
            }

            if (memoryCopy is { LeftOut.Count: > 0 })
            {
                var (kept, restored, unknown) = SortLeftOut(rebuild, memoryCopy);
                if (kept.Count > 0)
                {
                    report.AppendLine();
                    report.AppendLine("Rows the copy from memory left out, as their saves were refused while the database was read-only; the file's version of each was kept:");
                    report.AppendLine("Table\tKey");
                    foreach (var (table, key) in kept)
                        report.AppendLine(CultureInfo.InvariantCulture, $"{table}\t{key}");
                }

                if (restored.Count > 0)
                {
                    report.AppendLine();
                    report.AppendLine("Rows the copy from memory left out, as their saves were refused while the database was read-only, restored from memory as the file's version could not be read; each may hold a change that was refused:");
                    report.AppendLine("Table\tKey");
                    foreach (var (table, key) in restored)
                        report.AppendLine(CultureInfo.InvariantCulture, $"{table}\t{key}");
                }

                if (unknown.Count > 0)
                {
                    report.AppendLine();
                    report.AppendLine("Rows the copy from memory left out without keeping memory's version, as their saves were refused while the database was read-only; the file's version of each was kept where it could be read:");
                    report.AppendLine("Table\tKey");
                    foreach (var (table, key) in unknown)
                        report.AppendLine(CultureInfo.InvariantCulture, $"{table}\t{key}");
                }
            }

            if (rebuild.FailedStatements.Count > 0)
            {
                report.AppendLine();
                report.AppendLine("Indexes, triggers and views that could not be made:");
                foreach (var (name, error) in rebuild.FailedStatements)
                    report.AppendLine(CultureInfo.InvariantCulture, $"{name}\t{error}");
            }
        }

        try
        {
            File.WriteAllText(Path.Combine(folder, SqliteNames.RecoveryReportFileName), report.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The recovery report could not be written");
        }
    }
}
