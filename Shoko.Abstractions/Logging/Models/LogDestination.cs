using System;

namespace Shoko.Abstractions.Logging.Models;

/// <summary>
///   A log of its own that log level rules can send messages to, declared
///   with a name for people and its own retention.
/// </summary>
/// <remarks>
///   <para>
///     Declaring a destination is optional: a rule naming one that nobody
///     declared still writes to it, with the defaults. Its files live in a
///     folder of its own under the logs folder, named after it, and rotate
///     like the main log's.
///   </para>
///   <para>
///     A name is one or two segments of lowercase letters, digits,
///     <c>_</c> and <c>-</c>, joined by a <c>.</c>. A one-segment name, such
///     as <c>aspnet</c>, is shared: any rule may use it. A two-segment name,
///     such as <c>relay.vfs-generation</c>, starts with a plugin's
///     namespace, and a plugin may only declare or route to those under its
///     own. <see cref="Default"/> is reserved for the main log.
///   </para>
/// </remarks>
public sealed class LogDestination
{
    /// <summary>
    ///   The reserved name of the main log. Log entries, log files and the
    ///   rules in effect name it rather than leaving the destination out, and
    ///   a rule gives it as its destination to send its messages back there.
    /// </summary>
    public const string Default = "default";

    /// <summary>
    ///   The pattern a range read takes to read every destination, the main
    ///   log's included.
    /// </summary>
    public const string All = "*";

    /// <summary>
    ///   The destination's name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    ///   The name shown to people, or <c>null</c> to show
    ///   <see cref="Name"/>.
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>
    ///   What the destination's log holds, for people picking one, or
    ///   <c>null</c>.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    ///   How many days its files are kept, or <c>null</c> to keep them as
    ///   long as the main log's.
    /// </summary>
    public int? RetentionDays { get; init; }

    /// <summary>
    ///   Checks whether a name is a valid destination name, the reserved
    ///   <see cref="Default"/> excluded.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><c>true</c> if it is.</returns>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || string.Equals(name, Default, StringComparison.Ordinal))
            return false;

        var segments = name.Split('.');
        if (segments.Length > 2)
            return false;

        foreach (var segment in segments)
        {
            if (segment.Length is 0)
                return false;

            foreach (var character in segment)
            {
                if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///   Checks whether a text is a valid destination pattern for a range
    ///   read: lowercase letters, digits, <c>_</c>, <c>-</c> and <c>.</c>,
    ///   where <c>*</c> matches any run of characters, after an optional
    ///   <c>!</c> that excludes what it matches.
    /// </summary>
    /// <param name="pattern">The pattern, such as <c>kaname.*</c> or <c>!kaname.encode</c>.</param>
    /// <returns><c>true</c> if it is.</returns>
    public static bool IsValidPattern(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return false;

        var body = pattern[0] is '!' ? pattern[1..] : pattern;
        if (body.Length is 0)
            return false;

        foreach (var character in body)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' or '.' or '*'))
                return false;
        }

        return true;
    }

    /// <summary>
    ///   Gets the plugin namespace a two-segment name starts with.
    /// </summary>
    /// <param name="name">A valid destination name.</param>
    /// <returns>The namespace, or <c>null</c> for a shared name.</returns>
    public static string? GetNamespace(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var index = name.IndexOf('.');
        return index < 0 ? null : name[..index];
    }
}
