using System;

namespace Shoko.Abstractions.Web.OpenApi;

/// <summary>
///   An API document or document source a plugin registered with
///   <see cref="ApiDocumentExtensions"/>, left in the service collection for
///   the server to pick up.
/// </summary>
/// <param name="PluginType">The plugin the document belongs to.</param>
/// <param name="Document">The document, or <c>null</c> for a source.</param>
/// <param name="ImplementationType">The <see cref="IApiDocumentWriter"/> or <see cref="IApiDocumentSource"/> type.</param>
internal sealed record ApiDocumentRegistration(Type PluginType, ApiDocumentInfo? Document, Type ImplementationType);
