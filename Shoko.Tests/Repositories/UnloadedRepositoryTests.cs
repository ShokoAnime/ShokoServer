using System;
using System.Linq;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services.ErrorHandling;
using Xunit;

namespace Shoko.Tests.Repositories;

/// <summary>
/// Covers reading a cached repository before start-up has loaded it: a clear exception, not a null reference.
/// </summary>
public class UnloadedRepositoryTests
{
    private static AnimeGroupRepository Unloaded()
    {
        var constructor = typeof(AnimeGroupRepository).GetConstructors().OrderBy(c => c.GetParameters().Length).First();
        return (AnimeGroupRepository)constructor.Invoke(new object?[constructor.GetParameters().Length]);
    }

    [Fact]
    public void ReadingTheRowsBeforeTheyAreLoadedThrows()
    {
        var repository = Unloaded();

        Assert.False(repository.IsPopulated);
        Assert.Throws<DatabaseNotReadyException>(() => repository.GetAll());
        Assert.Throws<DatabaseNotReadyException>(() => repository.GetByID(1));
    }

    [Fact]
    public void ReadingAnIndexBeforeTheRowsAreLoadedThrows()
        => Assert.Throws<DatabaseNotReadyException>(() => Unloaded().GetByParentID(1));

    [Fact]
    public void AReadBeforeTheRowsAreLoadedIsNeverReportedToSentry()
    {
        Assert.False(SentryInit.ExceptionAllowed(new DatabaseNotReadyException()));
        Assert.False(SentryInit.ExceptionAllowed(new InvalidOperationException("wrapped", new DatabaseNotReadyException())));
    }
}
