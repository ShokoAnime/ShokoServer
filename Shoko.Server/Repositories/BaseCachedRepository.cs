using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using NHibernate;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Server.Databases;
using Shoko.Server.Databases.Health;
using Shoko.Server.Exceptions;
using Shoko.Server.Models;
using Shoko.Server.Repositories.NHibernate;
using Shoko.Server.Services;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry.Database;
using Shoko.Server.Utilities;

#pragma warning disable CS0618
namespace Shoko.Server.Repositories;

/// <remarks>
///   While <see cref="DatabaseHealth"/> holds the database read-only, every
///   save and delete is refused with a <see cref="DatabaseReadOnlyException"/>
///   before it touches the file or the cache.
/// </remarks>
// ReSharper disable once InconsistentNaming
public abstract class BaseCachedRepository<T, S>(DatabaseFactory databaseFactory) : BaseRepository, ICachedRepository, ICachedRowSource, IRepository<T, S>
    where T : class, new()
    where S : notnull
{
    protected readonly DatabaseFactory _databaseFactory = databaseFactory;

    // A hack to not have to pass the system service to every cached repository.
    protected SystemService SystemService => field ??= ISystemService.StaticServices.GetRequiredService<SystemService>();

    private PocoCache<S, T>? _cache;

    /// <summary>
    ///   The rows, loaded by <see cref="Populate(bool, CancellationToken)"/> during start-up.
    /// </summary>
    /// <exception cref="DatabaseNotReadyException">Read before the rows are loaded.</exception>
    public PocoCache<S, T> Cache
    {
        get => _cache ?? throw NotReady();
        set => _cache = value;
    }

    /// <summary>
    ///   Whether the rows are loaded.
    /// </summary>
    public bool IsPopulated => _cache is not null;

    /// <summary>
    ///   An index built by <see cref="PopulateIndexes"/>, for reading it.
    /// </summary>
    /// <param name="index">The index field.</param>
    /// <returns>The index.</returns>
    /// <exception cref="DatabaseNotReadyException">Read before the rows are loaded.</exception>
    protected TIndex Ready<TIndex>(TIndex? index) where TIndex : class
        => index ?? throw NotReady();

    private static DatabaseNotReadyException NotReady()
        => new($"The {typeof(T).Name} rows are not loaded yet; wait for the server to start.");

    /// <summary>
    ///   Runs before an entity is deleted.
    /// </summary>
    protected virtual void OnBeginDelete(T obj)
    {
    }

    /// <summary>
    ///   Runs inside the delete transaction, before the entity itself is deleted.
    /// </summary>
    protected virtual void OnDeleteWithOpenTransaction(ISession session, T obj)
    {
    }

    /// <summary>
    ///   Runs after an entity is deleted.
    /// </summary>
    protected virtual void OnEndDelete(T obj)
    {
    }

    /// <summary>
    ///   Runs before an entity is saved.
    /// </summary>
    protected virtual void OnBeginSave(T obj)
    {
    }

    /// <summary>
    ///   Runs inside the save transaction, after the entity itself is saved.
    /// </summary>
    protected virtual void OnSaveWithOpenTransaction(ISessionWrapper session, T obj)
    {
    }

    /// <summary>
    ///   Runs after an entity is saved.
    /// </summary>
    protected virtual void OnEndSave(T obj)
    {
    }

    /// <summary>
    ///   The entries whose texts the text manager works out again once an
    ///   entity is saved or removed, told after every change to the cache.
    /// </summary>
    /// <remarks>
    ///   What was worked out from an entry, as a Shoko series from its AniDB
    ///   anime, is worked out again with it.
    /// </remarks>
    /// <param name="entity">The entity saved or removed.</param>
    /// <param name="removed">Whether the entity was removed.</param>
    /// <returns>The entity's own ID when it is an <see cref="IMetadata"/>, else none.</returns>
    protected virtual IEnumerable<MetadataGuid> TextEntriesOf(T entity, bool removed)
        => entity is IMetadata metadata ? [metadata.ID] : [];

    public virtual void Populate(ISessionWrapper session, bool displayName = true, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        if (displayName)
        {
            SystemService.StartupMessage = $"Database Cache - Caching  - {typeof(T).Name}...";
        }

        var span = DatabaseTelemetry.StartRepositorySpan("populate", typeof(T).Name);
        try
        {
            // This is only called from main thread, so we don't need to lock
            var settings = ISettingsProvider.Instance.GetSettings();
            var rows = session.CreateCriteria(typeof(T)).SetTimeout(settings.CachingDatabaseTimeout).List<T>();
            Cache = new PocoCache<S, T>(rows, SelectKey);
            PopulateIndexes();
            DatabaseTelemetry.FinishRepositorySpan(span, count: rows.Count);
        }
        catch (Exception failure)
        {
            DatabaseTelemetry.FinishRepositorySpan(span, failure);
            DatabaseHealth.Instance.Report(failure, $"the {typeof(T).Name} repository");
            throw;
        }
    }

    public virtual void Populate(bool displayName = true, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        using var session = _databaseFactory.SessionFactory.OpenSession();
        Populate(session.Wrap(), displayName, cancellationToken);
    }

    /// <inheritdoc />
    Type ICachedRowSource.EntityType => typeof(T);

    /// <inheritdoc />
    IReadOnlyList<object> ICachedRowSource.GetCachedRows()
        => _cache is null ? [] : _cache.GetAll();

    public void ClearCache()
    {
        Cache.Clear();
    }

    // ReSharper disable once InconsistentNaming
    public virtual T? GetByID(S id)
    {
        if (Equals(default(S), id)) throw new InvalidStateException($"Trying to lookup a {typeof(T).Name} by an ID of 0");
        return GetByIDUnsafe(id);
    }

    public T? GetByID(ISession session, S id)
    {
        return GetByID(id);
    }

    public T? GetByID(ISessionWrapper session, S id)
    {
        return GetByID(id);
    }

    public virtual IReadOnlyList<T> GetAll()
    {
        return GetAllUnsafe();
    }

    public IReadOnlyList<T> GetAll(int maxLimit)
    {
        return GetAllUnsafe(maxLimit);
    }

    public IReadOnlyList<T> GetAll(ISession session)
    {
        return GetAll();
    }

    public IReadOnlyList<T> GetAll(ISessionWrapper session)
    {
        return GetAll();
    }

    public virtual void Delete(S id)
    {
        // Deliberately not null-guarded; overrides may throw on a missing entity, as they did before.
        Delete(GetByID(id)!);
    }

    public virtual void Delete(T cr)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (cr == null)
        {
            return;
        }

        var span = DatabaseTelemetry.StartRepositorySpan("delete", typeof(T).Name, 1);
        try
        {
            OnBeginDelete(cr);
            DeleteFromDatabaseUnsafe(cr);
            CacheRemoved(cr);
            OnEndDelete(cr);
            DatabaseTelemetry.FinishRepositorySpan(span);
        }
        catch (Exception failure)
        {
            DatabaseTelemetry.FinishRepositorySpan(span, failure);
            DatabaseHealth.Instance.Report(failure, $"the {typeof(T).Name} repository");
            throw;
        }
    }

    protected void DeleteFromCache(T cr)
    {
        CacheRemoved(cr);
    }

    protected void UpdateCache(T cr)
    {
        CacheSaved(cr);
    }

    public virtual void Delete(IReadOnlyCollection<T> objs)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (objs.Count == 0)
        {
            return;
        }

        var span = DatabaseTelemetry.StartRepositorySpan("delete", typeof(T).Name, objs.Count);
        try
        {
            foreach (var cr in objs)
            {
                OnBeginDelete(cr);
            }

            DeleteFromDatabaseUnsafe(objs);

            foreach (var cr in objs)
            {
                CacheRemoved(cr);
            }

            foreach (var cr in objs)
            {
                OnEndDelete(cr);
            }

            DatabaseTelemetry.FinishRepositorySpan(span);
        }
        catch (Exception failure)
        {
            DatabaseTelemetry.FinishRepositorySpan(span, failure);
            DatabaseHealth.Instance.Report(failure, $"the {typeof(T).Name} repository");
            throw;
        }
    }

    //This function does not run OnBeginDelete and OnEndDelete
    public virtual void DeleteWithOpenTransaction(ISession session, T cr)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (cr == null)
        {
            return;
        }

        OnDeleteWithOpenTransaction(session, cr);
        session.Delete(cr);
        CacheRemoved(cr);
    }

    //This function does not run OnBeginDelete and OnEndDelete
    public void DeleteWithOpenTransaction(ISession session, IReadOnlyList<T> objs)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (objs.Count == 0) return;

        foreach (var cr in objs)
        {
            OnDeleteWithOpenTransaction(session, cr);
            session.Delete(cr);
        }

        foreach (var obj in objs)
            CacheRemoved(obj);
    }

    public virtual void Save(T obj)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        var span = DatabaseTelemetry.StartRepositorySpan("save", typeof(T).Name, 1);
        try
        {
            OnBeginSave(obj);

            using (var session = _databaseFactory.SessionFactory.OpenSession())
            using (var transaction = session.BeginTransaction())
            {
                session.SaveOrUpdate(obj);
                OnSaveWithOpenTransaction(session.Wrap(), obj);
                transaction.Commit();

                CacheSaved(obj);
                OnEndSave(obj);
            }

            DatabaseTelemetry.FinishRepositorySpan(span);
        }
        catch (Exception failure)
        {
            DatabaseTelemetry.FinishRepositorySpan(span, failure);
            DatabaseHealth.Instance.Report(failure, $"the {typeof(T).Name} repository");
            throw;
        }
    }

    public virtual void Save(IReadOnlyCollection<T> objs)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (objs.Count == 0)
        {
            return;
        }

        var span = DatabaseTelemetry.StartRepositorySpan("save", typeof(T).Name, objs.Count);
        try
        {
            foreach (var obj in objs)
            {
                OnBeginSave(obj);
            }

            using (var session = _databaseFactory.SessionFactory.OpenSession())
            using (var transaction = session.BeginTransaction())
            {
                var wrapper = session.Wrap();
                foreach (var obj in objs)
                {
                    session.SaveOrUpdate(obj);
                    OnSaveWithOpenTransaction(wrapper, obj);
                }
                transaction.Commit();

                foreach (var obj in objs)
                {
                    CacheSaved(obj);
                }

                foreach (var obj in objs)
                {
                    OnEndSave(obj);
                }
            }

            DatabaseTelemetry.FinishRepositorySpan(span);
        }
        catch (Exception failure)
        {
            DatabaseTelemetry.FinishRepositorySpan(span, failure);
            DatabaseHealth.Instance.Report(failure, $"the {typeof(T).Name} repository");
            throw;
        }
    }

    //This function does not run OnBeginDelete and OnEndDelete
    public virtual void SaveWithOpenTransaction(ISessionWrapper session, T obj)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (Equals(SelectKey(obj), default(S)))
        {
            session.Insert(obj);
        }
        else
        {
            session.Update(obj);
        }

        OnSaveWithOpenTransaction(session, obj);
        CacheSaved(obj);
    }

    //This function does not run OnBeginDelete and OnEndDelete
    public virtual void SaveWithOpenTransaction(ISession session, T obj)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        session.SaveOrUpdate(obj);
        OnSaveWithOpenTransaction(session.Wrap(), obj);
        CacheSaved(obj);
    }

    //This function does not run OnBeginDelete and OnEndDelete
    public void SaveWithOpenTransaction(ISession session, List<T> objs)
    {
        DatabaseHealth.Instance.ThrowIfReadOnly();
        if (objs.Count == 0)
        {
            return;
        }

        foreach (var obj in objs)
        {
            session.SaveOrUpdate(obj);
        }

        foreach (var obj in objs)
        {
            OnSaveWithOpenTransaction(session.Wrap(), obj);
        }

        foreach (var obj in objs)
        {
            CacheSaved(obj);
        }
    }

    #region Texts

    /// <summary>
    ///   Puts a saved entity in the cache and tells the text manager.
    /// </summary>
    /// <param name="entity">The entity saved.</param>
    private void CacheSaved(T entity)
    {
        UpdateCacheUnsafe(entity);
        ForgetTexts(entity, false);
    }

    /// <summary>
    ///   Takes a removed entity out of the cache and tells the text manager.
    /// </summary>
    /// <param name="entity">The entity removed.</param>
    private void CacheRemoved(T entity)
    {
        DeleteFromCacheUnsafe(entity);
        ForgetTexts(entity, true);
    }

    /// <summary>
    ///   Tells the text manager in use, if any, which entries a save or
    ///   removal changed.
    /// </summary>
    /// <param name="entity">The entity saved or removed.</param>
    /// <param name="removed">Whether the entity was removed.</param>
    private void ForgetTexts(T entity, bool removed)
    {
        if (TextAccess.Current is null)
            return;

        foreach (var entry in TextEntriesOf(entity, removed))
            TextAccess.Forget(entry);
    }

    #endregion

    #region Unsafe

    public virtual void ClearCacheUnsafe()
    {
        Cache.Clear();
    }

    protected virtual T? GetByIDUnsafe(S id)
    {
        return Cache.Get(id);
    }

    protected virtual IReadOnlyList<T> GetAllUnsafe()
    {
        return Cache.GetAll();
    }

    protected virtual IReadOnlyList<T> GetAllUnsafe(int maxLimit)
    {
        return Cache.GetAll().Take(maxLimit).ToList();
    }

    protected virtual void UpdateCacheUnsafe(T cr)
    {
        Cache.Update(cr);
    }

    protected virtual void DeleteFromCacheUnsafe(T cr)
    {
        Cache.Remove(cr);
    }

    private void DeleteFromDatabaseUnsafe(T cr)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        using var transaction = session.BeginTransaction();
        OnDeleteWithOpenTransaction(session, cr);
        session.Delete(cr);
        transaction.Commit();
    }

    private void DeleteFromDatabaseUnsafe(IReadOnlyCollection<T> objs)
    {
        using var session = _databaseFactory.SessionFactory.OpenSession();
        using var transaction = session.BeginTransaction();

        foreach (var cr in objs)
        {
            OnDeleteWithOpenTransaction(session, cr);
            session.Delete(cr);
        }

        transaction.Commit();
    }

    #endregion

    #region abstract

    public virtual void PopulateIndexes() { }

    public virtual void RegenerateDb() { }

    public virtual void PostProcess() { }

    protected abstract S SelectKey(T entity);

    #endregion
}
