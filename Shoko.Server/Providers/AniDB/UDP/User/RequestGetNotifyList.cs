using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Shoko.Server.Providers.AniDB.UDP.Exceptions;
using Shoko.Server.Providers.AniDB.UDP.Generic;
using Shoko.Server.Server;

namespace Shoko.Server.Providers.AniDB.UDP.User;

/// <summary>
/// Get IDs of pending notifications and unread messages
/// </summary>
public class RequestGetNotifyList : UDPRequest<IList<ResponseNotifyId>>
{

    /// <summary>
    /// Whether the last response did not end with its newline, as one cut at the UDP packet limit does.
    /// </summary>
    private bool _truncated;

    protected override string BaseCommand => "NOTIFYLIST";

    protected override UDPResponse<string> ParseResponse(string response, bool returnFullResponse = false)
    {
        _truncated = !response.EndsWith('\n');
        return base.ParseResponse(response, returnFullResponse);
    }

    protected internal override UDPResponse<IList<ResponseNotifyId>> ParseResponse(UDPResponse<string> response)
    {
        var code = response.Code;
        if (code != UDPReturnCode.NOTIFYLIST)
        {
            throw new UnexpectedUDPResponseException(code, response.Response, Command);
        }

        var receivedData = response.Response;

        if (receivedData.Length == 0)
        {
            return new UDPResponse<IList<ResponseNotifyId>>
            {
                Code = code,
                Response = Array.Empty<ResponseNotifyId>()
            };
        }

        // {str type}|{int4 id}, one per line, where type is M for a message and N for a notification. A long list
        // can be cut at the UDP packet limit, so a line that does not parse is left out rather than losing the rest.
        var lines = receivedData.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var notifications = new List<ResponseNotifyId>();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            // The last line of a cut response may have lost digits of its ID, so it is never read.
            if (_truncated && index == lines.Length - 1)
            {
                Logger.LogDebug("Skipping the last line of the AniDB notify list, as the response was cut short: {Line}", line);
                continue;
            }

            if (ParseLine(line) is { } notification)
                notifications.Add(notification);
            else
                Logger.LogWarning("Skipping a line of the AniDB notify list that could not be read: {Line}", line);
        }

        return new UDPResponse<IList<ResponseNotifyId>>
        {
            Code = code,
            Response = notifications
        };
    }

    private static ResponseNotifyId? ParseLine(string line)
    {
        var parts = line.Split('|');
        if (parts.Length is not 2 || !int.TryParse(parts[1], out var id))
            return null;

        return parts[0] switch
        {
            "M" => new() { Type = AniDBNotifyType.Message, ID = id },
            "N" => new() { Type = AniDBNotifyType.Notification, ID = id },
            _ => null,
        };
    }

    public RequestGetNotifyList(ILoggerFactory loggerFactory, IAniDbUdpRequestChannel handler) : base(loggerFactory, handler)
    {
    }
}
