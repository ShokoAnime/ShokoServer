using Shoko.Server.API.v3.Controllers;
using Shoko.Server.Models.Shoko;
using Xunit;

namespace Shoko.Tests.API;

/// <summary>
/// The dashboard's duplicate count follows the duplicate files routes: the
/// locations that are one file on disk count once while linked files are
/// grouped. The keep flags are applied by <c>IVideoService.GetVideoFileGroups</c>.
/// </summary>
public class DashboardDuplicateFilesTests
{
    // Video 1: two hard links of one file. Video 2: two separate copies.
    private static readonly VideoLocal_Place[] _places =
    [
        new() { ID = 1, VideoID = 1, PrimaryLocationID = 1 },
        new() { ID = 2, VideoID = 1, PrimaryLocationID = 1 },
        new() { ID = 3, VideoID = 2, PrimaryLocationID = 3 },
        new() { ID = 4, VideoID = 2, PrimaryLocationID = 4 },
        new() { ID = 5, VideoID = 3, PrimaryLocationID = 5 },
    ];

    [Theory]
    [InlineData(true, new[] { 2 })]
    [InlineData(false, new[] { 1, 2 })]
    public void LinkedLocationsCountAsOneWhileGrouped(bool groupLinkedFiles, int[] expected)
        => Assert.Equal(expected, DashboardController.FindVideosInMoreThanOneGroup(_places, groupLinkedFiles));
}
