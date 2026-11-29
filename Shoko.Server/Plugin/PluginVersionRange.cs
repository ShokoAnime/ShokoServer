using System;
using System.Text.RegularExpressions;
using Shoko.Abstractions.Core;
using Shoko.Abstractions.Utilities;

namespace Shoko.Server.Plugin;

/// <summary>
///   Parses and evaluates the version constraints used by plugin dependencies.
/// </summary>
/// <remarks>
///   Versions compare by semantic versioning, as
///   <see cref="SemverVersionComparer"/> orders them: a fourth part above
///   <c>0</c> is a prerelease of the three before it, so <c>0.1.0.3</c> is
///   <c>0.1.0-dev.3</c> and sorts below <c>0.1.0</c>. A range may give a
///   prerelease either way, <c>&gt;=0.1.0.3</c> or <c>&gt;=0.1.0-dev.3</c>.
///   A version given with fewer than four parts is a release, one given
///   with <c>-dev.N</c> a prerelease, <c>-dev.0</c> included, and one given
///   with four parts is read without a channel. A candidate is compared with
///   its own channel when it has one.
/// </remarks>
internal static partial class PluginVersionRange
{
    private static readonly SemverVersionComparer _comparer = SemverVersionComparer.Default;

    private enum RangeOperator
    {
        Exact,
        GreaterOrEqual,
        MinorRange,   // ^
        PatchRange,   // ~
    }

    private sealed record ParsedRange(RangeOperator Operator, Version Version, ReleaseChannel Channel);

    /// <summary>
    ///   A version written the semantic versioning way, with a <c>-dev.N</c>
    ///   prerelease after its three parts, as the server writes one.
    /// </summary>
    /// <returns>The expression.</returns>
    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)-dev\.(\d+)$")]
    private static partial Regex PrereleaseRegex();

    /// <summary>
    ///   Whether a version whose channel is not known is in a range.
    /// </summary>
    /// <param name="versionRange">The range.</param>
    /// <param name="candidate">The version.</param>
    /// <returns><c>true</c> when it is.</returns>
    public static bool IsSatisfied(string versionRange, Version candidate)
        => IsSatisfied(versionRange, candidate, ReleaseChannel.Auto);

    /// <summary>
    ///   Whether a version on a release channel is in a range.
    /// </summary>
    /// <param name="versionRange">The range.</param>
    /// <param name="candidate">The version.</param>
    /// <param name="channel">
    ///   The version's channel, or <see cref="ReleaseChannel.Auto"/> when it
    ///   is not known.
    /// </param>
    /// <returns><c>true</c> when it is.</returns>
    public static bool IsSatisfied(string versionRange, Version candidate, ReleaseChannel channel)
        => TryParse(versionRange, out var range) && IsSatisfied(range, (Normalize(candidate), channel));

    /// <summary>
    ///   Whether a version is in a range, compared by the channel it gives.
    /// </summary>
    /// <param name="versionRange">The range.</param>
    /// <param name="candidate">The version and its channel.</param>
    /// <returns><c>true</c> when it is.</returns>
    public static bool IsSatisfied(string versionRange, (Version Version, ReleaseChannel Channel) candidate)
        => IsSatisfied(versionRange, candidate.Version, candidate.Channel);

    /// <summary>
    ///   Whether a version range can be read at all.
    /// </summary>
    /// <param name="versionRange">The range.</param>
    /// <returns><c>true</c> when it can.</returns>
    public static bool IsValid(string versionRange)
        => TryParse(versionRange, out _);

    /// <summary>
    ///   Reads a version as a range writes it, with the channel it implies:
    ///   <see cref="ReleaseChannel.Dev"/> for <c>X.Y.Z-dev.N</c>,
    ///   <see cref="ReleaseChannel.Stable"/> for fewer than four parts, and
    ///   <see cref="ReleaseChannel.Auto"/> for four.
    /// </summary>
    /// <param name="text">The version.</param>
    /// <param name="version">The version read, its missing parts <c>0</c>.</param>
    /// <param name="channel">The channel the version implies.</param>
    /// <returns><c>true</c> when it could be read.</returns>
    public static bool TryParseVersion(string text, out Version version, out ReleaseChannel channel)
    {
        version = null!;
        channel = ReleaseChannel.Auto;
        text = text.Trim();
        if (PrereleaseRegex().Match(text) is { Success: true } prerelease)
        {
            if (!int.TryParse(prerelease.Groups[1].Value, out var major) || !int.TryParse(prerelease.Groups[2].Value, out var minor) ||
                !int.TryParse(prerelease.Groups[3].Value, out var patch) || !int.TryParse(prerelease.Groups[4].Value, out var number))
                return false;

            version = new(major, minor, patch, number);
            channel = ReleaseChannel.Dev;
            return true;
        }

        if (!Version.TryParse(text, out var parsed))
            return false;

        version = Normalize(parsed);
        channel = parsed.Revision < 0 ? ReleaseChannel.Stable : ReleaseChannel.Auto;
        return true;
    }

    private static bool TryParse(string spec, out ParsedRange range)
    {
        range = null!;

        if (string.IsNullOrWhiteSpace(spec))
            return false;

        spec = spec.Trim();
        var (rangeOperator, versionText) = spec switch
        {
            _ when spec.StartsWith(">=") => (RangeOperator.GreaterOrEqual, spec[2..]),
            _ when spec.StartsWith('^') => (RangeOperator.MinorRange, spec[1..]),
            _ when spec.StartsWith('~') => (RangeOperator.PatchRange, spec[1..]),
            _ => (RangeOperator.Exact, spec),
        };
        if (!TryParseVersion(versionText, out var version, out var channel))
            return false;

        range = new ParsedRange(rangeOperator, version, channel);
        return true;
    }

    // Missing parts read as 0, so 1.2 and 1.2.0 are one version.
    private static Version Normalize(Version version)
        => new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    private static bool IsSatisfied(ParsedRange range, (Version Version, ReleaseChannel Channel) candidate)
    {
        var comparison = _comparer.Compare(candidate, (range.Version, range.Channel));
        return range.Operator switch
        {
            RangeOperator.Exact => comparison is 0,
            RangeOperator.GreaterOrEqual => comparison >= 0,
            RangeOperator.MinorRange => candidate.Version.Major == range.Version.Major && comparison >= 0,
            RangeOperator.PatchRange => candidate.Version.Major == range.Version.Major && candidate.Version.Minor == range.Version.Minor && comparison >= 0,
            _ => false,
        };
    }
}
