using System.Linq;

namespace Shoko.Server.Utilities;

/// <summary>
/// Makes values from outside the server safe to write into a log message.
/// </summary>
internal static class LogText
{
    /// <summary>
    /// Replaces control characters, line breaks included, in a user-supplied value so it cannot forge log entries.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <returns>The value with every control character replaced by <c>_</c>.</returns>
    public static string? ForLog(string? value)
        => value is null ? null : new string(value.Select(c => char.IsControl(c) ? '_' : c).ToArray());
}
