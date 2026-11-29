using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Databases.Recovery;
using Shoko.Server.Repositories;
using Shoko.Server.Utilities;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   Acts on the database turning read-only: holds every worker pool of the
///   queue, as every job may write, and writes what the cached repositories
///   hold into an emergency copy next to the database, which the next start
///   rebuilds the database from. For a malformed file it then tries an
///   online repair of its indexes. Releases the pools it held once the
///   database is writable again.
/// </summary>
/// <remarks>
///   The pools it holds are its own: they are kept out of the holds saved in
///   the settings, so a restart, which recovers the file, starts the queue as
///   the admin left it.
/// </remarks>
/// <param name="logger">The logger.</param>
/// <param name="scheduler">The queue.</param>
/// <param name="services">The services, for the database and its caches.</param>
public sealed class DatabaseHealthMonitor(ILogger<DatabaseHealthMonitor> logger, IQueueScheduler scheduler, IServiceProvider services) : IHostedService
{
    private readonly Lock _lock = new();

    private readonly HashSet<string> _heldPools = new(StringComparer.OrdinalIgnoreCase);

    private readonly DatabaseHealth _health = DatabaseHealth.Instance;

    private readonly CancellationTokenSource _stopping = new();

    private string? _databasePath;

    private SqliteSchemaSnapshot? _schema;

    private Task _emergencyCopy = Task.CompletedTask;

