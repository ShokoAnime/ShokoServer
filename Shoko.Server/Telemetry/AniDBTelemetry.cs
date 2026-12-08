using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Shoko.Abstractions.Metadata.Anidb.Enums;

namespace Shoko.Server.Telemetry;

/// <summary>
/// The spans and metrics of the requests sent to AniDB. Nothing here throws, since a listener's failure must never fail a
/// request or change how a ban is handled. Only a UDP command's name is kept, as its arguments hold the credentials.
/// </summary>
internal static class AniDBTelemetry
{
    /// <summary>
    /// The name of the trace source and meter.
    /// </summary>
    public const string Name = "Shoko.Server.AniDB";

    /// <summary>
    /// The transport of a UDP request.
    /// </summary>
    public const string Udp = "udp";

    /// <summary>
    /// The transport of an HTTP request.
    /// </summary>
    public const string Http = "http";

    private const string TransportTag = "shoko.anidb.transport";

    private const string CommandTag = "shoko.anidb.command";

    private const string ThrottledTag = "shoko.anidb.rate_limit.throttled";

    private const string ErrorTypeTag = "error.type";

    private const string ErrorCodeTag = "shoko.anidb.error_code";

    private const string UnknownCommand = "UNKNOWN";

    private const string UnknownHttpRequest = "unknown";

    private static readonly ActivitySource _source = new(Name);

    private static readonly Meter _meter = new(Name);

    private static readonly Histogram<double> _requestDuration = _meter.CreateHistogram<double>(
        "shoko.anidb.request.duration",
        "s",
        "How long a request to AniDB took, without the time waiting for its turn."
    );

    // The rate limit makes waits of many seconds normal when the queue is busy, past where the default buckets stop.
    private static readonly Histogram<double> _rateLimitWait = _meter.CreateHistogram<double>(
        "shoko.anidb.rate_limit.wait.duration",
        "s",
        "How long a request waited for its turn under the rate limit.",
        advice: new() { HistogramBucketBoundaries = [0.01, 0.1, 0.5, 1, 2, 4, 8, 15, 30, 60, 120, 300, 600] }
    );

    private static readonly Counter<long> _bans = _meter.CreateCounter<long>(
        "shoko.anidb.bans",
        "{ban}",
        "Bans registered. An empty UDP reply is assumed to be one, so this can count lost connections too."
    );

    /// <summary>
    /// Starts a UDP request, whose span is the current one until it is finished.
    /// </summary>
    /// <param name="command">The command sent, of which only the name is kept.</param>
    /// <returns>The running request.</returns>
    public static AniDBRequestOperation StartUdpRequest(string command)
        => StartRequest(Udp, command, GetCommandName);

    /// <summary>
    /// Starts an HTTP request, whose span is the current one until it is finished.
    /// </summary>
    /// <param name="url">The URL or path requested, of which only the value of its <c>request</c> parameter is kept.</param>
    /// <returns>The running request.</returns>
    public static AniDBRequestOperation StartHttpRequest(string url)
        => StartRequest(Http, url, GetHttpRequestName);

    private static AniDBRequestOperation StartRequest(string transport, string sent, Func<string, string> getName)
    {
        try
        {
            var name = getName(sent);
            var span = _source.StartActivity($"anidb.{transport} {name}", ActivityKind.Client);
            span?.SetTag(TransportTag, transport);
            span?.SetTag(CommandTag, name);

            return new(span, Stopwatch.GetTimestamp(), transport, name);
        }
        catch (Exception)
        {
            return default;
        }
    }

    /// <summary>
    /// Ends a request's span and records its duration.
    /// </summary>
    /// <param name="request">The running request.</param>
    /// <param name="failure">What it failed with, if it did. Only its type is kept, since its message can hold anything.</param>
    /// <param name="errorCode">The code of the error AniDB answered with, if it did. Whether that refuses the request is up to the request.</param>
    public static void FinishRequest(in AniDBRequestOperation request, Exception? failure = null, int? errorCode = null)
    {
        try
        {
            if (request.Transport is null)
                return;

            var errorType = failure?.GetType().FullName;
            if (request.Span is { } span)
            {
                if (errorType is not null)
                {
                    span.SetTag(ErrorTypeTag, errorType);
                    span.SetStatus(ActivityStatusCode.Error);
                }

                if (errorCode is not null)
                    span.SetTag(ErrorCodeTag, errorCode.Value);

                span.Dispose();
            }

            var tags = new TagList { { TransportTag, request.Transport } };
            if (request.Command is not null)
                tags.Add(CommandTag, request.Command);
            if (errorType is not null)
                tags.Add(ErrorTypeTag, errorType);
            if (errorCode is not null)
                tags.Add(ErrorCodeTag, errorCode.Value);
            _requestDuration.Record(Stopwatch.GetElapsedTime(request.StartedAt).TotalSeconds, tags);
        }
        catch (Exception)
        {
            // See the class's remarks.
        }
    }

