using NLog;
using NLog.Common;
using NLog.Targets;
using NLog.Targets.Wrappers;
using Shoko.Abstractions.Logging.Models;

namespace Shoko.Server.Logging;

/// <summary>
/// Tags each message with the log destination a level rule sent it to, then hands it to the target
/// it wraps, so the live log and the OTLP export can tell where it was written.
/// </summary>
/// <remarks>
/// A message a destination's rule takes goes only to that destination's targets and the console,
/// so tagging the shared event touches nothing else.
/// </remarks>
public sealed class LogDestinationStampTarget : WrapperTargetBase
{
    /// <summary>
    /// The name of the event property holding the destination.
    /// </summary>
    public const string PropertyName = "shoko.destination";

    /// <summary>
    /// The destination messages are tagged with.
    /// </summary>
    public string Destination { get; }

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="name">The target's name.</param>
    /// <param name="destination">The destination messages are tagged with.</param>
    /// <param name="wrappedTarget">The target messages are handed to.</param>
    public LogDestinationStampTarget(string name, string destination, Target wrappedTarget)
    {
        Name = name;
        Destination = destination;
        WrappedTarget = wrappedTarget;
    }

    /// <summary>
    /// Reads the destination a message was tagged with.
    /// </summary>
    /// <param name="logEvent">The message.</param>
    /// <returns>The destination, <see cref="LogDestination.Default"/> for the main log.</returns>
    public static string GetDestination(LogEventInfo logEvent)
        => logEvent.HasProperties && logEvent.Properties.TryGetValue(PropertyName, out var value) && value is string destination
            ? destination
            : LogDestination.Default;

    protected override void Write(AsyncLogEventInfo logEvent)
    {
        logEvent.LogEvent.Properties[PropertyName] = Destination;
        WrappedTarget!.WriteAsyncLogEvent(logEvent);
    }
}
