using System;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Filtering.Sorting.Selectors;
using Shoko.Server.Filters;
using Shoko.Server.Models.Shoko;
using Xunit;

namespace Shoko.Tests.Filters;

/// <summary>
/// Covers how the filtering engine tells that a filter needs the user's data: a tie-breaker that
/// reads it counts as much as the first sort key, or its selector is handed no user data.
/// </summary>
public class FilteringEngineUserDependencyTests
{
    private static FilterPreset FilterWithUserTieBreaker(bool applyAtSeriesLevel)
        => new()
        {
            FilterPresetID = 1,
            ApplyAtSeriesLevel = applyAtSeriesLevel,
            SortingExpression = new NameSortingSelector { Next = new HighestUserRatingSortingSelector() },
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AUserDependentTieBreakerNeedsAUser(bool applyAtSeriesLevel)
    {
        // The repositories are never reached: the missing user is refused first.
        var engine = new FilteringEngine(NullLogger<FilteringEngine>.Instance, null!, null!);
        var filter = FilterWithUserTieBreaker(applyAtSeriesLevel);

        Assert.Throws<ArgumentNullException>("user", () => engine.EvaluateFilterWithTuples(filter, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentNullException>("user", () => engine.BatchPrepareFiltersWithTuples([filter], null, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void IsChainUserDependentReadsEveryStep()
    {
        Assert.False(((NameSortingSelector?)null).IsChainUserDependent());
        Assert.False(new NameSortingSelector { Next = new AddedDateSortingSelector() }.IsChainUserDependent());
        Assert.True(new NameSortingSelector { Next = new AddedDateSortingSelector { Next = new HighestUserRatingSortingSelector() } }.IsChainUserDependent());
    }
}
