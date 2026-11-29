using System;
using System.IO;
using System.Linq;
using FluentNHibernate.Cfg;
using FluentNHibernate.Cfg.Db;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NHibernate.Exceptions;
using Shoko.Server.API.Annotations;
using Shoko.Server.Databases;
using Shoko.Server.Databases.Health;
using Shoko.Server.Databases.Recovery;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;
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

    [Fact]
    public void LeavesARefusedChangeOutOfTheEmergencyCopy()
    {
        var folder = Path.Combine(Path.GetTempPath(), "shoko-refused-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var database = Path.Combine(folder, "Shoko.db3");
            SqliteRecoveryTests.CreateDatabase(database, 10);
            var three = new SqliteRecoveryTests.Thing { ThingID = 3, Name = "Thing 3", Flag = true };
            var nine = new SqliteRecoveryTests.Thing { ThingID = 9, Name = "Thing 9", Flag = true };
            var repository = new ThingRepository();
            repository.Cache = new(new[] { three, nine }, thing => thing.ThingID);
            DatabaseHealth.Instance.Enter(11, "a test");

            // Changed in place before the save, as many callers do.
            three.Name = "Refused";
            Assert.Throws<DatabaseReadOnlyException>(() => repository.Save(three));
            Assert.Equal("Refused", repository.GetByID(3)!.Name);

            using (var sessionFactory = Fluently.Configure()
                .Database(MsSqliteConfiguration.Standard.ConnectionString($"data source={database}"))
                .Mappings(mappings => mappings.FluentMappings.Add<SqliteRecoveryTests.ThingMap>())
                .BuildSessionFactory())
            using (var session = sessionFactory.OpenStatelessSession())
            {
                var (tables, skipped) = CachedRepositoryTables.Build(sessionFactory, session.GetSessionImplementation(), [repository]);
                var copyFolder = Path.Combine(folder, "corrupt-20261101T000000Z");
                Directory.CreateDirectory(copyFolder);
                var copy = SqliteMemoryCopy.Write(Path.Combine(copyFolder, "from-memory.db3"), database, 11, SqliteRecoveryTests.ReadSchema(database), tables, skipped, TestContext.Current.CancellationToken);

                Assert.Equal([("Thing", "3")], copy.LeftOut);
                Assert.Equal(0L, SqliteRecoveryTests.Scalar(copy.Path, "SELECT count(*) FROM Thing WHERE Name = 'Refused'"));
                Assert.Equal(0L, SqliteRecoveryTests.Scalar(copy.Path, "SELECT count(*) FROM Thing WHERE ThingID = 3"));
                Assert.Equal("Thing 9", SqliteRecoveryTests.Scalar(copy.Path, "SELECT Name FROM Thing WHERE ThingID = 9"));
            }

            // The rebuild takes the file's version of the row left out, and the report names it.
            SqliteConnection.ClearAllPools();
            var outcome = new SqliteRecovery(NullLogger.Instance, _ => { }).Recover(database, 11, DateTime.UtcNow, tryQuickCheck: false);
            Assert.True(outcome.Succeeded, outcome.FailureReason);
            Assert.Equal("Thing 3", SqliteRecoveryTests.Scalar(database, "SELECT Name FROM Thing WHERE ThingID = 3"));
            var report = File.ReadAllText(Path.Combine(outcome.OriginalsFolder!, "recovery.txt"));
            Assert.Contains("Rows the copy from memory left out", report);
            Assert.Contains("Thing\t3", report);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TemporaryDirectory.Delete(folder);
        }
    }

    [Fact]
    public void RestoresARefusedChangeFromMemoryWhenTheFileLostTheRow()
    {
        const int rows = 3000;
        var folder = Path.Combine(Path.GetTempPath(), "shoko-refused-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var database = Path.Combine(folder, "Shoko.db3");
            SqliteRecoveryTests.CreateDatabase(database, rows, padding: 300);

            // Garble a run of pages in the middle of the file, losing some of the table's rows.
            SqliteConnection.ClearAllPools();
            const int pageSize = 4096;
            var pages = new FileInfo(database).Length / pageSize;
            using (var stream = new FileStream(database, FileMode.Open, FileAccess.Write))
            {
                stream.Position = pages / 3 * pageSize;
                stream.Write(Enumerable.Repeat((byte)0xA5, pageSize * 12).ToArray());
            }

            var readable = SqliteSalvageTests.ReadableRowIDs(database, rows);
            var lostID = Enumerable.Range(1, rows).First(id => !readable.Contains(id));
            var readableID = readable.Min();
            var lost = new SqliteRecoveryTests.Thing { ThingID = lostID, Name = $"Thing {lostID}", Flag = true };
            var kept = new SqliteRecoveryTests.Thing { ThingID = readableID, Name = $"Thing {readableID}", Flag = true };
            var repository = new ThingRepository();
            repository.Cache = new(new[] { lost, kept }, thing => thing.ThingID);
            DatabaseHealth.Instance.Enter(11, "a test");

            // The first write to touch the damaged page is the one refused.
            lost.Name = "Refused lost";
            kept.Name = "Refused kept";
            Assert.Throws<DatabaseReadOnlyException>(() => repository.Save(lost));
            Assert.Throws<DatabaseReadOnlyException>(() => repository.Save(kept));

            using (var sessionFactory = Fluently.Configure()
                .Database(MsSqliteConfiguration.Standard.ConnectionString($"data source={database}"))
                .Mappings(mappings => mappings.FluentMappings.Add<SqliteRecoveryTests.ThingMap>())
                .BuildSessionFactory())
            using (var session = sessionFactory.OpenStatelessSession())
            {
                var (tables, skipped) = CachedRepositoryTables.Build(sessionFactory, session.GetSessionImplementation(), [repository]);
                var copyFolder = Path.Combine(folder, "corrupt-20261101T000000Z");
                Directory.CreateDirectory(copyFolder);
                var copy = SqliteMemoryCopy.Write(Path.Combine(copyFolder, "from-memory.db3"), database, 11, SqliteRecoveryTests.ReadSchema(database), tables, skipped, TestContext.Current.CancellationToken);
                Assert.Equal(0L, SqliteRecoveryTests.Scalar(copy.Path, "SELECT count(*) FROM Thing"));
            }

            SqliteConnection.ClearAllPools();
            var outcome = new SqliteRecovery(NullLogger.Instance, _ => { }).Recover(database, 11, DateTime.UtcNow, tryQuickCheck: false);
            Assert.True(outcome.Succeeded, outcome.FailureReason);

            // The file's version wins where it could be read, memory's where it could not.
            Assert.Equal("Refused lost", SqliteRecoveryTests.Scalar(database, $"SELECT Name FROM Thing WHERE ThingID = {lostID}"));
            Assert.Equal($"Thing {readableID}" + new string('x', 300), SqliteRecoveryTests.Scalar(database, $"SELECT Name FROM Thing WHERE ThingID = {readableID}"));

            var report = File.ReadAllText(Path.Combine(outcome.OriginalsFolder!, "recovery.txt"));
            var keptSection = report.IndexOf("the file's version of each was kept:", StringComparison.Ordinal);
            var restoredSection = report.IndexOf("restored from memory as the file's version could not be read", StringComparison.Ordinal);
            Assert.True(keptSection >= 0 && restoredSection > keptSection, report);
            Assert.Contains($"Thing\t{readableID}", report[keptSection..restoredSection]);
            Assert.Contains($"Thing\t{lostID}", report[restoredSection..]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TemporaryDirectory.Delete(folder);
        }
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

internal sealed class ThingRepository() : BaseCachedRepository<SqliteRecoveryTests.Thing, int>(null!)
{
    protected override int SelectKey(SqliteRecoveryTests.Thing entity)
        => entity.ThingID;
}

[CollectionDefinition(nameof(DatabaseHealthCollection), DisableParallelization = true)]
public sealed class DatabaseHealthCollection;
