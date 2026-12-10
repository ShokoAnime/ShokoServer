using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.Config.Enums;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Logging.Models;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;

namespace Shoko.Server.Settings;

/// <summary>
/// A custom log level rule from the logging settings. It changes the fields it sets of a core or
/// plugin default for the same pattern; one that is not enabled turns that default off.
/// </summary>
public class LogLevelRuleConfiguration : IEquatable<LogLevelRuleConfiguration>
{
    /// <inheritdoc/>
    [Visibility(DisplayVisibility.Hidden), Key]
    [DefaultValue("New Log Level Rule")]
    public string Key
    {
        get => !string.IsNullOrWhiteSpace(LoggerNamePattern)
            ? LoggerNamePattern
            : "New Log Level Rule";
    }

    /// <summary>
    /// Logger name pattern targeted by this rule.
    /// </summary>
    [Display(Name = "Pattern")]
    [Visibility(Size = DisplayElementSize.Full)]
    [DefaultValue("")]
    [Required]
    [MinLength(1)]
    public string LoggerNamePattern { get; set; } = string.Empty;

    /// <summary>
    /// Whether the rule applies. One that does not turns off the earlier
    /// rules for its pattern.
    /// </summary>
    [Display(Name = "Enabled")]
    [DefaultValue(true)]
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Optional lowest level written for the matching loggers, below the
    /// levels the log file, the console and the live log are set to,
    /// <see cref="LogLevel.None"/> for none, or <c>null</c> to keep the
    /// earlier rule's. Must be above <see cref="MaxLevel"/> when both are set.
    /// </summary>
    [Display(Name = "Min Level")]
    [DefaultValue(null)]
    public LogLevel? MinLevel { get; set; }

    /// <summary>
    /// Optional highest level dropped for the matching loggers,
    /// <see cref="LogLevel.None"/> to drop nothing, or <c>null</c> to keep
    /// the earlier rule's.
    /// </summary>
    [Display(Name = "Max Level")]
    [DefaultValue(LogLevel.Information)]
    public LogLevel? MaxLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Optional log destination the kept messages are written to,
    /// <c>default</c> for the main log, or <c>null</c> to keep the earlier
    /// rule's.
    /// </summary>
    [Display(Name = "Destination")]
    [DefaultValue(null)]
    public string? Destination { get; set; }

    [ConfigurationAction(ConfigurationActionType.Validate)]
    public static ConfigurationActionResult Validate(LogLevelRuleConfiguration config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (string.IsNullOrWhiteSpace(config.LoggerNamePattern))
            errors.Add(nameof(LoggerNamePattern), [$"{nameof(LoggerNamePattern)} cannot be empty."]);
        if (config is { MinLevel: { } min and not LogLevel.None, MaxLevel: { } max and not LogLevel.None } && min <= max)
            errors.Add(nameof(MinLevel), [$"{nameof(MinLevel)} must be above {nameof(MaxLevel)}."]);
        if (config.Destination is { } destination && destination is not LogDestination.Default && !LogDestination.IsValidName(destination))
            errors.Add(nameof(Destination), [$"\"{destination}\" is not a valid log destination name."]);
        return new() { ValidationErrors = errors };
    }

    /// <summary>
    /// Converts the rule to its abstraction.
    /// </summary>
    /// <returns>The rule.</returns>
    public LogLevelRule ToRule()
        => new()
        {
            LoggerNamePattern = LoggerNamePattern,
            MinLevel = MinLevel,
            MaxLevel = MaxLevel,
            Destination = Destination,
            IsEnabled = IsEnabled,
        };

    /// <summary>
    /// Converts a rule to its configuration.
    /// </summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The configuration.</returns>
    public static LogLevelRuleConfiguration FromRule(LogLevelRule rule)
        => new()
        {
            LoggerNamePattern = rule.LoggerNamePattern,
            MinLevel = rule.MinLevel,
            MaxLevel = rule.MaxLevel,
            Destination = rule.Destination,
            IsEnabled = rule.IsEnabled,
        };

    public override int GetHashCode()
        => HashCode.Combine(LoggerNamePattern, MinLevel, MaxLevel, Destination, IsEnabled);

    public override bool Equals(object? obj)
        => obj is LogLevelRuleConfiguration other && Equals(other);

    public bool Equals(LogLevelRuleConfiguration? other)
        => other is not null &&
            LoggerNamePattern == other.LoggerNamePattern &&
            MinLevel == other.MinLevel &&
            MaxLevel == other.MaxLevel &&
            Destination == other.Destination &&
            IsEnabled == other.IsEnabled;
}
