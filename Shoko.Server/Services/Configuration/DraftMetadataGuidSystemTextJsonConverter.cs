using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Converters;

namespace Shoko.Server.Services.Configuration;

/// <summary>
///   Reads a configuration that is still being edited with System.Text.Json:
///   an empty metadata identifier is one not picked yet, and is read as
///   <c>null</c>. Every other value, and every key, is read and written as
///   <see cref="MetadataGuidJsonConverter"/> does.
/// </summary>
internal sealed class DraftMetadataGuidSystemTextJsonConverter : JsonConverter<MetadataGuid>
{
    private static readonly MetadataGuidJsonConverter _inner = new();

    /// <inheritdoc/>
    public override bool HandleNull
        => false;

    /// <inheritdoc/>
    public override MetadataGuid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType is JsonTokenType.String && string.IsNullOrWhiteSpace(reader.GetString())
            ? null
            : _inner.Read(ref reader, typeToConvert, options);

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, MetadataGuid value, JsonSerializerOptions options)
        => _inner.Write(writer, value, options);

    /// <inheritdoc/>
    public override MetadataGuid ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => _inner.ReadAsPropertyName(ref reader, typeToConvert, options);

    /// <inheritdoc/>
    public override void WriteAsPropertyName(Utf8JsonWriter writer, MetadataGuid value, JsonSerializerOptions options)
        => _inner.WriteAsPropertyName(writer, value, options);
}
