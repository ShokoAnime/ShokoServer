using System;
using Shoko.Abstractions.Core;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Utilities;
using Xunit;

namespace Shoko.Tests.Utilities;

/// <summary>
///   Covers semantic version ordering, where an unset part counts as 0 and
///   only a revision above 0 is a prerelease.
/// </summary>
public class SemverVersionComparerTests
{
    [Theory]
    [InlineData("0.1.0", "0.1.0.0", 0)]
    [InlineData("0.1", "0.1.0", 0)]
    [InlineData("0.1.0", "0.1.0.3", 1)]
    [InlineData("0.1.0.0", "0.1.0.3", 1)]
    [InlineData("0.1.0.3", "0.1.0.4", -1)]
    [InlineData("0.1.0.4", "0.1.1", -1)]
    public void UnsetPartsCountAsZero(string x, string y, int expected)
    {
        Assert.Equal(expected, Math.Sign(SemverVersionComparer.Default.Compare(Version.Parse(x), Version.Parse(y))));
        // Without a known channel, the bare version's rule applies.
        Assert.Equal(expected, Math.Sign(SemverVersionComparer.Default.Compare((Version.Parse(x), ReleaseChannel.Auto), (Version.Parse(y), ReleaseChannel.Auto))));
    }

    [Theory]
    // 2.6.1-dev.0 is below 2.6.1 and below 2.6.1-dev.1.
    [InlineData("2.6.1.0", ReleaseChannel.Dev, "2.6.1", ReleaseChannel.Stable, -1)]
    [InlineData("2.6.1.0", ReleaseChannel.Dev, "2.6.1.1", ReleaseChannel.Dev, -1)]
    [InlineData("2.6.1.0", ReleaseChannel.Dev, "2.6.1", ReleaseChannel.Auto, -1)]
    [InlineData("1.2.3.0", ReleaseChannel.Stable, "1.2.3.0", ReleaseChannel.Dev, 1)]
    // A debug build reads by the bare version's rule.
    [InlineData("1.2.3.0", ReleaseChannel.Debug, "1.2.3.0", ReleaseChannel.Dev, 1)]
    [InlineData("6.0.0", ReleaseChannel.Debug, "6.0.0", ReleaseChannel.Stable, 0)]
    [InlineData("1.2.3", ReleaseChannel.Stable, "1.2.3.0", ReleaseChannel.Auto, 0)]
    // A release stays above every prerelease of it, and two releases of one version do not collapse.
    [InlineData("1.2.3", ReleaseChannel.Stable, "1.2.3.7", ReleaseChannel.Dev, 1)]
    [InlineData("1.2.3.2", ReleaseChannel.Stable, "1.2.3", ReleaseChannel.Stable, 1)]
    [InlineData("1.2.3.2", ReleaseChannel.Stable, "1.2.4.0", ReleaseChannel.Dev, -1)]
    public void ComparesByReleaseChannel(string x, ReleaseChannel xChannel, string y, ReleaseChannel yChannel, int expected)
    {
        Assert.Equal(expected, Math.Sign(SemverVersionComparer.Default.Compare((Version.Parse(x), xChannel), (Version.Parse(y), yChannel))));
        Assert.Equal(-expected, Math.Sign(SemverVersionComparer.Default.Compare((Version.Parse(y), yChannel), (Version.Parse(x), xChannel))));
    }

    [Fact]
    public void AReleaseSortsAbovePrereleasesOfItAsAComponentVersion()
        => Assert.True(Info("6.5.0").CompareTo(Info("6.5.0.3")) > 0);

    private static VersionInformation Info(string version)
        => new()
        {
            Version = Version.Parse(version),
            RuntimeIdentifier = "any",
            AbstractionVersion = new(6, 0, 0),
            SourceRevision = null,
            ReleaseTag = null,
            Channel = ReleaseChannel.Auto,
            ReleasedAt = DateTime.UnixEpoch,
        };

    [Theory]
    [InlineData("0.1", "0.1.0")]
    [InlineData("0.1.0", "0.1.0")]
    [InlineData("0.1.0.3", "0.1.0-dev.3")]
    public void WritesUnsetPartsAsZero(string version, string expected)
        => Assert.Equal(expected, Version.Parse(version).ToSemanticVersioningString());
}
