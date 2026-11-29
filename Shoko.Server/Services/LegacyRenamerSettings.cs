using System;
using System.Collections.Generic;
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
    ///   with their type, which may no longer exist: through that type while it
    ///   is the provider's own, otherwise by reading them by name.
    /// </summary>
    /// <param name="configurationService">The configuration service.</param>
    /// <param name="provider">The provider the settings are for.</param>
    /// <param name="packed">The packed settings, or <c>null</c> for the defaults.</param>
    /// <param name="dropped">Receives the name and JSON value of each stored setting the provider has no setting for.</param>
    /// <returns>The settings, or <c>null</c> when the provider has none.</returns>
    public static IRelocationProviderConfiguration? CarryOverPackedSettings(
        IConfigurationService configurationService,
        RelocationProviderInfo provider,
        byte[]? packed,
        ICollection<KeyValuePair<string, string>>? dropped = null
    )
    {
        if (provider.ConfigurationInfo is not { } info)
            return null;

        if (packed is not { Length: > 0 })
            return CarryOverSettings(configurationService, provider, null);

        if (ReadByType(packed) is { } typed && typed.GetType() == info.Type)
            return typed;

        return CarryOverSettings(configurationService, provider, MessagePackSerializer.ConvertToJson(packed, _packedOptions), dropped);
    }

    private static IRelocationProviderConfiguration? ReadByType(byte[] packed)
    {
        try
        {
            return MessagePackSerializer.Typeless.Deserialize(packed) as IRelocationProviderConfiguration;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    ///   Makes a provider's settings from the values an older version stored,
    ///   taking every value whose name matches one of the settings and leaving
    ///   the defaults for the rest.
    /// </summary>
    /// <param name="configurationService">The configuration service.</param>
    /// <param name="provider">The provider the settings are for.</param>
    /// <param name="legacyJson">The stored values as a JSON object, or <c>null</c> for the defaults.</param>
    /// <param name="dropped">Receives the name and JSON value of each stored setting the provider has no setting for.</param>
    /// <returns>The settings, or <c>null</c> when the provider has none.</returns>
    /// <exception cref="FormatException">The stored values are neither empty nor a JSON object, so none could be read by name.</exception>
    public static IRelocationProviderConfiguration? CarryOverSettings(
        IConfigurationService configurationService,
        RelocationProviderInfo provider,
        string? legacyJson,
        ICollection<KeyValuePair<string, string>>? dropped = null
    )
    {
        if (provider.ConfigurationInfo is not { } info)
            return null;

        var defaults = configurationService.New(info);
        var node = string.IsNullOrWhiteSpace(legacyJson) ? null : JsonNode.Parse(legacyJson);
        if (node is null)
            return (IRelocationProviderConfiguration)defaults;
        if (node is not JsonObject legacy)
            throw new FormatException($"The stored settings are a JSON {node.GetValueKind()}, not an object, so they cannot be read by name.");

        var current = JsonNode.Parse(configurationService.Serialize(defaults))!.AsObject();
        foreach (var (key, value) in legacy)
        {
            var name = current.Select(property => property.Key).FirstOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase));
            if (name is not null)
                current[name] = value?.DeepClone();
            else if (key is not "$type")
                dropped?.Add(new(key, value?.ToJsonString() ?? "null"));
        }

        return (IRelocationProviderConfiguration)configurationService.Deserialize(info, current.ToJsonString());
    }
}
