using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Server.API.Swagger;

/// <summary>
/// The names of a plugin's Swagger documents.
/// </summary>
internal static partial class PluginDocumentNames
{
    /// <summary>
    /// The prefix of every document name of a plugin: its reserved namespace,
    /// or else <c>plugin.</c> followed by its <see cref="Shoko.Abstractions.Plugin.IPlugin"/>
    /// type's whole C# namespace in lower case. <c>plugin</c> is a reserved
    /// namespace, so a prefix made up never clashes with a claimed one.
    /// </summary>
    /// <param name="pluginInfo">The plugin.</param>
    /// <returns>The prefix, without the dot that follows it.</returns>
    public static string GetPrefix(LocalPluginInfo pluginInfo)
        => pluginInfo.Namespace ?? $"plugin.{(pluginInfo.PluginType?.Namespace ?? pluginInfo.PluginType?.Assembly.GetName().Name ?? pluginInfo.Name).ToLowerInvariant()}";

    /// <summary>
    /// The name of a plugin's document.
    /// </summary>
    /// <param name="pluginInfo">The plugin.</param>
    /// <param name="name">The document's name under the plugin, such as <c>v1</c>.</param>
    /// <returns>The document name, <c>&lt;prefix&gt;.&lt;name&gt;</c>.</returns>
    public static string GetName(LocalPluginInfo pluginInfo, string name)
        => $"{GetPrefix(pluginInfo)}.{name}";

    /// <summary>
    /// Finds the name now of a plugin's versioned document asked for by its
    /// old name, <c>{DllName}-v{version}</c>.
    /// </summary>
    /// <remarks>
    /// Kept for links made before the rename. Remove at the next major version.
    /// </remarks>
    /// <param name="plugins">The plugins whose documents may be asked for.</param>
    /// <param name="documentName">The document name asked for.</param>
    /// <param name="newName">The document's name now, <c>{prefix}.v{version}</c>.</param>
    /// <returns><c>true</c> when the name is the old name of a plugin's versioned document.</returns>
    public static bool TryGetLegacyName(IEnumerable<LocalPluginInfo> plugins, string documentName, [NotNullWhen(true)] out string? newName)
    {
        newName = null;
        if (LegacyNameRegex().Match(documentName) is not { Success: true } match)
            return false;

        var dllName = match.Groups["dll"].Value;
        if (plugins.FirstOrDefault(plugin => plugin.DLLs.Count > 0 && dllName.Equals(Path.GetFileNameWithoutExtension(plugin.DLLs[0]), StringComparison.OrdinalIgnoreCase)) is not { } pluginInfo)
            return false;

        newName = GetName(pluginInfo, match.Groups["version"].Value.ToLowerInvariant());
        return true;
    }

    [GeneratedRegex(@"^(?<dll>.+)-(?<version>[vV]\d+(?:\.\d+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyNameRegex();
}
