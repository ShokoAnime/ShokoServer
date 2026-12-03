using System.Net;

namespace Shoko.Server.Providers.AniDB.HTTP;

/// <summary>
///   AniDB answered an HTTP API request with a coded error that refuses the
///   request itself, such as <c>310 illegal input or access denied</c>. Sending
///   the same request again gets the same answer, so a job failing with it is
///   discarded rather than retried.
/// </summary>
public class AnidbHttpRefusedException : UnexpectedHttpResponseException
{
    /// <summary>
    ///   The code of AniDB's error.
    /// </summary>
    public int ErrorCode { get; }

    /// <summary>
    ///   The text of AniDB's error.
    /// </summary>
    public string ErrorText { get; }

    /// <summary>
    ///   Creates the exception for a coded error.
    /// </summary>
    /// <param name="errorCode">The code of AniDB's error.</param>
    /// <param name="errorText">The text of AniDB's error.</param>
    /// <param name="code">The HTTP status code of the answer.</param>
    /// <param name="response">The answer.</param>
    public AnidbHttpRefusedException(int errorCode, string errorText, HttpStatusCode code, string? response)
        : base($"AniDB refused the request with error {errorCode}: {errorText}", code, response)
    {
        ErrorCode = errorCode;
        ErrorText = errorText;
    }
}
