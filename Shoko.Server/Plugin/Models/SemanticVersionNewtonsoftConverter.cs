using System;
using Newtonsoft.Json;

namespace Shoko.Server.Plugin.Models;

/// <summary>
///   Newtonsoft.Json converter that delegates to
///   <see cref="SemanticVersionConverter"/>.
/// </summary>
public class SemanticVersionNewtonsoftConverter : JsonConverter<Version>
{
    public override Version? ReadJson(JsonReader reader, Type objectType, Version? existingValue, bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.Null)
            return null;

        if (reader.TokenType == JsonToken.String && reader.Value is string raw && !string.IsNullOrWhiteSpace(raw))
        {
            if (SemanticVersionConverter.TryParseVersion(raw, out var result))
                return result;
        }

        throw new Newtonsoft.Json.JsonException("Invalid version format.");
    }

    public override void WriteJson(JsonWriter writer, Version? value, Newtonsoft.Json.JsonSerializer serializer)
    {
        if (value is null)
            writer.WriteNull();
        else
            writer.WriteValue(SemanticVersionConverter.FormatVersion(value));
    }
}
