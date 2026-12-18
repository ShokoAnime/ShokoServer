using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Converters;

namespace Shoko.Server.Services.Configuration;

/// <summary>
///   Reads a configuration that is still being edited with Newtonsoft.Json:
///   an empty metadata identifier is one not picked yet, and is read as
///   <c>null</c>. The converter a type declares wins over those in the
///   settings, so it is swapped here, on the contract.
/// </summary>
internal sealed class DraftContractResolver : DefaultContractResolver
{
    /// <summary>
    ///   The shared instance, so the contracts it builds are cached once.
    /// </summary>
    public static readonly DraftContractResolver Instance = new();

    /// <inheritdoc/>
    protected override JsonConverter? ResolveContractConverter(Type objectType)
        => objectType == typeof(MetadataGuid) ? DraftMetadataGuidConverter.Instance : base.ResolveContractConverter(objectType);

    /// <summary>
    ///   Reads an empty metadata identifier as <c>null</c>, and every other
    ///   value as <see cref="MetadataGuidNewtonsoftJsonConverter"/> does.
    /// </summary>
    private sealed class DraftMetadataGuidConverter : MetadataGuidNewtonsoftJsonConverter
    {
        public static readonly DraftMetadataGuidConverter Instance = new();

        /// <inheritdoc/>
        public override MetadataGuid? ReadJson(JsonReader reader, Type objectType, MetadataGuid? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => reader.TokenType is JsonToken.String && string.IsNullOrWhiteSpace((string?)reader.Value)
                ? null
                : base.ReadJson(reader, objectType, existingValue, hasExistingValue, serializer);
    }
}
