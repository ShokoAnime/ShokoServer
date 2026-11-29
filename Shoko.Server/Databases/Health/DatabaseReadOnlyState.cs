using System;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   Why the database is read-only.
/// </summary>
/// <param name="ErrorCode">
///   The SQLite error code that revealed the corruption: <c>11</c> or <c>26</c>.
/// </param>
/// <param name="Since">When the database turned read-only, in UTC.</param>
/// <param name="Reason">Where the corruption was seen.</param>
public sealed record DatabaseReadOnlyState(int ErrorCode, DateTime Since, string Reason)
{
    /// <summary>
    ///   The copy of the cached tables written from memory, once written.
    /// </summary>
    public string? EmergencyCopyPath { get; internal set; }
}
