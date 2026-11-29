using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;
using NHibernate;
using NHibernate.Engine;
using NHibernate.Persister.Entity;
using Shoko.Server.Repositories;

namespace Shoko.Server.Databases.Recovery;

/// <summary>
///   Turns what the cached repositories hold into tables for the emergency
///   copy, with the table and column names, and each value as written to the
///   database, taken from NHibernate's mapping rather than written per table.
/// </summary>
public static class CachedRepositoryTables
{
    /// <summary>
    ///   Builds the tables.
    /// </summary>
    /// <param name="sessionFactory">The session factory of the core's database, for its mapping.</param>
    /// <param name="session">A session of it, which the mapped types write values through; it never reads.</param>
    /// <param name="repositories">The cached repositories.</param>
    /// <returns>The tables, and the repositories that could not be mapped reliably, and why.</returns>
    public static (List<MemoryTable> Tables, List<(string Table, string Reason)> Skipped) Build(
        ISessionFactory sessionFactory,
        ISessionImplementor session,
        IEnumerable<ICachedRepository> repositories
    )
    {
        var tables = new List<MemoryTable>();
        var skipped = new List<(string, string)>();
        var persisters = new List<(Type Type, AbstractEntityPersister Persister)>();
        foreach (var repository in repositories)
        {
            if (repository is not ICachedRowSource source)
            {
                skipped.Add((repository.GetType().Name, "its cache holds no mapped rows"));
                continue;
            }

            if (sessionFactory.GetClassMetadata(source.EntityType) is not AbstractEntityPersister persister)
            {
                skipped.Add((source.EntityType.Name, "it has no mapping"));
                continue;
            }

            persisters.Add((source.EntityType, persister));
            if (Map(persister, source, session) is { } table)
                tables.Add(table);
            else
                skipped.Add((Unquote(persister.TableName), Reason(persister)));
        }

        // Two entities sharing a table cannot both be its rows.
        var shared = persisters.GroupBy(entry => Unquote(entry.Persister.TableName), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in shared)
            skipped.Add((name, "more than one cached entity maps to it"));
        tables.RemoveAll(table => shared.Contains(table.Name));
        return (tables, skipped);
    }

    private static string Reason(AbstractEntityPersister persister)
        => persister.IsInherited || persister.EntityMetamodel.HasSubclasses
            ? "it maps an entity hierarchy"
            : persister.IsMultiTable
                ? "it spans more than one table"
                : "a column of it is a formula or repeats";

    /// <summary>
    ///   Maps one cached entity onto its table.
    /// </summary>
    /// <returns>The table, or <c>null</c> when it cannot be mapped reliably.</returns>
    private static MemoryTable? Map(AbstractEntityPersister persister, ICachedRowSource source, ISessionImplementor session)
    {
        if (persister.IsInherited || persister.EntityMetamodel.HasSubclasses || persister.IsMultiTable)
            return null;

        var columns = new List<string>(persister.IdentifierColumnNames);
        var keyColumns = columns.ToList();
        var properties = new List<int>();
        var insertable = persister.PropertyInsertability;
        for (var index = 0; index < persister.PropertyNames.Length; index++)
        {
            var type = persister.PropertyTypes[index];
            if (!insertable[index] || type.IsCollectionType)
                continue;

            var names = persister.GetPropertyColumnNames(index);
            if (names.Length is 0)
                continue;
            if (names.Any(name => name is null))
                return null;

            properties.Add(index);
            columns.AddRange(names);
        }

        var unquoted = columns.Select(Unquote).ToList();
        if (unquoted.Distinct(StringComparer.OrdinalIgnoreCase).Count() != unquoted.Count)
            return null;

        var identifierType = persister.IdentifierType;
        var types = persister.PropertyTypes;
        var spans = properties.Select(index => types[index].GetColumnSpan(session.Factory)).ToArray();

        // A row whose save was refused may hold changes the file never took; the file's version of it wins, and memory's is kept apart as a fallback.
        var rows = source.GetCachedRows();
        var leftOut = new List<string>();
        var leftOutRows = new List<object>();
        if (source.RefusedKeys is { Count: > 0 } refusedKeys)
        {
            // Compared as text, as the repository's key and the mapped identifier need not be one type.
            var refused = refusedKeys.Select(key => Convert.ToString(key, CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
            rows = [.. rows.Where(row =>
            {
                if (Convert.ToString(persister.GetIdentifier(row), CultureInfo.InvariantCulture) is not { } identifier || !refused.Contains(identifier))
                    return true;
                leftOut.Add(identifier);
                leftOutRows.Add(row);
                return false;
            })];
        }

        return new(
            Unquote(persister.TableName),
            unquoted,
            [.. keyColumns.Select(Unquote)],
            rows,
            (row, command) =>
            {
                identifierType.NullSafeSet(command, persister.GetIdentifier(row), 0, session);
                var values = persister.GetPropertyValues(row);
                var position = keyColumns.Count;
                for (var index = 0; index < properties.Count; index++)
                {
                    var property = properties[index];
                    types[property].NullSafeSet(command, values[property], position, session);
                    position += spans[index];
                }

                foreach (SqliteParameter parameter in command.Parameters)
                    parameter.Value ??= DBNull.Value;
            },
            leftOut,
            leftOutRows
        );
    }

    private static string Unquote(string name)
        => name.Trim('[', ']', '`', '"');
}
