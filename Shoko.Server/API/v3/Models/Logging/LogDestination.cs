using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using Shoko.Abstractions.Logging.Models;
using Shoko.Server.API.v3.Models.Plugin;

namespace Shoko.Server.API.v3.Models.Logging;

/// <summary>
/// A log destination the server knows of.
/// </summary>
public class LogDestination
{
    /// <summary>
    /// The destination's name.
    /// </summary>
    [Required]
    public string Name { get; }

    /// <summary>
    /// The name shown to people, the destination's name when nobody gave one.
    /// </summary>
    [Required]
    public string DisplayName { get; }

    /// <summary>
    /// What its log holds.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? Description { get; }

    /// <summary>
    /// How many days its files are kept, or <c>null</c> to keep them as long
    /// as the main log's.
    /// </summary>
    public int? RetentionDays { get; }

    /// <summary>
    /// Who declared it: <c>Plugin</c> or <c>Custom</c>, or <c>null</c> when
    /// nobody did.
    /// </summary>
    public LogLevelRuleSource? DeclaredBy { get; }

    /// <summary>
    /// The plugin that declared it.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public PluginInfo? Plugin { get; }

    /// <summary>
    /// Whether a rule in effect sends messages to it.
    /// </summary>
    [Required]
    public bool IsUsed { get; }

    public LogDestination(LogDestinationInfo info)
    {
        Name = info.Name;
        DisplayName = info.Declaration?.DisplayName ?? info.Name;
        Description = info.Declaration?.Description;
        RetentionDays = info.Declaration?.RetentionDays;
        DeclaredBy = info.DeclaredBy;
        Plugin = info.Plugin is { } plugin ? new(plugin) : null;
        IsUsed = info.IsUsed;
    }
}
