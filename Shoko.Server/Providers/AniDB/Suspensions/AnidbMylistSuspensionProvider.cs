using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Connectivity.Suspensions;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Server.Services.Mylist;

namespace Shoko.Server.Providers.AniDB.Suspensions;

/// <summary>
///   The MyList export of the AniDB HTTP API, suspended for a cooldown after
///   AniDB refused it, such as with <c>310 illegal input or access denied</c>.
///   Only the MyList export stops; the rest of the HTTP API goes on. Fed by
///   <see cref="MylistService"/>, which serves the cached MyList meanwhile, so
///   it holds no jobs.
/// </summary>
/// <param name="services">Resolves the MyList service to lift the suspension, which depends on this provider's reporter.</param>
public sealed class AnidbMylistSuspensionProvider(IServiceProvider services) : ISuspensionProvider
{
    /// <inheritdoc />
    public string Name => "AniDB MyList";

    /// <inheritdoc />
    public string? Description => "The MyList export of the AniDB HTTP API, used to sync the MyList.";

    /// <inheritdoc />
    public IReadOnlyList<Type> HeldProviderTypes => [];

    /// <summary>
    ///   Lifts the cooldown, so the next MyList fetch goes to AniDB again.
    /// </summary>
    /// <param name="kind">The kind of the suspension.</param>
    /// <param name="token">Cancels the lift.</param>
    /// <returns>A completed task.</returns>
    public Task Lift(SuspensionKind kind, CancellationToken token)
    {
        if (services.GetRequiredService<IMylistService>() is MylistService mylistService)
            mylistService.LiftHttpSuspension();
        return Task.CompletedTask;
    }
}
