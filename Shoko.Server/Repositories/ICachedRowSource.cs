using System;
using System.Collections.Generic;

namespace Shoko.Server.Repositories;

/// <summary>
///   A cached repository whose cache holds every row of one mapped entity,
///   as the emergency copy of a corrupt database reads them.
/// </summary>
public interface ICachedRowSource
{
    /// <summary>
    ///   The mapped entity the cache holds.
    /// </summary>
    Type EntityType { get; }

    /// <summary>
    ///   Every row in the cache, or none before it is loaded.
    /// </summary>
    /// <returns>The rows.</returns>
    IReadOnlyList<object> GetCachedRows();
}
