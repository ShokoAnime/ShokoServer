using System;
using System.Collections.Generic;
using Shoko.Abstractions.Core;

namespace Shoko.Abstractions.Utilities;

/// <summary>
///   Compares two versions using Semantic Versioning rules: a revision above
///   0 is a prerelease, <c>X.Y.Z-dev.N</c>, and sorts below the release
///   without one. A part left unset (<c>-1</c>) counts as 0, so <c>1.2</c>,
///   <c>1.2.0</c> and <c>1.2.0.0</c> are one version.
/// </summary>
/// <remarks>
///   A bare version cannot tell a release <c>X.Y.Z</c> from the prerelease
///   <c>X.Y.Z-dev.0</c>, since both have a revision of 0. Compare a version
///   with its release channel to tell them apart: on
///   <see cref="ReleaseChannel.Dev"/> a version is the prerelease
///   <c>X.Y.Z-dev.N</c>, <c>N</c> its revision (0 when unset), below the
///   release of the same <c>X.Y.Z</c>; on <see cref="ReleaseChannel.Stable"/>
///   it is the release, above every prerelease of it, two releases of one
///   <c>X.Y.Z</c> told apart by their revision; and on
///   <see cref="ReleaseChannel.Auto"/> and <see cref="ReleaseChannel.Debug"/>
///   the bare version's rule applies, since a debug build says how it was
///   built rather than that it is a prerelease.
/// </remarks>
public class SemverVersionComparer : IComparer<Version>, IComparer<(Version Version, ReleaseChannel Channel)>
{
    /// <summary>
    ///   A shared instance.
    /// </summary>
    public static SemverVersionComparer Default { get; } = new();

    /// <inheritdoc />
    public int Compare(Version? x, Version? y)
    {
        if (x is null)
            return y is null ? 0 : -1;
        if (y is null)
            return 1;

        var value = x.Major.CompareTo(y.Major);
        if (value != 0)
            return value;

        value = x.Minor.CompareTo(y.Minor);
        if (value != 0)
            return value;

        value = Math.Max(x.Build, 0).CompareTo(Math.Max(y.Build, 0));
        if (value != 0)
            return value;

        var (xPrerelease, yPrerelease) = (Math.Max(x.Revision, 0), Math.Max(y.Revision, 0));
        return (xPrerelease, yPrerelease) switch
        {
            (0, 0) => 0,
            (0, _) => 1,
            (_, 0) => -1,
            _ => xPrerelease.CompareTo(yPrerelease),
        };
    }

    /// <summary>
    ///   Compares two versions, each read by its release channel as the
    ///   remarks of <see cref="SemverVersionComparer"/> describe.
    ///   <see cref="ReleaseChannel.Auto"/> and <see cref="ReleaseChannel.Debug"/>
    ///   compare alike.
    /// </summary>
    /// <param name="x">The first version and its channel.</param>
    /// <param name="y">The second version and its channel.</param>
    /// <returns>
    ///   Less than 0 when <paramref name="x"/> sorts below
    ///   <paramref name="y"/>, 0 when they are one version, and more than 0
    ///   when it sorts above.
    /// </returns>
    public int Compare((Version Version, ReleaseChannel Channel) x, (Version Version, ReleaseChannel Channel) y)
    {
        if (x.Version is null)
            return y.Version is null ? 0 : -1;
        if (y.Version is null)
            return 1;

        var value = x.Version.Major.CompareTo(y.Version.Major);
        if (value != 0)
            return value;

        value = x.Version.Minor.CompareTo(y.Version.Minor);
        if (value != 0)
            return value;

        value = Math.Max(x.Version.Build, 0).CompareTo(Math.Max(y.Version.Build, 0));
        if (value != 0)
            return value;

        var (xIsRelease, xNumber) = ReadPrerelease(x.Version, x.Channel);
        var (yIsRelease, yNumber) = ReadPrerelease(y.Version, y.Channel);
        value = xIsRelease.CompareTo(yIsRelease);
        return value != 0 ? value : xNumber.CompareTo(yNumber);
    }

    private static (bool IsRelease, int Number) ReadPrerelease(Version version, ReleaseChannel channel)
    {
        var revision = Math.Max(version.Revision, 0);
        return channel switch
        {
            ReleaseChannel.Stable => (true, revision),
            ReleaseChannel.Dev => (false, revision),
            _ => revision > 0 ? (false, revision) : (true, 0),
        };
    }
}
