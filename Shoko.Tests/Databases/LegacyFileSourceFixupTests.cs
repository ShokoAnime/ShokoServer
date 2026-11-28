using Shoko.Abstractions.Video.Enums;
using Shoko.Server.Databases;
using Xunit;

namespace Shoko.Tests.Databases;

/// <summary>
///   The move of old AniDB file rows to stored releases reads every way the
///   source was written: AniDB's own spelling, the enum's names, and anything
///   else as unknown, never stopping the upgrade.
/// </summary>
public class LegacyFileSourceFixupTests
{
    [Theory]
    [InlineData("HD-DVD", ReleaseSource.DVD)]
    [InlineData("HDDVD", ReleaseSource.DVD)]
    [InlineData("HKDVD", ReleaseSource.DVD)]
    [InlineData("Blu-ray", ReleaseSource.BluRay)]
    [InlineData("BluRay", ReleaseSource.BluRay)]
    [InlineData("www", ReleaseSource.Web)]
    [InlineData("Web", ReleaseSource.Web)]
    [InlineData("LD", ReleaseSource.LaserDisc)]
    [InlineData("LaserDisc", ReleaseSource.LaserDisc)]
    [InlineData("HDTV", ReleaseSource.TV)]
    [InlineData("DTV", ReleaseSource.TV)]
    [InlineData("camcorder", ReleaseSource.Camera)]
    [InlineData("SVCD", ReleaseSource.VCD)]
    [InlineData("8mm film", ReleaseSource.Film)]
    [InlineData("Film35mm", ReleaseSource.Film)]
    [InlineData("raw/unknown", ReleaseSource.Unknown)]
    [InlineData("Unknown", ReleaseSource.Unknown)]
    [InlineData("something new", ReleaseSource.Unknown)]
    [InlineData("", ReleaseSource.Unknown)]
    [InlineData(null, ReleaseSource.Unknown)]
    public void ReadsEverySpelling(string? stored, ReleaseSource expected)
        => Assert.Equal(expected, DatabaseFixes.ParseLegacyFileSource(stored));
}