    /// <summary>
    /// Starts a request's wait for its turn under the rate limit, whose span is the current one until it is finished, so
    /// finish it before sending the request.
    /// </summary>
    /// <param name="transport">Its transport.</param>
    /// <returns>The running wait.</returns>
    public static AniDBRateLimitWait StartRateLimitWait(string transport)
    {
        try
        {
            var span = _source.StartActivity("anidb.rate_limit.wait");
            span?.SetTag(TransportTag, transport);

            return new(span, Stopwatch.GetTimestamp(), transport);
        }
        catch (Exception)
        {
            return default;
        }
    }

    /// <summary>
    /// Ends a wait's span and records how long it took.
    /// </summary>
    /// <param name="wait">The running wait.</param>
    /// <param name="throttled">Whether the rate limit held the request back, past waiting for the requests ahead of it.</param>
    public static void FinishRateLimitWait(in AniDBRateLimitWait wait, bool throttled)
    {
        try
        {
            if (wait.Transport is null)
                return;

            if (wait.Span is { } span)
            {
                span.SetTag(ThrottledTag, throttled);
                span.Dispose();
            }

            _rateLimitWait.Record(Stopwatch.GetElapsedTime(wait.StartedAt).TotalSeconds, new KeyValuePair<string, object?>(TransportTag, wait.Transport));
        }
        catch (Exception)
        {
            // See the class's remarks.
        }
    }

    /// <summary>
    /// Starts a step of handling what AniDB sent, whose span is the current one until it is finished.
    /// </summary>
    /// <param name="name">The span's name, from a short fixed list.</param>
    /// <param name="command">The name of the request or command it handles, if any.</param>
    /// <returns>The span, or <c>null</c> when no one is listening.</returns>
    public static Activity? StartStep(string name, string? command = null)
    {
        try
        {
            var span = _source.StartActivity(command is null ? name : $"{name} {command}");
            if (command is not null)
                span?.SetTag(CommandTag, command);

            return span;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Ends a step's span.
    /// </summary>
    /// <param name="span">The span, if there is one.</param>
    /// <param name="failure">What it failed with, if it did. Only its type is kept.</param>
    public static void FinishStep(Activity? span, Exception? failure = null)
    {
        try
        {
            if (span is null)
                return;

            if (failure is not null)
            {
                span.SetTag(ErrorTypeTag, failure.GetType().FullName);
                span.SetStatus(ActivityStatusCode.Error);
            }

            span.Dispose();
        }
        catch (Exception)
        {
            // See the class's remarks.
        }
    }

    /// <summary>
    /// Counts a ban.
    /// </summary>
    /// <param name="type">What was banned.</param>
    public static void RecordBan(AnidbBanType type)
    {
        try
        {
            _bans.Add(1, new KeyValuePair<string, object?>(TransportTag, type is AnidbBanType.UDP ? Udp : Http));
        }
        catch (Exception)
        {
            // See the class's remarks.
        }
    }

    /// <summary>
    /// Gets the name of a UDP command, the letters it starts with.
    /// </summary>
    /// <param name="command">The whole command, credentials included.</param>
    /// <returns>The name, upper-cased.</returns>
    internal static string GetCommandName(string command)
    {
        var length = 0;
        while (length < command.Length && char.IsAsciiLetter(command[length]))
            length++;

        return length is 0 ? UnknownCommand : command[..length].ToUpperInvariant();
    }

    /// <summary>
    /// Gets the name of an HTTP request, the letters its <c>request</c> parameter's value starts with.
    /// </summary>
    /// <param name="url">The URL or path requested, credentials included.</param>
    /// <returns>The name, lower-cased.</returns>
    internal static string GetHttpRequestName(string url)
    {
        var query = url.IndexOf('?');
        if (query < 0)
            return UnknownHttpRequest;

        foreach (var parameter in url[(query + 1)..].Split('&'))
        {
            if (!parameter.StartsWith("request=", StringComparison.OrdinalIgnoreCase))
                continue;

            var length = 0;
            while (8 + length < parameter.Length && char.IsAsciiLetter(parameter[8 + length]))
                length++;

            return length is 0 ? UnknownHttpRequest : parameter.Substring(8, length).ToLowerInvariant();
        }

        return UnknownHttpRequest;
    }
}

/// <summary>
/// A request being timed by <see cref="AniDBTelemetry"/>.
/// </summary>
/// <param name="Span">Its span, if anyone is listening.</param>
/// <param name="StartedAt">When it started, as a <see cref="Stopwatch"/> timestamp.</param>
/// <param name="Transport">Its transport.</param>
/// <param name="Command">The name of the UDP command, if any.</param>
internal readonly record struct AniDBRequestOperation(Activity? Span, long StartedAt, string? Transport, string? Command);

/// <summary>
/// A request's wait for its turn, being timed by <see cref="AniDBTelemetry"/>.
/// </summary>
/// <param name="Span">Its span, if anyone is listening.</param>
/// <param name="StartedAt">When it started, as a <see cref="Stopwatch"/> timestamp.</param>
/// <param name="Transport">The transport of the request waiting.</param>
internal readonly record struct AniDBRateLimitWait(Activity? Span, long StartedAt, string? Transport);
