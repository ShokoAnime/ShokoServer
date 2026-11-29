using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.QueueProcessor.Abstractions;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   Acts on the database turning read-only: holds every worker pool of the
///   queue, as every job may write, and releases the pools it held once the
///   database is writable again.
/// </summary>
/// <remarks>
///   The pools it holds are its own: they are kept out of the holds saved in
///   the settings, so a restart, which recovers the file, starts the queue as
///   the admin left it.
/// </remarks>
/// <param name="logger">The logger.</param>
/// <param name="scheduler">The queue.</param>
public sealed class DatabaseHealthMonitor(ILogger<DatabaseHealthMonitor> logger, IQueueScheduler scheduler) : IHostedService
{
    private readonly Lock _lock = new();

    private readonly HashSet<string> _heldPools = new(StringComparer.OrdinalIgnoreCase);

    private readonly DatabaseHealth _health = DatabaseHealth.Instance;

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

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _health.ReadOnlyEntered += OnReadOnlyEntered;
        _health.ReadOnlyLeft += OnReadOnlyLeft;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _health.ReadOnlyEntered -= OnReadOnlyEntered;
        _health.ReadOnlyLeft -= OnReadOnlyLeft;
        return Task.CompletedTask;
    }

    private void OnReadOnlyEntered(object? sender, DatabaseReadOnlyState state)
    {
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
}
