using System;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   A write refused before it reached the database file, because the file
///   was found corrupt while the server ran and the database is read-only
///   until the server restarts and recovers it.
/// </summary>
public sealed class DatabaseReadOnlyException : Exception
{
    /// <summary>
    ///   The message every refused write carries.
    /// </summary>
    public const string ReadOnlyMessage = "The database file is corrupt; it is read-only until the server restarts and recovers it";

    /// <summary>
    ///   Makes the exception.
    /// </summary>
    public DatabaseReadOnlyException() : base(ReadOnlyMessage)
    {
    }
}
