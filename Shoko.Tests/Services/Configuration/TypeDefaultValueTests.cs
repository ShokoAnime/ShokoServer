using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json.Linq;
using Shoko.Abstractions.Config;
using Xunit;

namespace Shoko.Tests.Services.Configuration;

/// <summary>
///   Coverage for a <see cref="DefaultValueAttribute"/> on a type, which the
///   schema uses for a member of it, and for the items and values of a list or
///   dictionary of it, wherever the member gives none.
/// </summary>
[Collection(ConfigurationSchemaCollection.Name)]
public class TypeDefaultValueTests
{
    [Fact]
    public void Schema_UsesTheTypesDefault_OnlyWhereTheMemberGivesNone()
    {
        var properties = JObject.Parse(TestSchemaGenerator.Create().GetSchemaForType(typeof(DefaultedConfiguration)).Schema.ToJson())["properties"]!;

        Assert.Equal("5.6", properties["Unset"]!["default"]!.Value<string>());
        Assert.Equal("7.8", properties["Declared"]!["default"]!.Value<string>());
        Assert.Equal("1.1", properties["Initialised"]!["default"]!.Value<string>());
        Assert.Equal("5.6", properties["Items"]!["items"]!["default"]!.Value<string>());
        Assert.Equal("5.6", properties["Values"]!["additionalProperties"]!["default"]!.Value<string>());
    }

    public class DefaultedConfiguration : INewtonsoftJsonConfiguration
    {
        public DefaultedVersion? Unset { get; set; }

        [DefaultValue("7.8")]
        public DefaultedVersion? Declared { get; set; }

        public DefaultedVersion? Initialised { get; set; } = new(1, 1);

        public List<DefaultedVersion> Items { get; set; } = [];

        public Dictionary<string, DefaultedVersion> Values { get; set; } = [];
    }

    /// <summary>A version parsable from <c>major.minor</c>, declaring its own default.</summary>
    [DefaultValue("5.6")]
    public readonly record struct DefaultedVersion(int Major, int Minor) : IParsable<DefaultedVersion>
    {
        public static DefaultedVersion Parse(string s, IFormatProvider? provider)
            => TryParse(s, provider, out var result) ? result : throw new FormatException(s);

        public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out DefaultedVersion result)
        {
            result = default;
            var parts = s?.Split('.');
            if (parts is not { Length: 2 } || !int.TryParse(parts[0], provider, out var major) || !int.TryParse(parts[1], provider, out var minor))
                return false;

            result = new(major, minor);
            return true;
        }

        public override string ToString()
            => $"{Major}.{Minor}";
    }
}
