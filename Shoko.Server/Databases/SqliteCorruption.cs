using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using NHibernate;

namespace Shoko.Server.Databases;

/// <summary>
///   Tells a failure caused by a corrupt SQLite file apart from the others.
/// </summary>
public static class SqliteCorruption
{
    /// <summary>
    ///   <c>SQLITE_CORRUPT</c>: the database disk image is malformed.
    /// </summary>
    public const int CorruptErrorCode = 11;

    /// <summary>
    ///   <c>SQLITE_NOTADB</c>: the file is not a database.
    /// </summary>
    public const int NotADatabaseErrorCode = 26;

    /// <summary>
    ///   Finds the corruption error code of a failure, bare or wrapped, as
    ///   NHibernate wraps it in a <see cref="HibernateException"/>.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="errorCode">The error code found, else <c>0</c>.</param>
    /// <returns>Whether the failure comes from a corrupt file.</returns>
    public static bool TryGetErrorCode(Exception? exception, out int errorCode)
        => TryFind(exception, out errorCode, out _);

    /// <summary>
    ///   Whether a failure comes from a corrupt file.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <returns><c>true</c> for error codes 11 and 26.</returns>
    public static bool IsCorruption(Exception? exception)
        => TryGetErrorCode(exception, out _);

    /// <summary>
    ///   Finds the corruption error code of a failure of the core's own
    ///   database, as the queue's and the plugins' databases go through EF
    ///   Core instead: a failure NHibernate wrapped, or one thrown under the
    ///   core's repositories or database code and not under EF Core.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="errorCode">The error code found, else <c>0</c>.</param>
    /// <returns>Whether the core's database file is corrupt.</returns>
    public static bool TryGetCoreErrorCode(Exception? exception, out int errorCode)
    {
        if (!TryFind(exception, out errorCode, out var source))
            return false;

        var trace = source.StackTrace ?? string.Empty;
        if (trace.Contains("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
        {
            errorCode = 0;
            return false;
        }

        if (trace.Contains("NHibernate.", StringComparison.Ordinal) ||
            trace.Contains("Shoko.Server.Repositories.", StringComparison.Ordinal) ||
            trace.Contains("Shoko.Server.Databases.", StringComparison.Ordinal))
            return true;

        foreach (var current in Walk(exception))
        {
            if (current is HibernateException)
                return true;
        }

        errorCode = 0;
        return false;
    }

    /// <summary>
    ///   Whether a primary or extended SQLite result code is a corruption one.
    /// </summary>
    /// <param name="code">The code.</param>
    /// <returns><c>true</c> for codes 11 and 26 and their extended codes.</returns>
    public static bool IsCorruptionCode(int code)
        => (code & 0xFF) is CorruptErrorCode or NotADatabaseErrorCode;

    private static bool TryFind(Exception? exception, out int errorCode, out Exception source)
    {
        foreach (var current in Walk(exception))
        {
            if (current is SqliteException sqliteException && IsCorruptionCode(sqliteException.SqliteErrorCode))
            {
                errorCode = sqliteException.SqliteErrorCode & 0xFF;
                source = current;
                return true;
            }

            // A schema step reports its failure as text.
            if (current is DatabaseCommandException { Message: var message })
            {
                if (message.Contains("SQLite Error 11:", StringComparison.Ordinal))
                {
                    errorCode = CorruptErrorCode;
                    source = current;
                    return true;
                }

                if (message.Contains("SQLite Error 26:", StringComparison.Ordinal))
                {
                    errorCode = NotADatabaseErrorCode;
                    source = current;
                    return true;
                }
            }
        }

        errorCode = 0;
        source = null!;
        return false;
    }

    private static IEnumerable<Exception> Walk(Exception? exception)
    {
        var pending = new Stack<Exception>();
        if (exception is not null)
            pending.Push(exception);
        var seen = 0;
        while (pending.Count > 0 && seen++ < 64)
        {
            var current = pending.Pop();
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    pending.Push(inner);
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }
    }
}
