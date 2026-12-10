using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Logging.Models;
using Shoko.Abstractions.Logging.Services;
using Shoko.Abstractions.Web.Attributes;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.ModelBinders;
using Shoko.Server.API.v3.Models.Logging;
using Shoko.Server.Services;
using Shoko.Server.Settings;

using LogReadResult = Shoko.Server.API.v3.Models.Logging.LogReadResult;

namespace Shoko.Server.API.v3.Controllers;

/// <summary>
/// Controller responsible for listing, reading, and downloading log files.
/// </summary>
[ApiController]
[Route("/api/v{version:apiVersion}/[controller]")]
[ApiV3]
[Authorize(Roles = "admin,init")]
[DatabaseBlockedExempt]
[InitFriendly]
public class LoggingController(ISettingsProvider settingsProvider, ILogService logService) : BaseController(settingsProvider)
{
    /// <summary>
    ///   Get the ID of the currently running process.
    /// </summary>
    /// <returns>
    ///   The process ID.
    /// </returns>
    [HttpGet("ProcessID")]
    public ActionResult<int> GetProcessID() => logService.ProcessID;

    /// <summary>
    ///   Get the log level rules in effect, in the order they apply.
    /// </summary>
    /// <remarks>
    ///   The core's defaults come first, then those of active plugins in load
    ///   order, then the custom rules from the logging settings
    ///   (`Logging.LogLevelRules`). A later rule for the same pattern, compared
    ///   ignoring case, takes the earlier one's place, and says which source it
    ///   replaced. A custom rule with neither level turns a default
    ///   off.
    /// </remarks>
    /// <returns>
    ///   The rules in effect.
    /// </returns>
    [HttpGet("Rules")]
    public ActionResult<List<Models.Logging.LogLevelRule>> GetLogLevelRules()
        => logService.GetLogLevelRules().Select(info => new Models.Logging.LogLevelRule(info)).ToList();

    /// <summary>
    ///   Get the custom log level rules of the logging settings, in the order
    ///   they apply.
    /// </summary>
    /// <returns>
    ///   The custom rules.
    /// </returns>
    [HttpGet("Rules/Custom")]
    public ActionResult<List<CustomLogLevelRule>> GetCustomLogLevelRules()
        => logService.GetCustomLogLevelRules().Select(rule => new CustomLogLevelRule(rule)).ToList();

    /// <summary>
    ///   Add a custom log level rule, or replace the one for the same pattern,
    ///   compared ignoring case. It applies at once.
    /// </summary>
    /// <remarks>
    ///   A rule changes the fields it sets of a core or plugin default for the
    ///   same pattern and keeps the others; one that is not enabled turns the
    ///   default off.
    /// </remarks>
    /// <param name="body">The rule.</param>
    /// <returns>
    ///   The custom rules.
    /// </returns>
    [HttpPut("Rules/Custom")]
    public ActionResult<List<CustomLogLevelRule>> SetCustomLogLevelRule([FromBody] CustomLogLevelRule body)
    {
        if (body is { MinLevel: { } min and not LogLevel.None, MaxLevel: { } max and not LogLevel.None } && min <= max)
            return ValidationProblem("The minimum level must be above the maximum level.", nameof(body.MinLevel));
        if (!IsValidDestination(body.Destination))
            return ValidationProblem($"\"{body.Destination}\" is not a valid log destination name.", nameof(body.Destination));

        logService.SetCustomLogLevelRule(body.ToRule());
        return GetCustomLogLevelRules();
    }

    /// <summary>
    ///   Remove the custom log level rule for a pattern, compared ignoring
    ///   case. A default rule it replaced applies again at once.
    /// </summary>
    /// <param name="pattern">The rule's pattern.</param>
    /// <returns>
    ///   The custom rules left.
    /// </returns>
    [HttpDelete("Rules/Custom")]
    public ActionResult<List<CustomLogLevelRule>> RemoveCustomLogLevelRule([FromQuery, Required] string pattern)
    {
        if (!logService.RemoveCustomLogLevelRule(pattern))
            return NotFound("No custom rule has that pattern.");

        return GetCustomLogLevelRules();
    }

    /// <summary>
    ///   List the log destinations the server knows of: those declared by
    ///   active plugins and the logging settings, those a rule in effect
    ///   names, and those with files left in their folders.
    /// </summary>
    /// <returns>
    ///   The destinations, by name.
    /// </returns>
    [HttpGet("Destination")]
    public ActionResult<List<Models.Logging.LogDestination>> GetLogDestinations()
        => logService.GetLogDestinations().Select(destination => new Models.Logging.LogDestination(destination)).ToList();

