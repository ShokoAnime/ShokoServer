using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Shoko.Abstractions.Web.OpenApi;

/// <summary>
///   The rules for the name of an API document under its plugin.
/// </summary>
internal static class ApiDocumentNames
{
    /// <summary>
    ///   The longest a segment may be.
    /// </summary>
    public const int MaxSegmentLength = 64;

    /// <summary>
    ///   The longest a whole name may be.
    /// </summary>
    public const int MaxLength = 128;

    /// <summary>
    ///   Lower-cases a name and checks it: one or more segments joined by
    ///   dots, each of 1 to <see cref="MaxSegmentLength"/> characters of
    ///   <c>a-z</c>, <c>0-9</c>, <c>-</c> and <c>_</c>, at most
    ///   <see cref="MaxLength"/> characters in all, and never ending in a
    ///   segment of <c>v</c> and digits, which is kept for the plugin's API
    ///   versions and could otherwise be another plugin's versioned document.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="normalized">The name in lower case, when valid.</param>
    /// <returns><c>true</c> when the name is valid.</returns>
    public static bool TryNormalize(string? name, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength || !name.All(char.IsAscii))
            return false;

        var lowered = name.ToLowerInvariant();
        if (lowered.Split('.').Any(segment => segment.Length is 0 or > MaxSegmentLength || !segment.All(IsNameCharacter)))
            return false;
        var last = lowered[(lowered.LastIndexOf('.') + 1)..];
        if (last.Length > 1 && last[0] is 'v' && last.Skip(1).All(char.IsAsciiDigit))
            return false;

        normalized = lowered;
        return true;
    }

    private static bool IsNameCharacter(char c)
        => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_';
}
