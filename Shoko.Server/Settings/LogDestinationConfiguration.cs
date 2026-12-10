using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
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
/// A log destination declared in the logging settings, giving it a name for people and its own
/// retention. It replaces a plugin's declaration of the same name.
/// </summary>
public class LogDestinationConfiguration : IEquatable<LogDestinationConfiguration>
{
    /// <inheritdoc/>
    [Visibility(DisplayVisibility.Hidden), Key]
    [DefaultValue("New Log Destination")]
    public string Key
    {
        get => !string.IsNullOrWhiteSpace(Name)
            ? Name
            : "New Log Destination";
    }

    /// <summary>
    /// The destination's name.
    /// </summary>
    [Display(Name = "Name")]
    [DefaultValue("")]
    [Required]
    [MinLength(1)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The name shown to people.
    /// </summary>
    [Display(Name = "Display Name")]
    [DefaultValue(null)]
    public string? DisplayName { get; set; }

    /// <summary>
    /// What its log holds.
    /// </summary>
    [Display(Name = "Description")]
    [Visibility(Size = DisplayElementSize.Full)]
    [DefaultValue(null)]
    public string? Description { get; set; }

    /// <summary>
    /// How many days its files are kept, or <c>null</c> to keep them as long as the main log's.
    /// </summary>
    [Display(Name = "Keep period (days)")]
    [DefaultValue(null)]
    [Range(0, int.MaxValue)]
    public int? RetentionDays { get; set; }

    [ConfigurationAction(ConfigurationActionType.Validate)]
    public static ConfigurationActionResult Validate(LogDestinationConfiguration config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (!LogDestination.IsValidName(config.Name))
            errors.Add(nameof(Name), [$"\"{config.Name}\" is not a valid log destination name."]);
        if (config.RetentionDays is < 0)
            errors.Add(nameof(RetentionDays), [$"{nameof(RetentionDays)} cannot be negative."]);
        return new() { ValidationErrors = errors };
    }

    /// <summary>
    /// Converts the declaration to its abstraction.
    /// </summary>
    /// <returns>The destination.</returns>
    public LogDestination ToDestination()
        => new()
        {
            Name = Name,
            DisplayName = DisplayName,
            Description = Description,
            RetentionDays = RetentionDays,
        };

    /// <summary>
    /// Converts a destination to its configuration.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <returns>The configuration.</returns>
    public static LogDestinationConfiguration FromDestination(LogDestination destination)
        => new()
        {
            Name = destination.Name,
            DisplayName = destination.DisplayName,
            Description = destination.Description,
            RetentionDays = destination.RetentionDays,
        };

    public override int GetHashCode()
        => HashCode.Combine(Name, DisplayName, Description, RetentionDays);

    public override bool Equals(object? obj)
        => obj is LogDestinationConfiguration other && Equals(other);

    public bool Equals(LogDestinationConfiguration? other)
        => other is not null &&
            Name == other.Name &&
            DisplayName == other.DisplayName &&
            Description == other.Description &&
            RetentionDays == other.RetentionDays;
}
