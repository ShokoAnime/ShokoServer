using System.Linq;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Xunit;

namespace Shoko.Tests.Repositories;

/// <summary>
///   The start-up repair finds the groups the tree cannot reach: a parent
///   that is gone, or a loop of groups that are each other's ancestors.
/// </summary>
public class DanglingGroupParentTests
{
    private static AnimeGroup Group(int id, int? parentID = null)
        => new() { AnimeGroupID = id, AnimeGroupParentID = parentID };

    private static int[] Find(params AnimeGroup[] groups)
        => [.. AnimeGroupRepository.FindGroupsWithDanglingParent(groups).Select(group => group.AnimeGroupID).Order()];

    [Fact]
    public void LeavesAWholeTreeAlone()
        => Assert.Empty(Find(Group(1), Group(2, 1), Group(3, 2), Group(4, 0)));

    [Fact]
    public void FindsAGroupWhoseParentIsGone()
        => Assert.Equal([2], Find(Group(1), Group(2, 99), Group(3, 2)));

    [Fact]
    public void BreaksALoopAtItsLowestID()
        => Assert.Equal([5], Find(Group(5, 7), Group(6, 5), Group(7, 6), Group(8, 7)));

    [Fact]
    public void BreaksAGroupThatIsItsOwnParent()
        => Assert.Equal([3], Find(Group(3, 3), Group(4, 3)));
}
