using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.User;
using Shoko.Server.Repositories.Cached.Metadata.Text;

namespace Shoko.Server.Services;

/// <summary>
///   Gathers the entries whose texts a flow wrote, and hands them on once the
///   flow's batch ends, so each entry is told as updated once however many
///   writes changed it.
/// </summary>
/// <remarks>
///   Every text write in a batch's flow joins it, and a batch begun inside an
///   open one joins the outer one, which hands the entries on once it is
///   disposed. A write outside any batch is handed on alone, at once. Ending a
///   batch ends it for every copy of the flow, so a task begun meanwhile hands
///   its later writes on apart.
/// </remarks>
/// <param name="logger">Optional. Where a handler's failure is logged.</param>
public class MetadataUpdateBatch(ILogger<MetadataUpdateBatch>? logger = null)
{
    #region Fields

    /// <summary>
    ///   The batch of the current flow, if one was begun.
    /// </summary>
    private readonly AsyncLocal<Batch?> _batch = new();

    /// <summary>
    ///   Where a handler's failure is logged.
    /// </summary>
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    #endregion

    #region Events

    /// <summary>
    ///   Raised once per batch whose writes changed any entry's texts, and
    ///   once per write made outside one, with one update per entry, for the
    ///   actor the batch was begun for.
    /// </summary>
    internal event EventHandler<IReadOnlyList<MetadataEntryUpdate>>? Updated;

    #endregion

    #region Scopes

    /// <summary>
    ///   Begins a batch, whose writes are handed on together once it is
    ///   disposed.
    /// </summary>
    /// <returns>
    ///   The batch, or a scope that does nothing when the flow is in one
    ///   already that it joins.
    /// </returns>
    public IDisposable Begin()
    {
        if (_batch.Value is { IsOpen: true })
            return Scope.None;

        var batch = new Batch(this, ActorContext.CurrentActor);
        _batch.Value = batch;
        return batch;
    }

    /// <summary>
    ///   Whether the current flow is in an open batch.
    /// </summary>
    internal bool IsOpen
        => _batch.Value is { IsOpen: true };

    #endregion

    #region Recording

    /// <summary>
    ///   Records what one text write changed, handing it on at once when no
    ///   batch is open.
    /// </summary>
    /// <param name="changes">What the write changed, per entry.</param>
    internal void Record(IReadOnlyList<TextEntityChange> changes)
    {
        if (changes.Count is 0)
            return;

        if (_batch.Value is { } batch && batch.TryAdd(changes))
            return;

        var pending = new Pending();
        pending.Add(changes);
        Raise(pending, ActorContext.CurrentActor);
    }

    /// <summary>
    ///   Marks entries whose update the caller raised itself in the open
    ///   batch, such as a refresh telling of what it saved, so the batch does
    ///   not tell of them again. Does nothing outside a batch.
    /// </summary>
    /// <param name="entries">The entries.</param>
    internal void Cover(IEnumerable<MetadataGuid> entries)
        => _batch.Value?.TryCover(entries);

