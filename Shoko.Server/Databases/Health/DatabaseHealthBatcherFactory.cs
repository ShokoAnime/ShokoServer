using NHibernate;
using NHibernate.AdoNet;
using NHibernate.Engine;

namespace Shoko.Server.Databases.Health;

/// <summary>
///   Creates the <see cref="DatabaseHealthBatcher"/> of a session.
/// </summary>
internal sealed class DatabaseHealthBatcherFactory : IBatcherFactory
{
    public IBatcher CreateBatcher(ConnectionManager connectionManager, IInterceptor interceptor)
        => new DatabaseHealthBatcher(connectionManager, interceptor);
}
