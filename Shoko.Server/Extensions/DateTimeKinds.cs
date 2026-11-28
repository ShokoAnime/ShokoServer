using System;

namespace Shoko.Server.Extensions;

/// <summary>
/// Moves timestamps between the database's clocks and the UTC the
/// abstractions promise.
/// </summary>
/// <remarks>
/// The database keeps most timestamps in the server's local time, and a few
/// columns in UTC; both come back from NHibernate without a kind. Every
/// <see cref="DateTime"/> handed to plugins is UTC, so the implementations read
/// a column with <see cref="FromLocalColumn(DateTime)"/> or
/// <see cref="FromUtcColumn(DateTime)"/>, and store what they are given with
/// <see cref="ToLocalColumn(DateTime)"/>.
/// </remarks>
public static class DateTimeKinds
{
    /// <summary>
    /// Reads a value from a column holding local time as UTC. A value without
    /// a kind is read as local time.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The same point in time, as a UTC <see cref="DateTime"/>.</returns>
    public static DateTime FromLocalColumn(this DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime(),
            _ => value.ToUniversalTime(),
        };

    /// <inheritdoc cref="FromLocalColumn(DateTime)"/>
    public static DateTime? FromLocalColumn(this DateTime? value)
        => value is { } dateTime ? dateTime.FromLocalColumn() : null;

    /// <summary>
    /// Reads a value from a column holding UTC, or a value the contract says is
    /// UTC, as UTC. A value without a kind is read as UTC.
    /// </summary>
    /// <param name="value">The stored or given value.</param>
    /// <returns>The same point in time, as a UTC <see cref="DateTime"/>.</returns>
    public static DateTime FromUtcColumn(this DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value.ToUniversalTime(),
        };

    /// <inheritdoc cref="FromUtcColumn(DateTime)"/>
    public static DateTime? FromUtcColumn(this DateTime? value)
        => value is { } dateTime ? dateTime.FromUtcColumn() : null;

    /// <summary>
    /// Turns a value given through the abstractions into the local time a
    /// column holding local time stores. A value without a kind is read as
    /// UTC, as the abstractions' contract says.
    /// </summary>
    /// <param name="value">The given value.</param>
    /// <returns>The same point in time, as a local <see cref="DateTime"/>.</returns>
    public static DateTime ToLocalColumn(this DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Local => value,
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToLocalTime(),
            _ => value.ToLocalTime(),
        };

    /// <inheritdoc cref="ToLocalColumn(DateTime)"/>
    public static DateTime? ToLocalColumn(this DateTime? value)
        => value is { } dateTime ? dateTime.ToLocalColumn() : null;
}
