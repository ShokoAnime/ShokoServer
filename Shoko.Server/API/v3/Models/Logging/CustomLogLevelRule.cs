using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

using AbstractLogLevelRule = Shoko.Abstractions.Logging.Models.LogLevelRule;

namespace Shoko.Server.API.v3.Models.Logging;

/// <summary>
/// A custom log level rule of the logging settings.
/// </summary>
public class CustomLogLevelRule
{
    /// <summary>
    /// The pattern of the logger names the rule applies to, such as
    /// <c>ModelContextProtocol.*</c>. A rule for the same pattern, compared
    /// ignoring case, is replaced.
    /// </summary>
    [Required]
    [MinLength(1)]
    public string LoggerNamePattern { get; set; } = string.Empty;

    /// <summary>
    /// The lowest level written for the matching loggers, below the levels the
    /// log file, the console and the live log are set to, <c>None</c> for
    /// none, or <c>null</c> to keep the earlier rule's. Must be above
    /// <see cref="MaxLevel"/> when both are set.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public LogLevel? MinLevel { get; set; }

    /// <summary>
    /// The highest level dropped for the matching loggers, <c>None</c> to drop
    /// nothing, or <c>null</c> to keep the earlier rule's.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public LogLevel? MaxLevel { get; set; }

    /// <summary>
    /// The log destination the kept messages are written to, <c>default</c> for
    /// the main log, or <c>null</c> to keep the earlier rule's.
    /// </summary>
    public string? Destination { get; set; }

    /// <summary>
    /// Whether the rule applies. One that does not turns off the earlier rules
    /// for its pattern.
    /// </summary>
    [DefaultValue(true)]
    public bool IsEnabled { get; set; } = true;

    public CustomLogLevelRule() { }

    public CustomLogLevelRule(AbstractLogLevelRule rule)
    {
        LoggerNamePattern = rule.LoggerNamePattern;
        MinLevel = rule.MinLevel;
        MaxLevel = rule.MaxLevel;
        Destination = rule.Destination;
        IsEnabled = rule.IsEnabled;
    }

    /// <summary>
    /// The rule for the log service.
    /// </summary>
    public AbstractLogLevelRule ToRule()
        => new() { LoggerNamePattern = LoggerNamePattern, MinLevel = MinLevel, MaxLevel = MaxLevel, Destination = Destination, IsEnabled = IsEnabled };
}
