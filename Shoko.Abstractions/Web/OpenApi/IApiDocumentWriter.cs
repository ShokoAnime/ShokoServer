using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Abstractions.Web.OpenApi;

/// <summary>
///   Writes one API document a plugin registered with
///   <see cref="ApiDocumentExtensions.AddApiDocument{TPlugin, TWriter}(Microsoft.Extensions.DependencyInjection.IServiceCollection, string, string, string?)"/>.
/// </summary>
/// <remarks>
///   The server lists the document in its Swagger UI and serves what the
///   writer writes as it is, never generating or changing any of it: the
///   servers, the security schemes and the serializer are the plugin's own.
///   A writer is resolved from the request's services each time the document
///   is asked for, and is never called at start-up.
/// </remarks>
public interface IApiDocumentWriter
{
    /// <summary>
    ///   Writes the document, an OpenAPI document in JSON, to the response.
    /// </summary>
    /// <param name="output">The stream to write the document to.</param>
    /// <param name="cancellationToken">Cancelled when the request is aborted.</param>
    /// <returns>A task that completes once the document is written.</returns>
    Task WriteAsync(Stream output, CancellationToken cancellationToken);
}
