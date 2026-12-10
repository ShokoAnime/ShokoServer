using System;
using System.Collections.Generic;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Logging.Models;

namespace Shoko.Abstractions.Logging.Services;

/// <summary>
///   Service responsible for listing, reading, downloading, and maintaining
///   server log files.
/// </summary>
public interface ILogService
{
    #region Maintenance

    /// <summary>
    ///   Starts scheduled log maintenance.
    /// </summary>
    void StartMaintenance();

    /// <summary>
    ///   Runs log maintenance immediately using current rotation settings.
    /// </summary>
    void RunRotationMaintenance();

    #endregion

    #region Rules

    /// <summary>
    ///   Gets the log level rules in effect, in the order they apply, each
    ///   with where it comes from: the core's defaults, those of active
    ///   plugins, and the custom rules of the logging settings.
    /// </summary>
    /// <returns>The rules in effect.</returns>
    IReadOnlyList<LogLevelRuleInfo> GetLogLevelRules();

    /// <summary>
    ///   Gets the custom log level rules of the logging settings, in the
    ///   order they apply.
    /// </summary>
    /// <returns>The custom rules.</returns>
    IReadOnlyList<LogLevelRule> GetCustomLogLevelRules();

    /// <summary>
    ///   Adds a custom log level rule to the logging settings, or replaces
    ///   the one for the same pattern, compared ignoring case, in its place.
    ///   It applies at once, changing the fields it sets of the earlier rules
    ///   for the same pattern. One that is not enabled turns them off.
    /// </summary>
    /// <param name="rule">The rule.</param>
    /// <exception cref="ArgumentException">
    ///   The pattern is empty, the minimum level is not above the maximum
    ///   level, or the destination is not a valid name.
    /// </exception>
    void SetCustomLogLevelRule(LogLevelRule rule);

    /// <summary>
    ///   Removes the custom log level rule for a pattern, compared ignoring
    ///   case, from the logging settings. A default rule it replaced applies
    ///   again at once.
    /// </summary>
    /// <param name="loggerNamePattern">The rule's pattern.</param>
    /// <returns><c>true</c> if there was such a rule.</returns>
    bool RemoveCustomLogLevelRule(string loggerNamePattern);

    #endregion

    #region Destinations

    /// <summary>
    ///   Gets the log destinations the server knows of: the main log first,
    ///   as <see cref="LogDestination.Default"/>, then those declared by the
    ///   core, active plugins and the logging settings, those a rule in
    ///   effect names, and those with files left in their folders.
    /// </summary>
    /// <returns>The destinations, by name.</returns>
    IReadOnlyList<LogDestinationInfo> GetLogDestinations();

    /// <summary>
    ///   Gets the log destinations declared in the logging settings.
    /// </summary>
    /// <returns>The declared destinations.</returns>
    IReadOnlyList<LogDestination> GetCustomLogDestinations();

    /// <summary>
    ///   Declares a log destination in the logging settings, or replaces the
    ///   declaration with the same name. It applies at once, over a plugin's
    ///   declaration of the same name.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <exception cref="ArgumentException">
    ///   The name is not a valid destination name, or the retention is
    ///   negative.
    /// </exception>
    void SetCustomLogDestination(LogDestination destination);

    /// <summary>
    ///   Removes a log destination declared in the logging settings. Rules
    ///   naming it still write to it, and its files are kept.
    /// </summary>
    /// <param name="name">The destination's name.</param>
    /// <returns><c>true</c> if there was such a declaration.</returns>
    bool RemoveCustomLogDestination(string name);

    #endregion

    #region Log File Operations

    /// <summary>
    ///   Gets the ID of the currently running process. May be useful to filter
    ///   log entries.
    /// </summary>
    int ProcessID { get; }

    /// <summary>
    ///   Lists all available log files, those of every destination included,
    ///   in most recent order, with the current log file first.
    /// </summary>
    /// <returns>
    ///   The available log files.
    /// </returns>
    IReadOnlyList<LogFileInfo> GetAllLogFiles();

    /// <summary>
    ///   Gets the current log file info.
    /// </summary>
    /// <returns>
    ///   The current log file info.
    /// </returns>
    LogFileInfo GetCurrentLogFile();

