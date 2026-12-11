using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.Web.OpenApi;
using Shoko.Server.API.Swagger;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.API.Swagger;

/// <summary>
///   The API documents plugins write themselves: their names, and how they are listed.
/// </summary>
public class PluginApiDocumentsTests
{
    [Theory]
    [InlineData("schema", "schema")]
    [InlineData("Surface.Alpha", "surface.alpha")]
    [InlineData("v1.my-api_2", "v1.my-api_2")]
    [InlineData("v", "v")]
    [InlineData("v1a", "v1a")]
    public void Name_Valid_IsLowerCased(string name, string expected)
    {
        Assert.True(ApiDocumentNames.TryNormalize(name, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1")]
    [InlineData("V12")]
    [InlineData("schema.v1")]
    [InlineData("surface.V2")]
    [InlineData(".schema")]
    [InlineData("schema.")]
    [InlineData("a..b")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("schéma")]
    [InlineData("Kelvin")]
    public void Name_Invalid_IsRefused(string name)
        => Assert.False(ApiDocumentNames.TryNormalize(name, out _));

    [Fact]
    public void Name_TooLong_IsRefused()
    {
        Assert.True(ApiDocumentNames.TryNormalize(new string('a', 64), out _));
        Assert.False(ApiDocumentNames.TryNormalize(new string('a', 65), out _));
        Assert.True(ApiDocumentNames.TryNormalize($"{new string('a', 64)}.{new string('b', 63)}", out _));
        Assert.False(ApiDocumentNames.TryNormalize($"{new string('a', 64)}.{new string('b', 64)}", out _));
    }

    [Fact]
    public void AddApiDocument_InvalidName_Throws()
        => Assert.Throws<ArgumentException>(() => new ServiceCollection().AddApiDocument<PluginTestDoubles.TestPlugin, Writer>("v2", "Schema"));

    [Fact]
    public void Prefix_IsTheNamespace_ElseTheLowerCasedPluginTypeNamespaceUnderPlugin()
    {
        Assert.Equal("my-plugin.v1", PluginDocumentNames.GetName(PluginTestDoubles.PickedPluginInfo(Guid.NewGuid(), "My Plugin", "my-plugin"), "v1"));
        Assert.Equal("plugin.shoko.tests.infrastructure.v1", PluginDocumentNames.GetName(PluginTestDoubles.PickedPluginInfo(Guid.NewGuid(), "My Plugin", null), "v1"));
    }

    [Theory]
    [InlineData("SomePlugin-v1", "my-plugin.v1")]
    [InlineData("someplugin-V2.1", "my-plugin.v2.1")]
    public void LegacyName_OfAPluginsVersionedDocument_IsRenamed(string legacyName, string expected)
    {
        var pluginInfo = PluginTestDoubles.PickedPluginInfo(Guid.NewGuid(), "My Plugin", "my-plugin");

        Assert.True(PluginDocumentNames.TryGetLegacyName([pluginInfo], legacyName, out var newName));
        Assert.Equal(expected, newName);
    }

    [Theory]
    [InlineData("OtherPlugin-v1")]
    [InlineData("SomePlugin-schema")]
    [InlineData("SomePlugin")]
    [InlineData("v3")]
    public void LegacyName_OfAnythingElse_IsNotRenamed(string documentName)
        => Assert.False(PluginDocumentNames.TryGetLegacyName([PluginTestDoubles.PickedPluginInfo(Guid.NewGuid(), "My Plugin", "my-plugin")], documentName, out _));

    [Fact]
    public void List_GivesWrittenDocumentsThenValidSourceDocuments()
    {
        var pluginInfo = PluginTestDoubles.PickedPluginInfo(Guid.NewGuid(), "My Plugin", "my-plugin");
        var source = new Source([new("Alpha", "Alpha"), new("v1", "Version"), new("schema", "Again"), new("beta", "Beta")]);
        var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        var registrations = new List<(ApiDocumentRegistration, LocalPluginInfo)>
        {
            (new(typeof(PluginTestDoubles.TestPlugin), null, typeof(Source)), pluginInfo),
            (new(typeof(PluginTestDoubles.TestPlugin), new("schema", "Schema"), typeof(Writer)), pluginInfo),
        };
        var documents = new PluginApiDocuments(() => registrations, services, NullLogger<PluginApiDocuments>.Instance);

        var listed = documents.List().ToList();

        Assert.Equal(["my-plugin.schema", "my-plugin.alpha", "my-plugin.beta"], listed.Select(document => document.Name));
        Assert.Equal(["My Plugin Schema", "My Plugin Alpha", "My Plugin Beta"], listed.Select(document => document.Label));
        Assert.Equal([null, "Alpha", "beta"], listed.Select(document => document.SourceName));
    }

    [Theory]
    [InlineData("/swagger/my-plugin.schema/swagger.json", "application/json; charset=utf-8", JsonDocumentText)]
    [InlineData("/swagger/my-plugin.schema/swagger.yaml", "text/yaml; charset=utf-8", "openapi: 3.0.4\npaths:\n  /items:\n    get:\n      tags:\n        - 'true'")]
    [InlineData("/swagger/my-plugin.schema/swagger.YML", "text/yaml; charset=utf-8", "openapi: 3.0.4\npaths:\n  /items:\n    get:\n      tags:\n        - 'true'")]
    public async Task Serve_GivesTheJsonAsWritten_OrConvertedToYaml(string path, string contentType, string expected)
    {
        var pluginInfo = PluginTestDoubles.PickedPluginInfo(Guid.NewGuid(), "My Plugin", "my-plugin");
        var services = new ServiceCollection().AddTransient<JsonWriter>().BuildServiceProvider();
        var registrations = new List<(ApiDocumentRegistration, LocalPluginInfo)>
        {
            (new(typeof(PluginTestDoubles.TestPlugin), new("schema", "Schema"), typeof(JsonWriter)), pluginInfo),
        };
        var documents = new PluginApiDocuments(() => registrations, services, NullLogger<PluginApiDocuments>.Instance);
        var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Response.Body = body;

        Assert.True(await documents.TryServeAsync(context, "swagger"));
        Assert.Equal(contentType, context.Response.ContentType);
        Assert.Equal(expected, Encoding.UTF8.GetString(body.ToArray()).ReplaceLineEndings("\n"));
    }

    private const string JsonDocumentText = """{"openapi":"3.0.4","paths":{"/items":{"get":{"tags":["true"]}}}}""";

    private sealed class JsonWriter : IApiDocumentWriter
    {
        public Task WriteAsync(Stream output, CancellationToken cancellationToken)
            => output.WriteAsync(Encoding.UTF8.GetBytes(JsonDocumentText), cancellationToken).AsTask();
    }

    private sealed class Writer : IApiDocumentWriter
    {
        public Task WriteAsync(Stream output, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Source(IReadOnlyList<ApiDocumentInfo> documents) : IApiDocumentSource
    {
        public IReadOnlyList<ApiDocumentInfo> GetDocuments() => documents;

        public Task WriteAsync(string name, Stream output, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
