using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using NHibernate.Exceptions;
using Shoko.Server.API.Annotations;
using Shoko.Server.Databases;
using Shoko.Server.Databases.Health;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Databases.Health;

[Collection(nameof(DatabaseHealthCollection))]
public sealed class DatabaseHealthTests : IDisposable
{
    public DatabaseHealthTests()
        => DatabaseHealth.Instance.Reset();

    public void Dispose()
        => DatabaseHealth.Instance.Reset();

    [Theory]
    [InlineData(11, 11)]
    [InlineData(26, 26)]
    [InlineData(11 | (1 << 8), 11)]
    public void FindsTheErrorCodeThroughWrappers(int code, int expected)
    {
        var bare = new SqliteException("malformed", code);
        var wrapped = new GenericADOException("could not execute query", new InvalidOperationException("outer", bare));
        var aggregate = new AggregateException(new TimeoutException(), wrapped);

        Assert.True(SqliteCorruption.TryGetErrorCode(bare, out var bareCode));
        Assert.Equal(expected, bareCode);
        Assert.True(SqliteCorruption.TryGetErrorCode(wrapped, out var wrappedCode));
        Assert.Equal(expected, wrappedCode);
        Assert.True(SqliteCorruption.TryGetErrorCode(aggregate, out var aggregateCode));
        Assert.Equal(expected, aggregateCode);
        Assert.True(SqliteCorruption.TryGetCoreErrorCode(wrapped, out _));
    }

    [Fact]
    public void IgnoresOtherFailures()
    {
        Assert.False(SqliteCorruption.IsCorruption(new SqliteException("busy", 5)));
        Assert.False(SqliteCorruption.IsCorruption(new GenericADOException("constraint", new SqliteException("constraint", 19))));
        Assert.False(SqliteCorruption.IsCorruption(new InvalidOperationException()));
        Assert.False(SqliteCorruption.IsCorruption(null));

        // Thrown outside NHibernate and the core's database code, as a plugin's EF Core database would.
        Assert.False(SqliteCorruption.TryGetCoreErrorCode(new SqliteException("malformed", 11), out _));
    }

    [Fact]
    public void ReadsASchemaStepFailure()
    {
        var failure = new DatabaseCommandException("Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 26: 'file is not a database'.", new(1, 1, "SELECT 1"));

        Assert.True(SqliteCorruption.TryGetErrorCode(failure, out var code));
        Assert.Equal(26, code);
    }

    [Fact]
    public void OnlyTurnsReadOnlyOnceArmed()
    {
        var failure = new GenericADOException("could not execute query", new SqliteException("malformed", 11));

        Assert.True(DatabaseHealth.Instance.Report(failure, "a test"));
        Assert.False(DatabaseHealth.Instance.IsReadOnly);

        DatabaseHealth.Instance.SetArmed(true);
        Assert.True(DatabaseHealth.Instance.Report(failure, "a test"));
        Assert.True(DatabaseHealth.Instance.IsReadOnly);
        Assert.Equal(11, DatabaseHealth.Instance.State!.ErrorCode);

        Assert.True(DatabaseHealth.Instance.Leave("repaired"));
        Assert.False(DatabaseHealth.Instance.IsReadOnly);
    }

    [Fact]
    public void RefusesWritesAndKeepsTheCache()
    {
        var tag = new CustomTag { CustomTagID = 1, TagName = "Kept" };
        var repository = CachedRepo.Build<CustomTagRepository, int, CustomTag>(entry => entry.CustomTagID, tag);
        DatabaseHealth.Instance.Enter(26, "a test");

        var changed = new CustomTag { CustomTagID = 1, TagName = "Changed" };
        Assert.Throws<DatabaseReadOnlyException>(() => repository.Save(changed));
        Assert.Throws<DatabaseReadOnlyException>(() => repository.Save([new CustomTag { TagName = "New" }]));
        Assert.Throws<DatabaseReadOnlyException>(() => repository.Delete(tag));
        Assert.Throws<DatabaseReadOnlyException>(() => repository.Delete([tag]));

        Assert.Same(tag, repository.GetByID(1));
        Assert.Equal("Kept", repository.GetByID(1)!.TagName);
        Assert.Single(repository.GetAll());
    }

    [Theory]
    [InlineData("SELECT * FROM Versions", false)]
    [InlineData("  select 1", false)]
    [InlineData("(SELECT 1)", false)]
    [InlineData("PRAGMA quick_check", false)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", false)]
    [InlineData("INSERT INTO Versions VALUES (1); select last_insert_rowid()", true)]
    [InlineData("UPDATE AnimeSeries SET X = 1", true)]
    [InlineData("DELETE FROM AnimeSeries", true)]
    public void RefusesOnlyWritingStatementsWhileReadOnly(string statement, bool refused)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(statement);
        DatabaseHealth.Instance.Enter(11, "a test");

        if (refused)
            Assert.Throws<DatabaseReadOnlyException>(() => DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(statement));
        else
            DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(statement);
    }

    [Fact]
    public void AnswersARefusedWriteWith503()
    {
        var context = new ExceptionContext(
            new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()),
            []
        )
        {
            Exception = new InvalidOperationException("outer", new DatabaseReadOnlyException()),
        };

        new DatabaseReadOnlyAttribute().OnException(context);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal(DatabaseReadOnlyException.ReadOnlyMessage, Assert.IsType<ProblemDetails>(result.Value).Title);
    }

    [Fact]
    public void LeavesOtherFailuresToTheNextFilter()
    {
        var context = new ExceptionContext(
            new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()),
            []
        )
        {
            Exception = new InvalidOperationException(),
        };

        new DatabaseReadOnlyAttribute().OnException(context);

        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }
}

[CollectionDefinition(nameof(DatabaseHealthCollection), DisableParallelization = true)]
public sealed class DatabaseHealthCollection;
