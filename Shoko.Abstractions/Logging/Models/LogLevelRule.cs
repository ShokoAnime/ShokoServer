using Microsoft.Extensions.Logging;

namespace Shoko.Abstractions.Logging.Models;

/// <summary>
///   A log level rule for the loggers whose names match a pattern.
/// </summary>
/// <remarks>
///   <para>
///     <see cref="MaxLevel"/> drops the matching loggers' messages up to and
///     including that level. <see cref="MinLevel"/> writes their messages from
///     that level up to the log file, the console and the live log, even when
///     the levels those are set to are higher; it never sends them to an
///     OpenTelemetry collector the default level would not.
///     <see cref="Destination"/> writes the messages it keeps to a log file
///     of their own instead of the main one.
///   </para>
///   <para>
///     Rules are applied in order: the core's defaults, then each active
///     plugin's in load order, then the custom rules of the logging settings.
///     A later rule for the same pattern, compared ignoring case, changes
///     the fields it sets and keeps the earlier rule's other fields; a
///     <c>null</c> field inherits. <see cref="LogLevel.None"/> sets a level
///     to none, and <see cref="IsEnabled"/> set to <c>false</c> turns the
///     pattern's earlier rule off. An inherited level that the rule's own
///     level contradicts, such as an inherited maximum at or above a new
///     minimum, is dropped.
///   </para>
/// </remarks>
public sealed class LogLevelRule
{
    /// <summary>
    ///   The pattern of the logger names the rule applies to, as NLog matches
    ///   them: a name, or one with a <c>*</c> at its start, its end or both,
    ///   such as <c>ModelContextProtocol.*</c>.
    /// </summary>
    public required string LoggerNamePattern { get; init; }

    /// <summary>
    ///   The lowest level written for the matching loggers, below the levels
    ///   the log file, the console and the live log are set to,
    ///   <see cref="LogLevel.None"/> for none, or <c>null</c> to inherit it.
    ///   Must be above <see cref="MaxLevel"/> when both are set.
    /// </summary>
    public LogLevel? MinLevel { get; init; }

    /// <summary>
    ///   The highest level dropped for the matching loggers,
    ///   <see cref="LogLevel.None"/> to drop nothing, or <c>null</c> to
    ///   inherit it. A dropped message is kept from every later rule,
    ///   including those of broader patterns.
    /// </summary>
    public LogLevel? MaxLevel { get; init; }

    /// <summary>
    ///   The log the kept messages are written to, as
    ///   <see cref="LogDestination.Name"/> gives it,
    ///   <see cref="LogDestination.Default"/> for the main log, or <c>null</c>
    ///   to inherit it. A rule in effect that nothing gave one names
    ///   <see cref="LogDestination.Default"/>. The console, the live log and an OpenTelemetry
    ///   collector still get the messages, tagged with the destination.
    /// </summary>
    public string? Destination { get; init; }

    /// <summary>
    ///   Whether the rule applies. A rule that does not turns off the earlier
    ///   rules for its pattern, so a custom rule can turn off a default one.
    /// </summary>
    public bool IsEnabled { get; init; } = true;
}
