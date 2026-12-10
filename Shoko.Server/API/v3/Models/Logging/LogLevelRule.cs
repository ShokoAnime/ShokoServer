using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.Logging.Models;
using Shoko.Server.API.v3.Models.Plugin;

namespace Shoko.Server.API.v3.Models.Logging;

/// <summary>
/// A log level rule in effect, with where it comes from.
/// </summary>
public class LogLevelRule
{
    /// <summary>
    /// The pattern of the logger names the rule applies to.
    /// </summary>
    [Required]
    public string LoggerNamePattern { get; }

    /// <summary>
    /// The lowest level written for the matching loggers, below the levels the
    /// log file, the console and the live log are set to.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public LogLevel? MinLevel { get; }

    /// <summary>
    /// The highest level dropped for the matching loggers.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public LogLevel? MaxLevel { get; }

    /// <summary>
    /// The log destination the kept messages are written to, <c>default</c>
    /// for the main log, or <c>null</c> when the rule is not enabled.
    /// </summary>
    public string? Destination { get; }

    /// <summary>
    /// Whether the rule applies. One that does not turns off the earlier rules
    /// for its pattern.
    /// </summary>
    [Required]
    public bool IsEnabled { get; }

    /// <summary>
    /// The rule as its source declared it, when it kept fields of the rule it
    /// replaced: the fields it left out are <c>null</c>.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public CustomLogLevelRule? Declared { get; }

    /// <summary>
    /// Where the rule comes from: <c>Core</c>, <c>Plugin</c> or <c>Custom</c>.
    /// </summary>
    [Required]
    public LogLevelRuleSource Source { get; }

    /// <summary>
    /// The plugin that registered the rule.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public PluginInfo? Plugin { get; }

    /// <summary>
    /// The rule in effect before it, with the one before that in turn, when
    /// it replaced one for the same pattern. Removing a custom rule brings
    /// this one back.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public LogLevelRule? Replaces { get; }

    public LogLevelRule(LogLevelRuleInfo info)
    {
        LoggerNamePattern = info.Rule.LoggerNamePattern;
        MinLevel = info.Rule.MinLevel;
        MaxLevel = info.Rule.MaxLevel;
        Destination = info.Rule.Destination;
        IsEnabled = info.Rule.IsEnabled;
        Declared = info.DeclaredRule is { } declared ? new(declared) : null;
        Source = info.Source;
        Plugin = info.Plugin is { } plugin ? new(plugin) : null;
        Replaces = info.Replaces is { } replaced ? new(replaced) : null;
    }
}
