using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Server.API.Swagger;

/// <summary>
/// The names of a plugin's Swagger documents.
/// </summary>
internal static class PluginDocumentNames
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
}
