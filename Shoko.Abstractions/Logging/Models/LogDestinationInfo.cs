using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Abstractions.Logging.Models;

/// <summary>
///   A log destination the server knows of: declared, named by a rule in
///   effect, or with files left in its folder.
/// </summary>
public sealed class LogDestinationInfo
{
    /// <summary>
    ///   The destination's name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    ///   Its declaration, or <c>null</c> when nobody declared it.
    /// </summary>
    public LogDestination? Declaration { get; init; }

    /// <summary>
    ///   Who declared it, or <c>null</c> when nobody did.
    /// </summary>
    public LogLevelRuleSource? DeclaredBy { get; init; }

    /// <summary>
    ///   The plugin that declared it, when <see cref="DeclaredBy"/> is
    ///   <see cref="LogLevelRuleSource.Plugin"/>.
    /// </summary>
    public LocalPluginInfo? Plugin { get; init; }

    /// <summary>
    ///   Whether a rule in effect sends messages to it.
    /// </summary>
    public required bool IsUsed { get; init; }

    /// <summary>
    ///   The full path of the folder its files are written to.
    /// </summary>
    public required string FolderPath { get; init; }
}
