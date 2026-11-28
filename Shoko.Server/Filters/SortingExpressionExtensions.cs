using Shoko.Abstractions.Filtering.Sorting;

namespace Shoko.Server.Filters;

internal static class SortingExpressionExtensions
{
    /// <summary>
    ///   Whether any step of a sorting chain needs the user's data, the
    ///   tie-breakers in <see cref="ISortingExpression.Next"/> included.
    /// </summary>
    /// <param name="expression">The first step of the chain.</param>
    /// <returns>Whether any step is user dependent.</returns>
    public static bool IsChainUserDependent(this ISortingExpression? expression)
    {
        for (var step = expression; step is not null; step = step.Next)
        {
            if (step.UserDependent)
                return true;
        }

        return false;
    }
}
