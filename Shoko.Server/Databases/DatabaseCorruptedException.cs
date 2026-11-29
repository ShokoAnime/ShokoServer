using System;
using System.Globalization;
using System.Text;

namespace Shoko.Server.Databases;

/// <summary>
///   The SQLite database file is corrupt and could not be recovered at start,
///   so the server stops starting. Its message tells the admin where the
///   original files are and which backup to restore by hand.
/// </summary>
public class DatabaseCorruptedException : Exception
{
    /// <summary>
    ///   The SQLite error code that revealed the corruption: <c>11</c>
    ///   (<c>SQLITE_CORRUPT</c>) or <c>26</c> (<c>SQLITE_NOTADB</c>).
    /// </summary>
    public int ErrorCode { get; }

    /// <summary>
    ///   The database file.
    /// </summary>
    public string DatabasePath { get; }

    /// <summary>
    ///   The folder the database file and its <c>-wal</c> and <c>-shm</c>
    ///   files were copied into, if they were.
    /// </summary>
    public string? OriginalsFolder { get; }

    /// <summary>
    ///   The newest database backup, if there is one.
    /// </summary>
    public string? NewestBackupPath { get; }

    /// <summary>
    ///   When the newest backup was written, in UTC, if there is one.
    /// </summary>
    public DateTime? NewestBackupTime { get; }

    /// <summary>
    ///   Whether a recovery was tried.
    /// </summary>
    public bool RecoveryAttempted { get; }

    /// <summary>
    ///   Why the recovery failed, or why none was tried.
    /// </summary>
    public string? RecoveryFailureReason { get; }

    /// <summary>
    ///   Makes the exception.
    /// </summary>
    /// <param name="errorCode">The SQLite error code.</param>
    /// <param name="databasePath">The database file.</param>
    /// <param name="originalsFolder">The folder the originals were copied into, if any.</param>
    /// <param name="newestBackupPath">The newest backup, if any.</param>
    /// <param name="newestBackupTime">When the newest backup was written, in UTC.</param>
    /// <param name="recoveryAttempted">Whether a recovery was tried.</param>
    /// <param name="recoveryFailureReason">Why the recovery failed.</param>
    /// <param name="innerException">The failure that revealed the corruption.</param>
    public DatabaseCorruptedException(
        int errorCode,
        string databasePath,
        string? originalsFolder,
        string? newestBackupPath,
        DateTime? newestBackupTime,
        bool recoveryAttempted,
        string? recoveryFailureReason,
        Exception? innerException = null
    ) : base(BuildMessage(errorCode, databasePath, originalsFolder, newestBackupPath, newestBackupTime, recoveryAttempted, recoveryFailureReason), innerException)
    {
        ErrorCode = errorCode;
        DatabasePath = databasePath;
        OriginalsFolder = originalsFolder;
        NewestBackupPath = newestBackupPath;
        NewestBackupTime = newestBackupTime;
        RecoveryAttempted = recoveryAttempted;
        RecoveryFailureReason = recoveryFailureReason;
    }

    /// <summary>
    ///   Tells the admin what happened and what to do.
    /// </summary>
    internal static string BuildMessage(
        int errorCode,
        string databasePath,
        string? originalsFolder,
        string? newestBackupPath,
        DateTime? newestBackupTime,
        bool recoveryAttempted,
        string? recoveryFailureReason
    )
    {
        var message = new StringBuilder();
        message.Append(CultureInfo.InvariantCulture, $"The database file \"{databasePath}\" is corrupt (SQLite error {errorCode}: {DescribeErrorCode(errorCode)}).");
        message.Append(recoveryAttempted
            ? $" Recovering it failed: {recoveryFailureReason ?? "unknown reason"}."
            : $" It could not be recovered: {recoveryFailureReason ?? "unknown reason"}.");
        if (originalsFolder is not null)
            message.Append(CultureInfo.InvariantCulture, $" The original files were copied to \"{originalsFolder}\".");
        if (newestBackupPath is not null)
        {
            var date = newestBackupTime is { } time ? $" from {time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC" : string.Empty;
            message.Append(CultureInfo.InvariantCulture, $" The newest backup is \"{newestBackupPath}\"{date}. Stop the server, copy the backup over \"{databasePath}\", remove its -wal and -shm files, and start the server again.");
        }
        else
        {
            message.Append(" No database backup was found. Stop the server, replace the database file with a backup of your own or remove it to start over, and start the server again.");
        }

        return message.ToString();
    }

    /// <summary>
    ///   The SQLite name of a corruption error code.
    /// </summary>
    /// <param name="errorCode">The error code.</param>
    /// <returns>Its description.</returns>
    internal static string DescribeErrorCode(int errorCode) => errorCode switch
    {
        SqliteCorruption.CorruptErrorCode => "database disk image is malformed",
        SqliteCorruption.NotADatabaseErrorCode => "file is not a database",
        _ => "unknown error",
    };
}