    /// <summary>
    ///   Raises the event for what a batch changed, if anything did, as the
    ///   actor the batch was begun for.
    /// </summary>
    /// <param name="pending">What the batch changed.</param>
    /// <param name="actor">Who made the changes, or <c>null</c> for the system.</param>
    private void Raise(Pending pending, ApiToken? actor)
    {
        var handlers = Updated;
        if (handlers is null)
            return;

        var updates = pending.ToUpdates();
        if (updates.Count is 0)
            return;

        using var scope = ActorContext.Begin(actor);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<IReadOnlyList<MetadataEntryUpdate>>>())
        {
            try
            {
                handler(this, updates);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A handler of the metadata update event failed.");
            }
        }
    }

    #endregion

    #region Nested types

    /// <summary>
    ///   One entry whose texts a batch changed.
    /// </summary>
    /// <param name="EntityID">The entry.</param>
    /// <param name="Kinds">Which kinds of text changed.</param>
    /// <param name="Sources">The sources whose texts changed.</param>
    internal sealed record MetadataEntryUpdate(MetadataGuid EntityID, IReadOnlySet<TextKind> Kinds, IReadOnlySet<MetadataSource> Sources);

    /// <summary>
    ///   What the writes of a batch changed, merged per entry.
    /// </summary>
    private sealed class Pending
    {
        private readonly Dictionary<MetadataGuid, Entry> _entries = [];

        private readonly HashSet<MetadataGuid> _covered = [];

        /// <summary>
        ///   Merges what a write changed.
        /// </summary>
        /// <param name="changes">What the write changed, per entry.</param>
        public void Add(IReadOnlyList<TextEntityChange> changes)
        {
            foreach (var change in changes)
            {
                if (!_entries.TryGetValue(change.EntityID, out var entry))
                    _entries[change.EntityID] = entry = new();

                entry.Kinds.UnionWith(change.Kinds);
                entry.Sources.UnionWith(change.Sources);
                foreach (var (key, rowChange) in change.Rows)
                {
                    if (Merge(entry.Rows.TryGetValue(key, out var earlier) ? earlier : null, rowChange) is { } merged)
                        entry.Rows[key] = merged;
                    else
                        entry.Rows.Remove(key);
                }
            }
        }

        /// <summary>
        ///   Marks entries the caller told of itself.
        /// </summary>
        /// <param name="entries">The entries.</param>
        public void Cover(IEnumerable<MetadataGuid> entries)
            => _covered.UnionWith(entries);

        /// <summary>
        ///   The entries left changed, in the order first written, leaving
        ///   out those whose texts ended as they began and those the caller
        ///   told of itself.
        /// </summary>
        /// <returns>One update per entry.</returns>
        public IReadOnlyList<MetadataEntryUpdate> ToUpdates()
            => [
                .. _entries
                    .Where(pair => pair.Value.Rows.Count is not 0 && !_covered.Contains(pair.Key))
                    .Select(pair => new MetadataEntryUpdate(pair.Key, pair.Value.Kinds, pair.Value.Sources)),
            ];

        /// <summary>
        ///   What became of a text over two writes: added then changed stays
        ///   added, anything then removed is removed, and added then removed
        ///   is nothing at all.
        /// </summary>
        /// <param name="earlier">What the earlier writes did, or <c>null</c> for nothing.</param>
        /// <param name="later">What the later write did.</param>
        /// <returns>What the writes did together, or <c>null</c> for nothing.</returns>
        internal static TextRowChange? Merge(TextRowChange? earlier, TextRowChange later)
            => (earlier, later) switch
            {
                (null, _) => later,
                (TextRowChange.Added, TextRowChange.Removed) => null,
                (TextRowChange.Added, _) => TextRowChange.Added,
                (_, TextRowChange.Removed) => TextRowChange.Removed,
                _ => TextRowChange.Updated,
            };

        /// <summary>
        ///   What the writes changed on one entry.
        /// </summary>
        private sealed class Entry
        {
            public readonly HashSet<TextKind> Kinds = [];

            public readonly HashSet<MetadataSource> Sources = [];

            public readonly Dictionary<(TextKind, int), TextRowChange> Rows = [];
        }
    }

    /// <summary>
    ///   The writes of one batch, handed on once it ends.
    /// </summary>
    /// <param name="updates">What it hands its writes on through.</param>
    /// <param name="actor">
    ///   Who the batch runs for, taken when it is begun, so the updates are
    ///   told for them even if it ends after their request did.
    /// </param>
    private sealed class Batch(MetadataUpdateBatch updates, ApiToken? actor) : IDisposable
    {
        private readonly Pending _pending = new();

        /// <summary>
        ///   Whether writes still join it.
        /// </summary>
        public bool IsOpen { get; private set; } = true;

        /// <summary>
        ///   Adds what a write changed, unless the batch has ended.
        /// </summary>
        /// <param name="changes">What the write changed, per entry.</param>
        /// <returns><c>true</c> when it was added.</returns>
        public bool TryAdd(IReadOnlyList<TextEntityChange> changes)
        {
            lock (_pending)
            {
                if (!IsOpen)
                    return false;

                _pending.Add(changes);
                return true;
            }
        }

        /// <summary>
        ///   Marks entries the caller told of itself, unless the batch has
        ///   ended.
        /// </summary>
        /// <param name="entries">The entries.</param>
        public void TryCover(IEnumerable<MetadataGuid> entries)
        {
            lock (_pending)
            {
                if (IsOpen)
                    _pending.Cover(entries);
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_pending)
            {
                if (!IsOpen)
                    return;

                IsOpen = false;
            }

            if (updates._batch.Value == this)
                updates._batch.Value = null;
            updates.Raise(_pending, actor);
        }
    }

    /// <summary>
    ///   A scope that does nothing, for a batch joining the open one.
    /// </summary>
    private sealed class Scope : IDisposable
    {
        /// <summary>
        ///   The scope.
        /// </summary>
        public static readonly Scope None = new();

        /// <inheritdoc />
        public void Dispose()
        {
        }
    }

    #endregion
}
