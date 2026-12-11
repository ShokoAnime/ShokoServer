using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Abstractions.Web.OpenApi;

/// <summary>
///   Hands the server a changing set of API documents, registered with
///   <see cref="ApiDocumentExtensions.AddApiDocumentSource{TPlugin, TSource}(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>.
/// </summary>
/// <remarks>
///   The server lists the documents in its Swagger UI and serves what the
///   source writes as it is, never generating or changing any of it: the
///   servers, the security schemes and the serializer are the plugin's own.
///   Nothing is read or written at start-up.
/// </remarks>
public interface IApiDocumentSource
{
    /// <summary>
    ///   Lists the documents the source has right now. Read each time the
    ///   Swagger UI is loaded and each time a document is asked for.
    /// </summary>
    /// <remarks>
    ///   A name follows the rules of
    ///   <see cref="ApiDocumentExtensions.AddApiDocument{TPlugin, TWriter}(Microsoft.Extensions.DependencyInjection.IServiceCollection, string, string, string?)"/>;
    ///   a document with an invalid name, or a name listed before, is left
    ///   out with a warning.
    /// </remarks>
    /// <returns>The documents.</returns>
    IReadOnlyList<ApiDocumentInfo> GetDocuments();

    /// <summary>
    ///   Writes a document, an OpenAPI document in JSON, to the response.
    /// </summary>
    /// <param name="name">The document's name, as <see cref="GetDocuments"/> gave it.</param>
    /// <param name="output">The stream to write the document to.</param>
    /// <param name="cancellationToken">Cancelled when the request is aborted.</param>
    /// <returns>A task that completes once the document is written.</returns>
    Task WriteAsync(string name, Stream output, CancellationToken cancellationToken);
}
