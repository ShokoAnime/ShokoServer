using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using NHibernate;
using NHibernate.AdoNet;
using NHibernate.Engine;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   NHibernate's non-batching batcher, with every statement of the core's
///   database going through <see cref="DatabaseHealth"/>: a write is refused
///   while the database is read-only, and a failure that comes from a corrupt
///   file turns it read-only.
/// </summary>
/// <remarks>
///   Used on SQLite when the database spans are off; the
///   <see cref="Telemetry.Database.TracingBatcher"/> does the same when they
///   are on. <c>ExecuteNonQuery</c> cannot be overridden, so this implements
///   <see cref="IBatcher"/> again to take the calls NHibernate makes through
///   the interface.
/// </remarks>
internal sealed class DatabaseHealthBatcher(ConnectionManager connectionManager, IInterceptor interceptor) : NonBatchingBatcher(connectionManager, interceptor), IBatcher
{
    public override void AddToBatch(IExpectation expectation)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(CurrentCommand?.CommandText);
        try
        {
            base.AddToBatch(expectation);
        }
        catch (Exception failure)
        {
            DatabaseHealth.Instance.Report(failure, "a write");
            throw;
        }
    }

    public override async Task AddToBatchAsync(IExpectation expectation, CancellationToken cancellationToken)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(CurrentCommand?.CommandText);
        try
        {
            await base.AddToBatchAsync(expectation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            DatabaseHealth.Instance.Report(failure, "a write");
            throw;
        }
    }

    public override DbDataReader ExecuteReader(DbCommand cmd)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(cmd.CommandText);
        try
        {
            return base.ExecuteReader(cmd);
        }
        catch (Exception failure)
        {
            DatabaseHealth.Instance.Report(failure, "a read");
            throw;
        }
    }

    public override async Task<DbDataReader> ExecuteReaderAsync(DbCommand cmd, CancellationToken cancellationToken)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(cmd.CommandText);
        try
        {
            return await base.ExecuteReaderAsync(cmd, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            DatabaseHealth.Instance.Report(failure, "a read");
            throw;
        }
    }

    int IBatcher.ExecuteNonQuery(DbCommand cmd)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(cmd.CommandText);
        try
        {
            return ExecuteNonQuery(cmd);
        }
        catch (Exception failure)
        {
            DatabaseHealth.Instance.Report(failure, "a write");
            throw;
        }
    }

    async Task<int> IBatcher.ExecuteNonQueryAsync(DbCommand cmd, CancellationToken cancellationToken)
    {
        DatabaseHealth.Instance.ThrowIfWriteWhileReadOnly(cmd.CommandText);
        try
        {
            return await ExecuteNonQueryAsync(cmd, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            DatabaseHealth.Instance.Report(failure, "a write");
            throw;
        }
    }
}
