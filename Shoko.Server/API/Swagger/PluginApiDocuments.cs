using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.Web.OpenApi;
using Shoko.Server.Plugin;

namespace Shoko.Server.API.Swagger;

/// <summary>
/// Lists and serves the API documents plugins write themselves, registered
/// through <see cref="ApiDocumentExtensions"/>, as they are: they never go
/// through the Swagger generator or its filters.
/// </summary>
/// <param name="getRegistrations">Reads the registrations of the active plugins, in load order.</param>
/// <param name="services">The application's services, to read the document sources with.</param>
/// <param name="logger">The logger.</param>
internal sealed partial class PluginApiDocuments(
    Func<IReadOnlyList<(ApiDocumentRegistration Registration, LocalPluginInfo PluginInfo)>> getRegistrations,
    IServiceProvider services,
    ILogger<PluginApiDocuments> logger
)
{
    /// <summary>
    /// Creates the documents of the plugins the plugin manager holds.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <returns>The documents.</returns>
    public static PluginApiDocuments Create(IServiceProvider services)
        => new(
            () => services.GetRequiredService<IPluginManager>() is PluginManager manager ? manager.GetPluginApiDocuments() : [],
            services,
            services.GetRequiredService<ILogger<PluginApiDocuments>>()
        );

    /// <summary>
    /// A document a plugin writes itself.
    /// </summary>
    /// <param name="Name">The document name, <c>&lt;plugin prefix&gt;.&lt;name&gt;</c>.</param>
    /// <param name="Label">The name shown in the Swagger UI, the plugin's name and the document's title.</param>
    /// <param name="ImplementationType">The writer or source type.</param>
    /// <param name="SourceName">The name the source gave the document, or <c>null</c> for a writer's document.</param>
    internal sealed record Document(string Name, string Label, Type ImplementationType, string? SourceName);

    /// <summary>
    /// Lists the documents of the active plugins, in load order, each plugin's
    /// registered documents first, then those of its sources as they are now.
    /// A source's document with an invalid name, or a name taken already, is
    /// left out with a warning.
    /// </summary>
    /// <returns>The documents.</returns>
    public IEnumerable<Document> List()
    {
        var registrations = getRegistrations();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in registrations.GroupBy(registration => registration.PluginInfo.ID))
        {
            foreach (var (registration, pluginInfo) in group.Where(registration => registration.Registration.Document is not null))
            {
                var name = PluginDocumentNames.GetName(pluginInfo, registration.Document!.Name);
                if (taken.Add(name))
                    yield return new(name, GetLabel(pluginInfo, registration.Document.Title), registration.ImplementationType, null);
            }

            foreach (var (registration, pluginInfo) in group.Where(registration => registration.Registration.Document is null))
            {
                foreach (var document in GetSourceDocuments(registration.ImplementationType, pluginInfo))
                {
                    if (document is null)
                        continue;

                    if (!ApiDocumentNames.TryNormalize(document.Name, out var normalized))
                    {
                        logger.LogWarning("Leaving out the API document {Name} of {PluginName}: the name is not valid.", document.Name, pluginInfo.Name);
                        continue;
                    }

                    var name = PluginDocumentNames.GetName(pluginInfo, normalized);
                    if (!taken.Add(name))
                    {
                        logger.LogWarning("Leaving out the API document {Name} of {PluginName}: the name is taken.", document.Name, pluginInfo.Name);
                        continue;
                    }

                    yield return new(name, GetLabel(pluginInfo, document.Title), registration.ImplementationType, document.Name);
                }
            }
        }
    }

    /// <summary>
    /// Serves a document a plugin writes itself, when the request asks for one
    /// at <c>/{prefix}/{document name}/swagger.json</c>, as written, or at
    /// <c>swagger.yaml</c> or <c>swagger.yml</c>, converted to YAML.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="swaggerPrefix">The path the Swagger documents are served under.</param>
    /// <returns><c>true</c> when the request was answered.</returns>
    public async Task<bool> TryServeAsync(HttpContext context, string swaggerPrefix)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return false;
        if (!context.Request.Path.StartsWithSegments($"/{swaggerPrefix}", StringComparison.OrdinalIgnoreCase, out var rest) || rest.Value is not { } path)
            return false;
        if (FileNameRegex().Match(path) is not { Success: true } match)
            return false;

        var asYaml = !match.Groups["extension"].Value.Equals("json", StringComparison.OrdinalIgnoreCase);
        var name = match.Groups["name"].Value;
        if (List().FirstOrDefault(document => document.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } document)
            return false;

        context.Response.ContentType = asYaml ? "text/yaml; charset=utf-8" : "application/json; charset=utf-8";
        if (HttpMethods.IsHead(context.Request.Method))
            return true;

        try
        {
            if (!asYaml)
            {
                await WriteDocumentAsync(document, context.RequestServices, context.Response.Body, context.RequestAborted);
            }
            else
            {
                // The plugin writes JSON; any JSON converts, as the writer never reads it as OpenAPI.
                using var json = new MemoryStream();
                await WriteDocumentAsync(document, context.RequestServices, json, context.RequestAborted);
                json.Position = 0;
                var node = await JsonNode.ParseAsync(json, cancellationToken: context.RequestAborted);
                await using var text = new StringWriter(CultureInfo.InvariantCulture);
                new OpenApiYamlWriter(text).WriteAny(node);
                await context.Response.WriteAsync(text.ToString(), context.RequestAborted);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not write the API document {Name}.", document.Name);
            if (context.Response.HasStarted)
                throw;

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }

        return true;
    }

    private static async Task WriteDocumentAsync(Document document, IServiceProvider services, Stream output, CancellationToken cancellationToken)
    {
        if (document.SourceName is null)
        {
            var writer = (IApiDocumentWriter)services.GetRequiredService(document.ImplementationType);
            await writer.WriteAsync(output, cancellationToken);
        }
        else
        {
            var source = (IApiDocumentSource)services.GetRequiredService(document.ImplementationType);
            await source.WriteAsync(document.SourceName, output, cancellationToken);
        }
    }

    private IReadOnlyList<ApiDocumentInfo> GetSourceDocuments(Type sourceType, LocalPluginInfo pluginInfo)
    {
        try
        {
            return ((IApiDocumentSource)services.GetRequiredService(sourceType)).GetDocuments() ?? [];
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not list the API documents of {PluginName}.", pluginInfo.Name);
            return [];
        }
    }

    private static string GetLabel(LocalPluginInfo pluginInfo, string title)
        => $"{pluginInfo.Name} {title}";

    [GeneratedRegex(@"^/(?<name>[^/]+\.[^/]+)/swagger\.(?<extension>json|ya?ml)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileNameRegex();
}
