using System;
using System.Threading;
using System.Threading.Tasks;
using NLog;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   Whether the core's SQLite database is healthy while the server runs.
///   Once a read or write finds the file corrupt, the database turns
///   read-only: reads keep working from the cached repositories, while every
///   write is refused with a <see cref="DatabaseReadOnlyException"/> before it
///   touches the file. Many callers change a cached entity in place before
///   saving it, so a refused save can leave a change in memory the file never
///   took: the cached repositories keep the keys of those entities, the
///   emergency copy keeps them apart so the file's version wins at the
///   rebuild where it can be read, and memory's where it cannot, and after an online repair they stay as they are in memory
///   until a restart reloads them.
/// </summary>
/// <remarks>
///   Unlike the database blocked state, nothing else stops: the web UI,
///   SignalR and the API keep answering. It is left by a restart, or by the
///   online repair when only indexes were broken. Corruption seen before the
///   server armed it, during start-up, is left to the start-up recovery.
/// </remarks>
public sealed class DatabaseHealth
{
    private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

    private readonly Lock _lock = new();

    private DatabaseReadOnlyState? _state;

    private volatile bool _isArmed;

    /// <summary>
    ///   The one instance, used by the repositories and the NHibernate
    ///   batcher, which are not built by the service container.
    /// </summary>
    public static DatabaseHealth Instance { get; } = new();

    /// <summary>
    ///   Whether corruption seen now turns the database read-only: once the
    ///   start-up has opened, checked and loaded the SQLite database.
    /// </summary>
    public bool IsArmed => _isArmed;

    /// <summary>
    ///   Whether the database is read-only.
    /// </summary>
    public bool IsReadOnly => Volatile.Read(ref _state) is not null;

    /// <summary>
    ///   Why the database is read-only, or <c>null</c> while it is not.
    /// </summary>
    public DatabaseReadOnlyState? State => Volatile.Read(ref _state);

    /// <summary>
    ///   Raised once the database turns read-only, off the failing call's
    ///   flow.
    /// </summary>
    public event EventHandler<DatabaseReadOnlyState>? ReadOnlyEntered;

    /// <summary>
    ///   Raised once the database is writable again, off the caller's flow.
    /// </summary>
    public event EventHandler<DatabaseReadOnlyState>? ReadOnlyLeft;

    /// <summary>
    ///   Arms or disarms the read-only state. Armed by the start-up once the
    ///   SQLite database is loaded; never armed for the other backends.
    /// </summary>
    /// <param name="armed">Whether to arm it.</param>
    internal void SetArmed(bool armed)
        => _isArmed = armed;

    /// <summary>
    ///   Refuses a write while the database is read-only.
    /// </summary>
    /// <exception cref="DatabaseReadOnlyException">The database is read-only.</exception>
    public void ThrowIfReadOnly()
    {
        if (IsReadOnly)
            throw new DatabaseReadOnlyException();
    }

    /// <summary>
    ///   Refuses a statement that writes while the database is read-only.
    /// </summary>
    /// <param name="statement">The statement's SQL.</param>
    /// <exception cref="DatabaseReadOnlyException">The statement writes and the database is read-only.</exception>
    public void ThrowIfWriteWhileReadOnly(string? statement)
    {
        if (IsReadOnly && !IsReadStatement(statement))
            throw new DatabaseReadOnlyException();
    }

    /// <summary>
    ///   Whether a statement only reads: a <c>SELECT</c>, a <c>WITH</c>
    ///   query, a <c>PRAGMA</c> or an <c>EXPLAIN</c>.
    /// </summary>
    /// <param name="statement">The statement's SQL.</param>
    /// <returns><c>true</c> if it only reads.</returns>
    internal static bool IsReadStatement(string? statement)
    {
        var text = (statement ?? string.Empty).AsSpan().TrimStart();
        while (text.StartsWith('('))
            text = text[1..].TrimStart();
        return text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("WITH", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///   Looks at a failure of the core's database: one that comes from a
    ///   corrupt file turns the database read-only, when armed.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="where">Where it was seen, for the log.</param>
    /// <param name="coreOnly">
    ///   Whether the failure may come from another database, such as a
    ///   plugin's or the queue's, and only counts when it is the core's.
    /// </param>
    /// <returns>
    ///   Whether the failure is a corruption of the core's database, or a
    ///   write refused because of one.
    /// </returns>
    public bool Report(Exception? exception, string where, bool coreOnly = false)
    {
        if (exception is null)
            return false;

        if (Contains<DatabaseReadOnlyException>(exception))
            return true;

        var found = coreOnly
            ? SqliteCorruption.TryGetCoreErrorCode(exception, out var errorCode)
            : SqliteCorruption.TryGetErrorCode(exception, out errorCode);
        if (!found)
            return false;

        if (!_isArmed)
            return true;

        Enter(errorCode, $"SQLite error {errorCode} ({DatabaseCorruptedException.DescribeErrorCode(errorCode)}) in {where}", exception);
        return true;
    }

    /// <summary>
    ///   Turns the database read-only, logging the first time at error level
    ///   and every later report at debug level.
    /// </summary>
    /// <param name="errorCode">The SQLite error code.</param>
    /// <param name="reason">Why.</param>
    /// <param name="exception">The failure, if any.</param>
    /// <returns><c>true</c> if the database turned read-only now.</returns>
    internal bool Enter(int errorCode, string reason, Exception? exception = null)
    {
        DatabaseReadOnlyState state;
        lock (_lock)
        {
            if (_state is not null)
            {
                _logger.Debug(exception, "The database is read-only; another corruption was seen: {Reason}", reason);
                return false;
            }

            state = new(errorCode, DateTime.UtcNow, reason);
            Volatile.Write(ref _state, state);
        }

        _logger.Error(
            exception,
            "The database file is corrupt ({Reason}). The database is read-only until the server restarts and recovers it: reads keep working from memory, writes are refused and the queue is held.",
            reason
        );
        var handlers = ReadOnlyEntered;
        if (handlers is not null)
            Task.Run(() => handlers.Invoke(this, state));
        return true;
    }

    /// <summary>
    ///   Makes the database writable again, after a repair.
    /// </summary>
    /// <param name="reason">Why it is writable again.</param>
    /// <returns><c>true</c> if it was read-only.</returns>
    internal bool Leave(string reason)
    {
        DatabaseReadOnlyState? state;
        lock (_lock)
        {
            state = _state;
            if (state is null)
                return false;
            Volatile.Write(ref _state, null);
        }

        _logger.Info("The database is writable again: {Reason}", reason);
        var handlers = ReadOnlyLeft;
        if (handlers is not null)
            Task.Run(() => handlers.Invoke(this, state));
        return true;
    }

    /// <summary>
    ///   Puts the state back as it was at start, for tests.
    /// </summary>
    internal void Reset()
    {
        lock (_lock)
        {
            Volatile.Write(ref _state, null);
            _isArmed = false;
        }
    }

    private static bool Contains<TException>(Exception exception) where TException : Exception
    {
        var depth = 0;
        for (Exception? current = exception; current is not null && depth++ < 64; current = current.InnerException)
        {
            if (current is TException)
                return true;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (Contains<TException>(inner))
                        return true;
                }
            }
        }

        return false;
    }
}
