using System.ComponentModel.DataAnnotations;

using AbstractLogDestination = Shoko.Abstractions.Logging.Models.LogDestination;

namespace Shoko.Server.API.v3.Models.Logging;

/// <summary>
/// A log destination declared in the logging settings.
/// </summary>
public class CustomLogDestination
{
    /// <summary>
    /// The destination's name: one or two segments of lowercase letters,
    /// digits, <c>_</c> and <c>-</c>, joined by a <c>.</c>, such as
    /// <c>aspnet</c> or <c>myplugin.requests</c>. <c>default</c> is reserved.
    /// </summary>
    [Required]
    [MinLength(1)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The name shown to people.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// What its log holds.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// How many days its files are kept, or <c>null</c> to keep them as long
    /// as the main log's.
    /// </summary>
    [Range(0, int.MaxValue)]
    public int? RetentionDays { get; set; }

    public CustomLogDestination() { }

    public CustomLogDestination(AbstractLogDestination destination)
    {
        Name = destination.Name;
        DisplayName = destination.DisplayName;
        Description = destination.Description;
        RetentionDays = destination.RetentionDays;
    }

    /// <summary>
    /// The destination for the log service.
    /// </summary>
    public AbstractLogDestination ToDestination()
        => new() { Name = Name, DisplayName = DisplayName, Description = Description, RetentionDays = RetentionDays };
}
