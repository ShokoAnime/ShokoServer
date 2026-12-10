using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using NLog;
using Shoko.Server.Logging;

using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Shoko.Server.API.SignalR.NLog;

public class LogEvent : EventArgs
{
    /// <summary>
    ///   Entry timestamp in UTC.
    /// </summary>
    public DateTime TimeStamp { get; init; }

    /// <summary>
    ///   Log level.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public LogLevel Level { get; init; }

    /// <summary>
    ///   Thread ID associated with the entry.
    /// </summary>
    public int ThreadID { get; init; }

    /// <summary>
    ///   Process ID associated with the entry.
    /// </summary>
    public int ProcessID { get; init; }

    /// <summary>
    ///   Logger category or name.
    /// </summary>
    public string Logger { get; init; }

    /// <summary>
    ///   Caller information from the logging pipeline.
    /// </summary>
    public string Caller { get; init; }

    /// <summary>
    ///   Rendered log message.
    /// </summary>
    public string Message { get; init; }

    /// <summary>
    ///   Optional rendered exception information.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? Exception { get; init; }

    /// <summary>
    ///   The log destination the entry was written to, <c>default</c> for the
    ///   main log.
    /// </summary>
    public string Destination { get; init; }

    internal LogEvent(LogEventInfo eventInfo, string renderedMessage, int threadID, int processID)
    {
        Level = eventInfo.Level.Ordinal switch
        {
            0 => LogLevel.Trace,
            1 => LogLevel.Debug,
            2 => LogLevel.Information,
            3 => LogLevel.Warning,
            4 => LogLevel.Error,
            5 => LogLevel.Critical,
            6 or _ => LogLevel.None,
        };
        TimeStamp = eventInfo.TimeStamp.ToUniversalTime();
        Logger = eventInfo.LoggerName;
        Caller = $"{eventInfo.CallerClassName}.{eventInfo.CallerMemberName}";
        ProcessID = processID;
        ThreadID = threadID;
        Message = renderedMessage;
        Exception = eventInfo.Exception?.ToString();
        Destination = LogDestinationStampTarget.GetDestination(eventInfo);
    }
}