    /// <summary>
    ///   Gets the file a log destination is writing to now.
    /// </summary>
    /// <param name="destination">
    ///   The destination's name, or <c>null</c> or
    ///   <see cref="LogDestination.Default"/> for the main log.
    /// </param>
    /// <returns>
    ///   The current file, or <c>null</c> when the destination has none.
    /// </returns>
    LogFileInfo? GetCurrentLogFile(string? destination);

    /// <summary>
    ///   Gets the log file info by it's identifier.
    /// </summary>
    /// <param name="fileID">
    ///   The log file identifier.
    /// </param>
    /// <returns>
    ///   The log file info, or <c>null</c> if not found.
    /// </returns>
    LogFileInfo? GetLogFileByID(Guid fileID);

    /// <summary>
    ///   Reads entries from the specified log file using line-based paging in
    ///   ascending or descending order.
    /// </summary>
    /// <param name="fileInfo">The log file to read.</param>
    /// <param name="options">
    ///   Optional. Paging, sort, date bounds, and <see cref="LogBaseOptions"/> filters.
    ///   When <c>null</c>, uses default offset/limit and ascending order.
    /// </param>
    /// <exception cref="GenericValidationException">
    ///   Thrown when the options are invalid.
    /// </exception>
    /// <returns>
    ///   The paged read result, with the first entry being the least recent in
    ///   ascending order, or the most recent in descending order.
    /// </returns>
    LogReadResult ReadLogFile(LogFileInfo fileInfo, LogReadOptions? options = null);

    /// <summary>
    ///   Opens a stream for downloading a specific log file.
    /// </summary>
    /// <param name="fileInfo">The log file to download.</param>
    /// <param name="options">
    ///   Optional. Format, date bounds, and <see cref="LogBaseOptions"/> filters.
    ///   When <c>null</c>, uses <see cref="LogSerializeFormat.Simple"/> without extra constraints.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   Thrown when <see cref="LogDownloadOptions.Format"/> is invalid.
    /// </exception>
    /// <exception cref="GenericValidationException">
    ///   Thrown when the options are invalid.
    /// </exception>
    /// <returns>
    ///   The download metadata and stream.
    /// </returns>
    LogDownloadResult DownloadLogFile(LogFileInfo fileInfo, LogDownloadOptions? options = null);

    /// <summary>
    ///   Deletes the specified log file.
    /// </summary>
    /// <param name="fileInfo">
    ///   The log file to delete.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///   Thrown when attempting to delete the current log file.
    /// </exception>
    void DeleteLogFile(LogFileInfo fileInfo);

    #endregion

    #region Range Operations

    /// <summary>
    ///   Reads entries across the readable files of the main log, or of the
    ///   logs <see cref="LogBaseOptions.Destinations"/> names merged by time,
    ///   in descending order, with optional date-range filtering and
    ///   line-based paging.
    /// </summary>
    /// <param name="options">
    ///   Optional. When <c>null</c>, uses descending order, default limit, and no date or DSL filters.
    /// </param>
    /// <exception cref="GenericValidationException">
    ///   Thrown when the options are invalid.
    /// </exception>
    /// <returns>
    ///   The paged read result, with the first entry being the most recent.
    /// </returns>
    LogReadResult ReadRange(LogReadOptions? options = null);

    /// <summary>
    ///   Opens a stream for downloading log entries across the files of the
    ///   main log in a date range, or of the logs
    ///   <see cref="LogBaseOptions.Destinations"/> names merged by time.
    /// </summary>
    /// <param name="options">
    ///   Optional. When <c>null</c>, uses <see cref="LogSerializeFormat.Simple"/> and default range behavior.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   Thrown when <see cref="LogDownloadOptions.Format"/> is invalid.
    /// </exception>
    /// <exception cref="GenericValidationException">
    ///   Thrown when the options are invalid.
    /// </exception>
    /// <returns>
    ///   The download metadata and stream.
    /// </returns>
    LogDownloadResult DownloadRange(LogDownloadOptions? options = null);

    #endregion
}