    /// <summary>
    ///   List the log destinations declared in the logging settings.
    /// </summary>
    /// <returns>
    ///   The declared destinations.
    /// </returns>
    [HttpGet("Destination/Custom")]
    public ActionResult<List<CustomLogDestination>> GetCustomLogDestinations()
        => logService.GetCustomLogDestinations().Select(destination => new CustomLogDestination(destination)).ToList();

    /// <summary>
    ///   Declare a log destination in the logging settings, or replace the
    ///   declaration with the same name. It replaces a plugin's declaration
    ///   of the same name.
    /// </summary>
    /// <param name="body">The destination.</param>
    /// <returns>
    ///   The declared destinations.
    /// </returns>
    [HttpPut("Destination/Custom")]
    public ActionResult<List<CustomLogDestination>> SetCustomLogDestination([FromBody] CustomLogDestination body)
    {
        if (!Shoko.Abstractions.Logging.Models.LogDestination.IsValidName(body.Name))
            return ValidationProblem($"\"{body.Name}\" is not a valid log destination name.", nameof(body.Name));

        logService.SetCustomLogDestination(body.ToDestination());
        return GetCustomLogDestinations();
    }

    /// <summary>
    ///   Remove a log destination declared in the logging settings. Rules
    ///   naming it still write to it, and its files are kept.
    /// </summary>
    /// <param name="name">The destination's name.</param>
    /// <returns>
    ///   The declared destinations left.
    /// </returns>
    [HttpDelete("Destination/Custom")]
    public ActionResult<List<CustomLogDestination>> RemoveCustomLogDestination([FromQuery, Required] string name)
    {
        if (!logService.RemoveCustomLogDestination(name))
            return NotFound("No declared destination has that name.");

        return GetCustomLogDestinations();
    }

    /// <summary>
    ///   Checks that a destination given to a route is a valid name, the main
    ///   log's or none.
    /// </summary>
    private static bool IsValidDestination(string? destination)
        => string.IsNullOrEmpty(destination) || destination is Shoko.Abstractions.Logging.Models.LogDestination.Default || Shoko.Abstractions.Logging.Models.LogDestination.IsValidName(destination);

    /// <summary>
    ///   Finds the first destination pattern given to a range route that is
    ///   not valid.
    /// </summary>
    private static string? FindInvalidDestination(IEnumerable<string>? destinations)
        => destinations?.FirstOrDefault(destination => !Shoko.Abstractions.Logging.Models.LogDestination.IsValidPattern(destination));