    /// <summary>
    ///   The pools held because the database is read-only, which the admin
    ///   did not hold.
    /// </summary>
    public IReadOnlySet<string> HeldPools
    {
        get
        {
            lock (_lock)
                return new HashSet<string>(_heldPools, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    ///   The emergency copy being written, or the last one written.
    /// </summary>
    internal Task EmergencyCopy => _emergencyCopy;

    /// <summary>
    ///   Takes the database file and the schema read once the start-up has
    ///   loaded it, which the emergency copy carries.
    /// </summary>
    /// <param name="databasePath">The SQLite database.</param>
    /// <param name="schema">Its schema and versions.</param>
    internal void SetDatabase(string databasePath, SqliteSchemaSnapshot? schema)
    {
        _databasePath = databasePath;
        _schema = schema;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _health.ReadOnlyEntered += OnReadOnlyEntered;
        _health.ReadOnlyLeft += OnReadOnlyLeft;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _health.ReadOnlyEntered -= OnReadOnlyEntered;
        _health.ReadOnlyLeft -= OnReadOnlyLeft;

        // The repair can wait for the next start; the copy is what the next start recovers from.
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _emergencyCopy.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The server stopped before the emergency copy of the database was written");
        }
    }

    private void OnReadOnlyEntered(object? sender, DatabaseReadOnlyState state)
    {
        using (DetachedFlow.Suppress())
        {
            lock (_lock)
            {
                _emergencyCopy = Task.Run(() => WriteEmergencyCopy(state, CancellationToken.None));

                // A malformed file may only have broken indexes; a file that is not a database never is.
                if (state.ErrorCode is SqliteCorruption.CorruptErrorCode)
                    _ = _emergencyCopy.ContinueWith(_ => TryRepairIndexes(state, _stopping.Token), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        try
        {
            HoldPools().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not hold the queue while the database is read-only");
        }
    }

    private void OnReadOnlyLeft(object? sender, DatabaseReadOnlyState state)
    {
        string[] pools;
        lock (_lock)
        {
            pools = [.. _heldPools];
            _heldPools.Clear();
        }

        foreach (var pool in pools)
        {
            try
            {
                scheduler.SetPoolHeld(pool, false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not release the pool {Pool} of the queue", pool);
            }
        }

        if (pools.Length > 0)
            logger.LogInformation("Released the {Count} pool(s) of the queue held while the database was read-only", pools.Length);

        // The file is good again and will be written to, so the copy is behind it from now on.
        if (_databasePath is { } databasePath)
            SqliteMemoryCopy.MarkSuperseded(databasePath, "the database was repaired while the server ran");
    }

    /// <summary>
    ///   Holds every pool of the queue not held yet.
    /// </summary>
    private async Task HoldPools()
    {
        var queueState = await scheduler.GetState(maxWaiting: 0, includeBlocked: false).ConfigureAwait(false);
        var held = scheduler.HeldPools;
        var pools = queueState.PoolStatus.Keys.Where(pool => !held.Contains(pool)).ToList();
        foreach (var pool in pools)
        {
            // Recorded first, so the holds saved in the settings never take it.
            lock (_lock)
                _heldPools.Add(pool);
            try
            {
                if (!scheduler.SetPoolHeld(pool, true))
                {
                    lock (_lock)
                        _heldPools.Remove(pool);
                }
            }
            catch (ArgumentException)
            {
                lock (_lock)
                    _heldPools.Remove(pool);
            }
        }

        logger.LogWarning("Held {Count} pool(s) of the queue while the database is read-only", pools.Count);
    }

    /// <summary>
    ///   Runs an integrity check on the database and, when every problem it
    ///   finds is in an index, rebuilds those indexes; once the file passes a
    ///   quick check, the database is writable again.
    /// </summary>
    private void TryRepairIndexes(DatabaseReadOnlyState state, CancellationToken cancellationToken)
    {
        if (_databasePath is not { } databasePath || cancellationToken.IsCancellationRequested)
            return;

        try
        {
            logger.LogInformation("Checking the integrity of the database for broken indexes");
            var result = SqliteIndexRepair.TryRepair(databasePath, cancellationToken);
            if (!result.Repaired)
            {
                logger.LogWarning("The database could not be repaired while running ({Reason}); it stays read-only until the server restarts and recovers it", result.Reason);
                return;
            }

            logger.LogInformation("Rebuilt the broken indexes {Indexes} of the database, and it passed a quick check", string.Join(", ", result.Indexes));
            _health.Leave($"the broken indexes {string.Join(", ", result.Indexes)} were rebuilt");
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("The repair of the database was stopped");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The repair of the database failed; it stays read-only until the server restarts and recovers it");
        }
    }

    /// <summary>
    ///   Writes what the cached repositories hold into
    ///   <c>&lt;db folder&gt;/corrupt-&lt;UTC time&gt;/from-memory.db3</c>.
    /// </summary>
    private void WriteEmergencyCopy(DatabaseReadOnlyState state, CancellationToken cancellationToken)
    {
        if (_databasePath is not { } databasePath)
        {
            logger.LogWarning("No emergency copy of the database was written: the start-up did not name its file");
            return;
        }

        try
        {
            var folder = Path.Combine(
                Path.GetDirectoryName(databasePath)!,
                SqliteNames.CorruptFolderPrefix + state.Since.ToString(SqliteNames.TimestampFormat, CultureInfo.InvariantCulture)
            );
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, SqliteNames.MemoryCopyFileName);
            logger.LogInformation("Writing what the caches hold into {Path}", path);

            var sessionFactory = services.GetRequiredService<DatabaseFactory>().SessionFactory;
            using var session = sessionFactory.OpenStatelessSession();
            var (tables, skipped) = CachedRepositoryTables.Build(sessionFactory, session.GetSessionImplementation(), services.GetServices<ICachedRepository>());
            var copy = SqliteMemoryCopy.Write(path, databasePath, state.ErrorCode, _schema, tables, skipped, cancellationToken);
            state.EmergencyCopyPath = copy.Path;
            logger.LogWarning(
                "Wrote the emergency copy of the database to {Path}: {Rows} rows in {Tables} tables; left out {Skipped}. The next start rebuilds the database from it.",
                copy.Path,
                copy.Tables.Values.Sum(table => table.RowCount),
                copy.Tables.Count,
                copy.Skipped.Count is 0 ? "nothing" : string.Join(", ", copy.Skipped.Select(entry => $"{entry.Table} ({entry.Reason})"))
            );
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The emergency copy of the database was stopped");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The emergency copy of the database could not be written");
        }
    }
}
