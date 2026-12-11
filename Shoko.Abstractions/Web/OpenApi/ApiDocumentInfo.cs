namespace Shoko.Abstractions.Web.OpenApi;

/// <summary>
///   An API document an <see cref="IApiDocumentSource"/> has.
/// </summary>
/// <param name="Name">
///   The document's name under the plugin, one or more segments joined by
///   dots, as for
///   <see cref="ApiDocumentExtensions.AddApiDocument{TPlugin, TWriter}(Microsoft.Extensions.DependencyInjection.IServiceCollection, string, string, string?)"/>.
/// </param>
/// <param name="Title">The title shown in the Swagger UI after the plugin's name.</param>
/// <param name="Description">An optional description of the document.</param>
public sealed record ApiDocumentInfo(string Name, string Title, string? Description = null);