    /// <summary>
    /// Read log entries across files filtered by a date range.
    /// </summary>
    /// <remarks>
    /// **Log filter DSL** (`logger`, `caller`, `message`, `exception` query parameters):
    ///
    /// - If the value has no **':'** in the string, it is shorthand for <c>c:&lt;entire value&gt;</c> (substring, case-sensitive).
    /// - Otherwise the first character is the **mode**: <c>c</c> contains, <c>=</c> equals, <c>^</c> starts with, <c>$</c> ends with, <c>~</c> fuzzy (always case-insensitive), <c>*</c> regex.
    /// - After the mode and before the first <c>:</c>: optional <c>!</c> (negate) and optional <c>#</c> (case-insensitive for <c>c</c>, <c>=</c>, <c>^</c>, <c>$</c>), each at most once, in either order. <c>#</c> is ignored for <c>~</c> and <c>*</c>.
    /// - **Payload** is everything after the first <c>:</c> only (e.g. <c>c:^:foo</c> contains the substring <c>^:foo</c>).
    /// - **Regex** (<c>*:</c>): raw pattern or <c>/pattern/flags</c>; default case-sensitive; flag <c>i</c> = ignore case.
    /// - **Exception** query param: entry exception text is compared as <c>null</c> coalesced to <c>""</c>. <c>=:</c> matches lines with no exception text; <c>=!:</c> matches lines with non-empty exception text.
    /// - A filter is **inactive** when the query parameter is omitted; empty or whitespace-only values are still valid DSL.
    ///
    /// Plugin authors: same strings as <see cref="LogBaseOptions"/> filter properties.
    /// </remarks>
    /// <param name="from">Optional start date (inclusive).</param>
    /// <param name="to">Optional end date (inclusive).</param>
    /// <param name="offset">Line offset to start from.</param>
    /// <param name="limit">Maximum number of entries to return.</param>
    /// <param name="descending">Set to <c>true</c> for newest-first ordering. Defaults to <c>true</c>.</param>
    /// <param name="level">Comma-separated <see cref="LogLevel"/> names to include (e.g. <c>Error,Warning</c>).</param>
    /// <param name="logger">Optional DSL filter on logger name; inactive when omitted. See remarks.</param>
    /// <param name="caller">Optional DSL filter on caller; inactive when omitted. See remarks.</param>
    /// <param name="message">Optional DSL filter on message; inactive when omitted. See remarks.</param>
    /// <param name="exception">Optional DSL filter on exception text (<c>entry.Exception ?? ""</c>); inactive when omitted. See remarks.</param>
    /// <param name="processID">Exact process id.</param>
    /// <param name="threadID">Exact thread id.</param>
    /// <param name="destination">Comma-separated log destination patterns to read, merged by time: names, <c>default</c> for the main log, <c>*</c> matching any run of characters, and <c>!</c> before a pattern to leave out what it matches (with only exclusions, every other destination), such as <c>kaname.*,!kaname.encode</c>. Nothing reads the main log.</param>
    /// <returns>The paged log read result.</returns>
    [HttpGet("Range/Read")]
    public ActionResult<LogReadResult> GetLogRange(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery, Range(0, int.MaxValue)] uint offset = 0,
        [FromQuery, Range(0, 1000)] uint limit = 100,
        [FromQuery] bool descending = true,
        [FromQuery] string? level = null,
        [FromQuery] string? logger = null,
        [FromQuery] string? caller = null,
        [FromQuery] string? message = null,
        [FromQuery] string? exception = null,
        [FromQuery] int? processID = null,
        [FromQuery] int? threadID = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] List<string>? destination = null
    )
    {
        if (from.HasValue && to.HasValue && from > to)
        {
            ModelState.AddModelError(nameof(to), "The 'to' query parameter must be after 'from'.");
            ModelState.AddModelError(nameof(from), "The 'from' query parameter must be before 'to'.");
            return ValidationProblem(ModelState);
        }

        if (FindInvalidDestination(destination) is { } invalidDestination)
            return ValidationProblem($"\"{invalidDestination}\" is not a valid log destination pattern.", nameof(destination));
        if (!TryBuildLogReadOptions(from, to, offset, limit, descending, level, logger, caller, message, exception, processID, threadID, out var readOptions, out var dslError))
            return ValidationProblem(dslError);

        readOptions.Destinations = destination;
        return new LogReadResult(logService.ReadRange(readOptions));
    }
    /// <summary>
    /// Download log entries across files filtered by a date range.
    /// </summary>
    /// <remarks>
    /// **Log filter DSL** (`logger`, `caller`, `message`, `exception` query parameters):
    ///
    /// - If the value has no **':'** in the string, it is shorthand for <c>c:&lt;entire value&gt;</c> (substring, case-sensitive).
    /// - Otherwise the first character is the **mode**: <c>c</c> contains, <c>=</c> equals, <c>^</c> starts with, <c>$</c> ends with, <c>~</c> fuzzy (always case-insensitive), <c>*</c> regex.
    /// - After the mode and before the first <c>:</c>: optional <c>!</c> (negate) and optional <c>#</c> (case-insensitive for <c>c</c>, <c>=</c>, <c>^</c>, <c>$</c>), each at most once, in either order. <c>#</c> is ignored for <c>~</c> and <c>*</c>.
    /// - **Payload** is everything after the first <c>:</c> only (e.g. <c>c:^:foo</c> contains the substring <c>^:foo</c>).
    /// - **Regex** (<c>*:</c>): raw pattern or <c>/pattern/flags</c>; default case-sensitive; flag <c>i</c> = ignore case.
    /// - **Exception** query param: entry exception text is compared as <c>null</c> coalesced to <c>""</c>. <c>=:</c> matches lines with no exception text; <c>=!:</c> matches lines with non-empty exception text.
    /// - A filter is **inactive** when the query parameter is omitted; empty or whitespace-only values are still valid DSL.
    ///
    /// Plugin authors: same strings as <see cref="LogBaseOptions"/> filter properties.
    /// </remarks>
    /// <param name="from">Optional start date (inclusive).</param>
    /// <param name="to">Optional end date (inclusive).</param>
    /// <param name="format">Format to return the log entries as.</param>
    /// <param name="level">Comma-separated <see cref="LogLevel"/> names to include.</param>
    /// <param name="logger">Optional DSL filter on logger; inactive when omitted. See remarks.</param>
    /// <param name="caller">Optional DSL filter on caller; inactive when omitted. See remarks.</param>
    /// <param name="message">Optional DSL filter on message; inactive when omitted. See remarks.</param>
    /// <param name="exception">Optional DSL filter on exception text; inactive when omitted. See remarks.</param>
    /// <param name="processID">Exact process id.</param>
    /// <param name="threadID">Exact thread id.</param>
    /// <param name="destination">Comma-separated log destination patterns to read, merged by time: names, <c>default</c> for the main log, <c>*</c> matching any run of characters, and <c>!</c> before a pattern to leave out what it matches (with only exclusions, every other destination), such as <c>kaname.*,!kaname.encode</c>. Nothing reads the main log.</param>
    /// <returns>The generated download response.</returns>
    [HttpGet("Range/Download")]
    public ActionResult DownloadLogRange(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] LogSerializeFormat format = LogSerializeFormat.Simple,
        [FromQuery] string? level = null,
        [FromQuery] string? logger = null,
        [FromQuery] string? caller = null,
        [FromQuery] string? message = null,
        [FromQuery] string? exception = null,
        [FromQuery] int? processID = null,
        [FromQuery] int? threadID = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] List<string>? destination = null
    )
    {
        if (from.HasValue && to.HasValue && from > to)
        {
            ModelState.AddModelError(nameof(to), "The 'to' query parameter must be after 'from'.");
            ModelState.AddModelError(nameof(from), "The 'from' query parameter must be before 'to'.");
            return ValidationProblem(ModelState);
        }

        if (FindInvalidDestination(destination) is { } invalidDestination)
            return ValidationProblem($"\"{invalidDestination}\" is not a valid log destination pattern.", nameof(destination));
        if (!TryBuildLogDownloadOptions(from, to, format, level, logger, caller, message, exception, processID, threadID, out var downloadOptions, out var dslError))
            return ValidationProblem(dslError);

        downloadOptions.Destinations = destination;
        var download = logService.DownloadRange(downloadOptions);
        return File(download.Stream, download.ContentType, download.FileName);
    }

    /// <summary>
    /// List all available log files.
    /// </summary>
    /// <returns>The available log files.</returns>
    [HttpGet("File")]
    public ActionResult<List<LogFile>> GetLogFiles()
        => logService.GetAllLogFiles().Select(file => new LogFile(file)).ToList();

    /// <summary>
    /// Get the current log file.
    /// </summary>
    /// <param name="destination">The log destination, or <c>default</c> or nothing for the main log.</param>
    /// <returns>The current log file.</returns>
    [HttpGet("File/Current")]
    public ActionResult<LogFile> GetCurrentLogFile([FromQuery] string? destination = null)
    {
        if (!IsValidDestination(destination))
            return ValidationProblem($"\"{destination}\" is not a valid log destination name.", nameof(destination));
        if (logService.GetCurrentLogFile(destination) is not { } file)
            return NotFound("The log destination has no current file.");

        return new LogFile(file);
    }

    /// <summary>
    /// Read the current log file using line-based paging.
    /// </summary>
    /// <remarks>
    /// **Log filter DSL** (`logger`, `caller`, `message`, `exception` query parameters):
    ///
    /// - If the value has no **':'** in the string, it is shorthand for <c>c:&lt;entire value&gt;</c> (substring, case-sensitive).
    /// - Otherwise the first character is the **mode**: <c>c</c> contains, <c>=</c> equals, <c>^</c> starts with, <c>$</c> ends with, <c>~</c> fuzzy (always case-insensitive), <c>*</c> regex.
    /// - After the mode and before the first <c>:</c>: optional <c>!</c> (negate) and optional <c>#</c> (case-insensitive for <c>c</c>, <c>=</c>, <c>^</c>, <c>$</c>), each at most once, in either order. <c>#</c> is ignored for <c>~</c> and <c>*</c>.
    /// - **Payload** is everything after the first <c>:</c> only (e.g. <c>c:^:foo</c> contains the substring <c>^:foo</c>).
    /// - **Regex** (<c>*:</c>): raw pattern or <c>/pattern/flags</c>; default case-sensitive; flag <c>i</c> = ignore case.
    /// - **Exception** query param: entry exception text is compared as <c>null</c> coalesced to <c>""</c>. <c>=:</c> matches lines with no exception text; <c>=!:</c> matches lines with non-empty exception text.
    /// - A filter is **inactive** when the query parameter is omitted; empty or whitespace-only values are still valid DSL.
    ///
    /// Plugin authors: same strings as <see cref="LogBaseOptions"/> filter properties.
    /// </remarks>
    /// <param name="from">Optional start date (inclusive, UTC).</param>
    /// <param name="to">Optional end date (inclusive, UTC).</param>
    /// <param name="offset">Line offset to start from.</param>
    /// <param name="limit">Maximum number of entries to return.</param>
    /// <param name="descending">If <c>true</c>, return newest entries first.</param>
    /// <param name="level">Comma-separated <see cref="LogLevel"/> names to include.</param>
    /// <param name="logger">Optional DSL filter on logger; inactive when omitted. See remarks.</param>
    /// <param name="caller">Optional DSL filter on caller; inactive when omitted. See remarks.</param>
    /// <param name="message">Optional DSL filter on message; inactive when omitted. See remarks.</param>
    /// <param name="exception">Optional DSL filter on exception text; inactive when omitted. See remarks.</param>
    /// <param name="processID">Exact process id.</param>
    /// <param name="threadID">Exact thread id.</param>
    /// <param name="destination">The log destination to read, or <c>default</c> or nothing for the main log.</param>
    /// <returns>The paged log read result.</returns>
    [HttpGet("File/Current/Read")]
    public ActionResult<LogReadResult> GetCurrentLogs(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery, Range(0, int.MaxValue)] uint offset = 0,
        [FromQuery, Range(0, 1000)] uint limit = 100,
        [FromQuery] bool descending = false,
        [FromQuery] string? level = null,
        [FromQuery] string? logger = null,
        [FromQuery] string? caller = null,
        [FromQuery] string? message = null,
        [FromQuery] string? exception = null,
        [FromQuery] int? processID = null,
        [FromQuery] int? threadID = null,
        [FromQuery] string? destination = null
    )
    {
        if (from.HasValue && to.HasValue && from > to)
        {
            ModelState.AddModelError(nameof(to), "The 'to' query parameter must be after 'from'.");
            ModelState.AddModelError(nameof(from), "The 'from' query parameter must be before 'to'.");
            return ValidationProblem(ModelState);
        }

        if (!IsValidDestination(destination))
            return ValidationProblem($"\"{destination}\" is not a valid log destination name.", nameof(destination));
        if (logService.GetCurrentLogFile(destination) is not { } fileInfo)
            return NotFound("The log destination has no current file.");
        if (fileInfo.Format is not LogFileFormat.JsonL)
            return ValidationProblem("Only JSONL logs support offset/limit reads.");

        if (!TryBuildLogReadOptions(from, to, offset, limit, descending, level, logger, caller, message, exception, processID, threadID, out var readOptions, out var dslError))
            return ValidationProblem(dslError);

        return new LogReadResult(logService.ReadLogFile(fileInfo, readOptions));
    }

    /// <summary>
    /// Download the current log file.
    /// </summary>
    /// <remarks>
    /// **Log filter DSL** (`logger`, `caller`, `message`, `exception` query parameters):
    ///
    /// - If the value has no **':'** in the string, it is shorthand for <c>c:&lt;entire value&gt;</c> (substring, case-sensitive).
    /// - Otherwise the first character is the **mode**: <c>c</c> contains, <c>=</c> equals, <c>^</c> starts with, <c>$</c> ends with, <c>~</c> fuzzy (always case-insensitive), <c>*</c> regex.
    /// - After the mode and before the first <c>:</c>: optional <c>!</c> (negate) and optional <c>#</c> (case-insensitive for <c>c</c>, <c>=</c>, <c>^</c>, <c>$</c>), each at most once, in either order. <c>#</c> is ignored for <c>~</c> and <c>*</c>.
    /// - **Payload** is everything after the first <c>:</c> only (e.g. <c>c:^:foo</c> contains the substring <c>^:foo</c>).
    /// - **Regex** (<c>*:</c>): raw pattern or <c>/pattern/flags</c>; default case-sensitive; flag <c>i</c> = ignore case.
    /// - **Exception** query param: entry exception text is compared as <c>null</c> coalesced to <c>""</c>. <c>=:</c> matches lines with no exception text; <c>=!:</c> matches lines with non-empty exception text.
    /// - A filter is **inactive** when the query parameter is omitted; empty or whitespace-only values are still valid DSL.
    ///
    /// Plugin authors: same strings as <see cref="LogBaseOptions"/> filter properties.
    /// </remarks>
    /// <param name="from">Optional start date (inclusive, UTC).</param>
    /// <param name="to">Optional end date (inclusive, UTC).</param>
    /// <param name="format">Format to return the log entries as.</param>
    /// <param name="level">Comma-separated <see cref="LogLevel"/> names to include.</param>
    /// <param name="logger">Optional DSL filter on logger; inactive when omitted. See remarks.</param>
    /// <param name="caller">Optional DSL filter on caller; inactive when omitted. See remarks.</param>
    /// <param name="message">Optional DSL filter on message; inactive when omitted. See remarks.</param>
    /// <param name="exception">Optional DSL filter on exception text; inactive when omitted. See remarks.</param>
    /// <param name="processID">Exact process id.</param>
    /// <param name="threadID">Exact thread id.</param>
    /// <param name="destination">The log destination to read, or <c>default</c> or nothing for the main log.</param>
    /// <returns>The current log file download response.</returns>
    [HttpGet("File/Current/Download")]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    public ActionResult DownloadCurrentLogFile(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] LogSerializeFormat format = LogSerializeFormat.Simple,
        [FromQuery] string? level = null,
        [FromQuery] string? logger = null,
        [FromQuery] string? caller = null,
        [FromQuery] string? message = null,
        [FromQuery] string? exception = null,
        [FromQuery] int? processID = null,
        [FromQuery] int? threadID = null,
        [FromQuery] string? destination = null
    )
    {
        if (from.HasValue && to.HasValue && from > to)
        {
            ModelState.AddModelError(nameof(to), "The 'to' query parameter must be after 'from'.");
            ModelState.AddModelError(nameof(from), "The 'from' query parameter must be before 'to'.");
            return ValidationProblem(ModelState);
        }

        if (!IsValidDestination(destination))
            return ValidationProblem($"\"{destination}\" is not a valid log destination pattern.", nameof(destination));
        if (!TryBuildLogDownloadOptions(from, to, format, level, logger, caller, message, exception, processID, threadID, out var downloadOptions, out var dslError))
            return ValidationProblem(dslError);
        if (logService.GetCurrentLogFile(destination) is not { } fileInfo)
            return NotFound("The log destination has no current file.");

        var download = logService.DownloadLogFile(fileInfo, downloadOptions);
        return File(download.Stream, download.ContentType, download.FileName);
    }

    /// <summary>
    /// Get a specific log file by identifier.
    /// </summary>
    /// <param name="fileID">Log file identifier.</param>
    /// <returns>The log file metadata.</returns>
    [HttpGet("File/{fileID}")]
    public ActionResult<LogFile> GetLogFileById([FromRoute] Guid fileID)
    {
        if (logService.GetLogFileByID(fileID) is not { } fileInfo)
            return NotFound("Log file not found.");

        return new LogFile(fileInfo);
    }

    /// <summary>
    /// Read a specific log file using line-based paging.
    /// </summary>
    /// <remarks>
    /// **Log filter DSL** (`logger`, `caller`, `message`, `exception` query parameters):
    ///
    /// - If the value has no **':'** in the string, it is shorthand for <c>c:&lt;entire value&gt;</c> (substring, case-sensitive).
    /// - Otherwise the first character is the **mode**: <c>c</c> contains, <c>=</c> equals, <c>^</c> starts with, <c>$</c> ends with, <c>~</c> fuzzy (always case-insensitive), <c>*</c> regex.
    /// - After the mode and before the first <c>:</c>: optional <c>!</c> (negate) and optional <c>#</c> (case-insensitive for <c>c</c>, <c>=</c>, <c>^</c>, <c>$</c>), each at most once, in either order. <c>#</c> is ignored for <c>~</c> and <c>*</c>.
    /// - **Payload** is everything after the first <c>:</c> only (e.g. <c>c:^:foo</c> contains the substring <c>^:foo</c>).
    /// - **Regex** (<c>*:</c>): raw pattern or <c>/pattern/flags</c>; default case-sensitive; flag <c>i</c> = ignore case.
    /// - **Exception** query param: entry exception text is compared as <c>null</c> coalesced to <c>""</c>. <c>=:</c> matches lines with no exception text; <c>=!:</c> matches lines with non-empty exception text.
    /// - A filter is **inactive** when the query parameter is omitted; empty or whitespace-only values are still valid DSL.
    ///
    /// Plugin authors: same strings as <see cref="LogBaseOptions"/> filter properties.
    /// </remarks>
    /// <param name="fileID">Log file identifier.</param>
    /// <param name="from">Optional start date (inclusive, UTC).</param>
    /// <param name="to">Optional end date (inclusive, UTC).</param>
    /// <param name="offset">Line offset to start from.</param>
    /// <param name="limit">Maximum number of entries to return.</param>
    /// <param name="descending">If <c>true</c>, return newest entries first.</param>
    /// <param name="level">Comma-separated <see cref="LogLevel"/> names to include.</param>
    /// <param name="logger">Optional DSL filter on logger; inactive when omitted. See remarks.</param>
    /// <param name="caller">Optional DSL filter on caller; inactive when omitted. See remarks.</param>
    /// <param name="message">Optional DSL filter on message; inactive when omitted. See remarks.</param>
    /// <param name="exception">Optional DSL filter on exception text; inactive when omitted. See remarks.</param>
    /// <param name="processID">Exact process id.</param>
    /// <param name="threadID">Exact thread id.</param>
    /// <returns>The paged log read result.</returns>
    [HttpGet("File/{fileID}/Read")]
    public ActionResult<LogReadResult> GetLogsByFileId(
        [FromRoute] Guid fileID,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery, Range(0, int.MaxValue)] uint offset = 0,
        [FromQuery, Range(0, 1000)] uint limit = 100,
        [FromQuery] bool descending = false,
        [FromQuery] string? level = null,
        [FromQuery] string? logger = null,
        [FromQuery] string? caller = null,
        [FromQuery] string? message = null,
        [FromQuery] string? exception = null,
        [FromQuery] int? processID = null,
        [FromQuery] int? threadID = null
    )
    {
        if (from.HasValue && to.HasValue && from > to)
        {
            ModelState.AddModelError(nameof(to), "The 'to' query parameter must be after 'from'.");
            ModelState.AddModelError(nameof(from), "The 'from' query parameter must be before 'to'.");
            return ValidationProblem(ModelState);
        }

        if (logService.GetLogFileByID(fileID) is not { } fileInfo)
            return NotFound("Log file not found.");

        if (fileInfo.Format is not LogFileFormat.JsonL)
            return ValidationProblem("Only JSONL logs support offset/limit reads.");

        if (!TryBuildLogReadOptions(from, to, offset, limit, descending, level, logger, caller, message, exception, processID, threadID, out var readOptions, out var dslError))
            return ValidationProblem(dslError);

        return new LogReadResult(logService.ReadLogFile(fileInfo, readOptions));
    }

    /// <summary>
    /// Download a specific log file.
    /// </summary>
    /// <remarks>
    /// **Log filter DSL** (`logger`, `caller`, `message`, `exception` query parameters):
    ///
    /// - If the value has no **':'** in the string, it is shorthand for <c>c:&lt;entire value&gt;</c> (substring, case-sensitive).
    /// - Otherwise the first character is the **mode**: <c>c</c> contains, <c>=</c> equals, <c>^</c> starts with, <c>$</c> ends with, <c>~</c> fuzzy (always case-insensitive), <c>*</c> regex.
    /// - After the mode and before the first <c>:</c>: optional <c>!</c> (negate) and optional <c>#</c> (case-insensitive for <c>c</c>, <c>=</c>, <c>^</c>, <c>$</c>), each at most once, in either order. <c>#</c> is ignored for <c>~</c> and <c>*</c>.
    /// - **Payload** is everything after the first <c>:</c> only (e.g. <c>c:^:foo</c> contains the substring <c>^:foo</c>).
    /// - **Regex** (<c>*:</c>): raw pattern or <c>/pattern/flags</c>; default case-sensitive; flag <c>i</c> = ignore case.
    /// - **Exception** query param: entry exception text is compared as <c>null</c> coalesced to <c>""</c>. <c>=:</c> matches lines with no exception text; <c>=!:</c> matches lines with non-empty exception text.
    /// - A filter is **inactive** when the query parameter is omitted; empty or whitespace-only values are still valid DSL.
    ///
    /// Plugin authors: same strings as <see cref="LogBaseOptions"/> filter properties.
    /// </remarks>
    /// <param name="fileID">Log file identifier.</param>
    /// <param name="from">Optional start date (inclusive, UTC).</param>
    /// <param name="to">Optional end date (inclusive, UTC).</param>
    /// <param name="format">Format to return the log entries as.</param>
    /// <param name="level">Comma-separated <see cref="LogLevel"/> names to include.</param>
    /// <param name="logger">Optional DSL filter on logger; inactive when omitted. See remarks.</param>
    /// <param name="caller">Optional DSL filter on caller; inactive when omitted. See remarks.</param>
    /// <param name="message">Optional DSL filter on message; inactive when omitted. See remarks.</param>
    /// <param name="exception">Optional DSL filter on exception text; inactive when omitted. See remarks.</param>
    /// <param name="processID">Exact process id.</param>
    /// <param name="threadID">Exact thread id.</param>
    /// <returns>The file response.</returns>
    [HttpGet("File/{fileID}/Download")]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    public ActionResult DownloadLogFile(
        [FromRoute] Guid fileID,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] LogSerializeFormat format = LogSerializeFormat.Simple,
        [FromQuery] string? level = null,
        [FromQuery] string? logger = null,
        [FromQuery] string? caller = null,
        [FromQuery] string? message = null,
        [FromQuery] string? exception = null,
        [FromQuery] int? processID = null,
        [FromQuery] int? threadID = null
    )
    {
        if (from.HasValue && to.HasValue && from > to)
        {
            ModelState.AddModelError(nameof(to), "The 'to' query parameter must be after 'from'.");
            ModelState.AddModelError(nameof(from), "The 'from' query parameter must be before 'to'.");
            return ValidationProblem(ModelState);
        }

        if (logService.GetLogFileByID(fileID) is not { } fileInfo)
            return NotFound("Log file not found.");

        try
        {
            if (!TryBuildLogDownloadOptions(from, to, format, level, logger, caller, message, exception, processID, threadID, out var downloadOptions, out var dslError))
                return ValidationProblem(dslError);

            var download = logService.DownloadLogFile(fileInfo, downloadOptions);
            return File(download.Stream, download.ContentType, download.FileName);
        }
        catch (FileNotFoundException)
        {
            return NotFound("Log file not found.");
        }
        catch (InvalidOperationException ex)
        {
            return ValidationProblem(ex.Message);
        }
    }

    /// <summary>
    /// Delete a specific log file.
    /// </summary>
    /// <param name="fileID">Log file identifier.</param>
    /// <returns>An empty success response when the file is deleted.</returns>
    [HttpDelete("File/{fileID}")]
    public ActionResult DeleteLogFile([FromRoute] Guid fileID)
    {
        if (logService.GetLogFileByID(fileID) is not { } fileInfo)
            return NotFound("Log file not found.");

        try
        {
            logService.DeleteLogFile(fileInfo);
            return Ok();
        }
        catch (InvalidOperationException)
        {
            return ValidationProblem("Unable to delete the current log file.", nameof(fileID));
        }
    }

    private static bool TryBuildLogReadOptions(
        DateTime? from,
        DateTime? to,
        uint offset,
        uint limit,
        bool descending,
        string? level,
        string? logger,
        string? caller,
        string? message,
        string? exception,
        int? processID,
        int? threadID,
        out LogReadOptions options,
        [NotNullWhen(false)] out Dictionary<string, IReadOnlyList<string>>? errors
    )
    {
        options = new LogReadOptions
        {
            From = from?.ToUniversalTime(),
            To = to?.ToUniversalTime(),
            Offset = offset,
            Limit = limit,
            Descending = descending,
            Levels = ParseLevelsList(level),
            Logger = logger,
            Caller = caller,
            Message = message,
            Exception = exception,
            ProcessID = processID,
            ThreadID = threadID,
        };
        if (!LogService.TryCompileLogEntryFilter(options, out _, out errors))
            return false;

        return true;
    }

    private static bool TryBuildLogDownloadOptions(
        DateTime? from,
        DateTime? to,
        LogSerializeFormat format,
        string? level,
        string? logger,
        string? caller,
        string? message,
        string? exception,
        int? processID,
        int? threadID,
        out LogDownloadOptions options,
        [NotNullWhen(false)] out Dictionary<string, IReadOnlyList<string>>? errors
    )
    {
        options = new LogDownloadOptions
        {
            From = from?.ToUniversalTime(),
            To = to?.ToUniversalTime(),
            Format = format,
            Levels = ParseLevelsList(level),
            Logger = logger,
            Caller = caller,
            Message = message,
            Exception = exception,
            ProcessID = processID,
            ThreadID = threadID,
        };
        if (!LogService.TryCompileLogEntryFilter(options, out _, out errors))
            return false;

        return true;
    }

    private static IReadOnlyList<LogLevel>? ParseLevelsList(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
            return null;

        var parsed = new List<LogLevel>();
        foreach (var part in level.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse(part, ignoreCase: true, out LogLevel l))
                parsed.Add(l);
        }

        return parsed.Count > 0 ? parsed : null;
    }
}
