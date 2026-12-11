using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shoko.Abstractions.Plugin;

namespace Shoko.Abstractions.Web.OpenApi;

/// <summary>
///   Registers API documents a plugin generates itself, for the server to list
///   in its Swagger UI and serve as they are.
/// </summary>
/// <remarks>
///   <para>
///     This is for an API the plugin serves with an application or listener
///     of its own, with its own serializer, servers and security schemes, that
///     the server's generator would describe wrongly. Endpoints on the server's
///     own pipeline are described by the server and need none of this.
///   </para>
///   <para>
///     A document is served at <c>/{swagger prefix}/&lt;namespace&gt;.&lt;name&gt;/swagger.json</c>,
///     the namespace being the plugin's reserved namespace, or else <c>plugin.</c>
///     followed by its <see cref="IPlugin"/> type's whole C# namespace in lower
///     case (so <c>Shoko.Plugin.MyPlugin</c> becomes <c>plugin.shoko.plugin.myplugin</c>). It
///     is listed in the Swagger UI as the plugin's name followed by the
///     document's title, and served to anyone the server's own documents are
///     served to. At <c>swagger.yaml</c> or <c>swagger.yml</c> in place of
///     <c>swagger.json</c>, the server converts the JSON to YAML.
///   </para>
///   <para>
///     The Swagger UI's "Try it out" calls the servers the document names from
///     the browser, so it only works when the plugin's listener allows the
///     origins the server is reached at over CORS.
///   </para>
/// </remarks>
public static class ApiDocumentExtensions
{
    /// <summary>
    ///   Registers an API document the plugin writes itself. Call it from
    ///   <c>IPluginServiceRegistration.RegisterServices</c>.
    /// </summary>
    /// <remarks>
    ///   The writer is registered as a transient service unless the plugin
    ///   registered it already, and is resolved from the request's services
    ///   each time the document is asked for.
    /// </remarks>
    /// <typeparam name="TPlugin">The plugin the document belongs to.</typeparam>
    /// <typeparam name="TWriter">The writer of the document.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    ///   The document's name under the plugin: one or more segments joined by
    ///   dots, each of 1 to 64 characters of <c>a-z</c>, <c>0-9</c>, <c>-</c>
    ///   and <c>_</c> (upper case is lower-cased), at most 128 characters in
    ///   all. A last segment of <c>v</c> and digits (<c>v1</c>,
    ///   <c>schema.v2</c>) is reserved for API versions and refused.
    /// </param>
    /// <param name="title">The title shown in the Swagger UI after the plugin's name.</param>
    /// <param name="description">An optional description of the document.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="title"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid document name.</exception>
    public static IServiceCollection AddApiDocument<TPlugin, TWriter>(this IServiceCollection services, string name, string title, string? description = null)
        where TPlugin : class, IPlugin
        where TWriter : class, IApiDocumentWriter
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(title);
        if (!ApiDocumentNames.TryNormalize(name, out var normalized))
            throw new ArgumentException($"\"{name}\" is not a valid API document name.", nameof(name));

        services.TryAddTransient<TWriter>();
        services.AddSingleton(new ApiDocumentRegistration(typeof(TPlugin), new(normalized, title, description), typeof(TWriter)));
        return services;
    }

    /// <summary>
    ///   Registers a source of API documents the plugin writes itself, whose
    ///   documents may change while the server runs. Call it from
    ///   <c>IPluginServiceRegistration.RegisterServices</c>.
    /// </summary>
    /// <remarks>
    ///   The source is registered as a singleton unless the plugin registered
    ///   it already. Its document names follow the rules of
    ///   <see cref="AddApiDocument{TPlugin, TWriter}(IServiceCollection, string, string, string?)"/>,
    ///   checked each time they are read.
    /// </remarks>
    /// <typeparam name="TPlugin">The plugin the documents belong to.</typeparam>
    /// <typeparam name="TSource">The source of the documents.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
    public static IServiceCollection AddApiDocumentSource<TPlugin, TSource>(this IServiceCollection services)
        where TPlugin : class, IPlugin
        where TSource : class, IApiDocumentSource
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<TSource>();
        services.AddSingleton(new ApiDocumentRegistration(typeof(TPlugin), null, typeof(TSource)));
        return services;
    }
}
