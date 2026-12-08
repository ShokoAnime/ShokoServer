using System;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Shoko.Server.Providers.AniDB.Interfaces;
using Shoko.Server.Telemetry;

namespace Shoko.Server.Providers.AniDB.HTTP;

public abstract class HttpRequest<T> : IRequest, IRequest<HttpResponse<T>> where T : class
{
    protected readonly ILogger Logger;

    private readonly IHttpConnectionHandler _handler;

    protected HttpRequest(IHttpConnectionHandler handler, ILoggerFactory loggerFactory)
    {
        _handler = handler;
        Logger = loggerFactory.CreateLogger(GetType());
    }

    protected string Command { get; set; } = string.Empty;

    public virtual bool Force { get; set; } = false;

    /// <summary>
    /// Various Parameters to add to the base command
    /// </summary>
    protected abstract string BaseCommand { get; }

    protected abstract Task<HttpResponse<T>> ParseResponse(HttpResponse<string> receivedData);

    public virtual async Task<HttpResponse<T>> SendAsync(CancellationToken cancellationToken = default)
    {
        Command = BaseCommand.Trim();
        var rawResponse = await _handler.GetHttp(Command, Force, cancellationToken);
        ThrowIfRefused(rawResponse);
        HttpResponse<T> response;
        var span = AniDBTelemetry.StartStep("anidb.http.parse", AniDBTelemetry.GetHttpRequestName(Command));
        try
        {
            response = await ParseResponse(rawResponse);
        }
        catch (Exception failure)
        {
            AniDBTelemetry.FinishStep(span, failure);
            throw;
        }

        AniDBTelemetry.FinishStep(span);
        PostExecute(response);
        return response;
    }

    protected virtual void PostExecute(HttpResponse<T> response)
    {
    }

    /// <summary>
    ///   Whether the request reads the AniDB error with this code itself, as
    ///   an answer rather than a refusal.
    /// </summary>
    /// <param name="errorCode">The code of AniDB's error.</param>
    /// <returns><c>true</c> when <see cref="ParseResponse"/> handles it.</returns>
    protected virtual bool HandlesError(int errorCode) => false;

    /// <summary>
    ///   Throws when AniDB answered with a coded error below 500, which
    ///   refuses the request itself, unless the request handles that code.
    ///   Uncoded errors and codes from 500 up are left to
    ///   <see cref="ParseResponse"/>, as before.
    /// </summary>
    /// <param name="data">The raw answer.</param>
    /// <exception cref="AnidbHttpRefusedException">AniDB refused the request.</exception>
    private void ThrowIfRefused(HttpResponse<string> data)
    {
        if (!TryReadError(data.Response, out var errorCode, out var errorText) || errorCode >= 500 || HandlesError(errorCode))
            return;

        Logger.LogWarning("AniDB refused the request with error {ErrorCode}: {ErrorText}", errorCode, errorText);
        throw new AnidbHttpRefusedException(errorCode, errorText, data.Code, data.Response);
    }

    /// <summary>
    ///   Reads an answer that is only an AniDB error, <c>&lt;error code="N"&gt;text&lt;/error&gt;</c>.
    /// </summary>
    /// <param name="response">The raw answer.</param>
    /// <param name="errorCode">The code of the error.</param>
    /// <param name="errorText">The text of the error.</param>
    /// <returns><c>true</c> when the answer is a coded error.</returns>
    internal static bool TryReadError(string? response, out int errorCode, out string errorText)
    {
        errorCode = 0;
        errorText = string.Empty;
        if (string.IsNullOrEmpty(response) || !response.Contains("<error", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var root = XDocument.Parse(response).Root;
            if (root is not { Name.LocalName: "error" } || !int.TryParse(root.Attribute("code")?.Value, out errorCode))
                return false;

            errorText = root.Value.Trim();
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
