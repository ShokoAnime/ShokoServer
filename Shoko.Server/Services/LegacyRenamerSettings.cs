using System;
using System.Linq;
using System.Text.Json.Nodes;
using MessagePack;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Video.Relocation;

namespace Shoko.Server.Services;

/// <summary>
///   Reads the settings a renamer of an older version stored with its own
///   type into the settings type of the provider that replaced it.
/// </summary>
/// <remarks>
///   A packed settings object names its type with the assembly's exact version,
///   so it only reads back through that type while the plugin is of the same
///   version, which a newer build never is. Reading by property name does not
///   depend on the plugin's version.
/// </remarks>
internal static class LegacyRenamerSettings
{
    private static readonly MessagePackSerializerOptions _packedOptions = MessagePackSerializer.DefaultOptions.WithCompression(MessagePackCompression.Lz4BlockArray);

    /// <summary>
    ///   Makes a provider's settings from the settings an older version packed
    ///   with their type, which may no longer exist, by reading them by name.
    /// </summary>
    /// <param name="configurationService">The configuration service.</param>
    /// <param name="provider">The provider the settings are for.</param>
    /// <param name="packed">The packed settings, or <c>null</c> for the defaults.</param>
    /// <returns>The settings, or <c>null</c> when the provider has none.</returns>
    public static IRelocationProviderConfiguration? CarryOverPackedSettings(IConfigurationService configurationService, RelocationProviderInfo provider, byte[]? packed)
        => CarryOverSettings(configurationService, provider, packed is { Length: > 0 } ? MessagePackSerializer.ConvertToJson(packed, _packedOptions) : null);

    /// <summary>
    ///   Makes a provider's settings from the values an older version stored,
    ///   taking every value whose name matches one of the settings and leaving
    ///   the defaults for the rest.
    /// </summary>
    /// <param name="configurationService">The configuration service.</param>
    /// <param name="provider">The provider the settings are for.</param>
    /// <param name="legacyJson">The stored values as a JSON object, or <c>null</c> for the defaults.</param>
    /// <returns>The settings, or <c>null</c> when the provider has none.</returns>
    public static IRelocationProviderConfiguration? CarryOverSettings(IConfigurationService configurationService, RelocationProviderInfo provider, string? legacyJson)
    {
        if (provider.ConfigurationInfo is not { } info)
            return null;

        var defaults = configurationService.New(info);
        if (string.IsNullOrWhiteSpace(legacyJson) || JsonNode.Parse(legacyJson) is not JsonObject legacy)
            return (IRelocationProviderConfiguration)defaults;

        var current = JsonNode.Parse(configurationService.Serialize(defaults))!.AsObject();
        foreach (var (key, value) in legacy)
        {
            var name = current.Select(property => property.Key).FirstOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase));
            if (name is not null)
                current[name] = value?.DeepClone();
        }

        return (IRelocationProviderConfiguration)configurationService.Deserialize(info, current.ToJsonString());
    }
}
