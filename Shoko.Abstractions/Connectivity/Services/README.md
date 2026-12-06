# Connectivity

`IConnectivityService` answers one question: can this machine reach the internet
right now? It is not an extension point (`IConnectivityMonitor` is a data shape:
a name, a URL and a request method). Inject it:

```csharp
public class MyJob(IConnectivityService connectivityService) { }
```

---

## Most plugins should not call it

Mark a queue job `[NetworkRequired]` instead: the queue holds it back until
`NetworkAvailability` reaches `LocalOnly` or better, so it never takes a
worker slot just to bail. Read the service yourself only for work outside the
queue: a timer of your own, a controller, an event handler.

---

## The availability ladder

`NetworkAvailability` is ordered, which is the point. Compare with `>=` rather
than matching each member.

| Value | Meaning |
|---|---|
| `NoInterfaces` | No network interfaces at all. |
| `NoGateways` | Interfaces, but no usable local gateway. |
| `LocalOnly` | A gateway was found. The LAN works; no WAN request was made to prove more. |
| `PartialInternet` | Some of the configured WAN monitors answered. |
| `Internet` | All of them did. |

The server ships **no** WAN monitors: by default its verdict never claims more
than `LocalOnly`, and it opens no connection for status. `PartialInternet` and
`Internet` only ever appear once the admin has added monitors.

`LocalOnly` is the threshold core uses: a gateway is the strongest answer the
default posture can give. Treat it the same way. Work that must reach a
specific service should gate on that service's own state (suspensions,
`ProviderAvailability`) rather than on this verdict.

```csharp
if (connectivityService.NetworkAvailability < NetworkAvailability.LocalOnly)
    return;
```

---

## Reading and reacting

| Member | Notes |
|---|---|
| `NetworkAvailability` | The last known state. A cached value, not a live probe. |
| `LastChangedAt` | When it last changed. Local time, not UTC. |
| `CheckAvailability()` | Re-measures now and returns the updated state. |
| `NetworkAvailabilityChanged` | Fires only on an actual change, carrying the new value and the timestamp. |

The state is measured once at startup, and again whenever the OS reports a
change to any interface or address (`NetworkChange.NetworkAddressChanged`).
Between those the property is the last answer. An admin can also ask for a
re-measure through the connectivity check route.

`CheckAvailability()` reads the local interfaces, which is free, and only
makes HTTP requests, five seconds' timeout each, when monitors are
configured. It never throws: a failure is logged and the last answer is kept.

`NetworkAvailabilityChanged` is dispatched on a background task, with **`sender`
`null`**, and only on transitions. Read `NetworkAvailability` once when you
subscribe rather than waiting for an initial event:

```csharp
public MyService(IConnectivityService connectivityService)
{
    _isOnline = connectivityService.NetworkAvailability >= NetworkAvailability.LocalOnly;
    connectivityService.NetworkAvailabilityChanged += (_, e)
        => _isOnline = e.NetworkAvailability >= NetworkAvailability.LocalOnly;
}
```

---

## Monitor definitions

The WAN check requests a list of endpoints. **The list is empty by default**:
the server ships none, so a default install makes no connection for status.
An admin who wants a WAN verdict sets their own in
`Connectivity.MonitorDefinitions` of the server settings file, ideally
endpoints of their own infrastructure; the verdict then says
`PartialInternet` or `Internet` depending on how many answer. There is no API
or web UI for monitors yet; the service methods below exist for plugin code
that knows it needs one.

`GetMonitorDefinitions()` lists them, `AddMonitorDefinition(MonitorDefinitionData)`
adds one and `RemoveMonitorDefinition(name)` removes one by name,
case-insensitively; both persist the list to the server settings.

A plugin may add a monitor when nothing proves its own service is reachable,
but:

- **It changes a global, user-visible setting** that survives your plugin being
  uninstalled. Remove it when you no longer need it.
- **It makes every check slower** for everyone.
- **`AddMonitorDefinition` throws `ArgumentException`** on a blank name or
  address, a duplicate name, or an address that is not an absolute URI.
  `RemoveMonitorDefinition` returns `false` when there was nothing to remove.

Use `HEAD` (`ConnectivityCheckType.Head`) where the endpoint supports it.

---

## Suspensions

A service you talk to may refuse work for a while: it rate limits you, bans
you, answers with server errors, or rejects your key. Say so through the
suspension contract, in `Connectivity/Suspensions/`, and the core holds back
the metadata, release, relocation and airing schedule providers you name
(their queued jobs wait, and the release and relocation services refuse to use
them directly, see `ProviderAvailability`), shows the status to clients and
lets an admin lift what can be lifted. `ISuspensionService.GetHolding` lists
the suspensions holding a provider type back.

Export one `ISuspensionProvider` per status (a service with two channels that
are limited on their own exports two):

```csharp
public sealed class MyServiceSuspensionProvider : ISuspensionProvider
{
    public string Name => "My Service";

    public string? Description => null;

    public IReadOnlyList<Type> HeldProviderTypes => [typeof(MyMetadataProvider)];

    public Task Lift(SuspensionKind kind, CancellationToken token) => Task.CompletedTask;
}
```

Report through `ISuspensionReporter<TProvider>`, injected wherever the
knowledge lives, such as your rate limiter:

```csharp
public class MyRateLimiter(ISuspensionReporter<MyServiceSuspensionProvider> reporter)
{
    public void OnTooManyRequests(TimeSpan retryAfter)
        => reporter.Suspend(SuspensionKind.RateLimited, resumesAt: DateTime.UtcNow + retryAfter);
}
```

| Member | Notes |
|---|---|
| `Suspend(kind, reason, resumesAt, isLiftable)` | One suspension per kind. Reporting a kind again updates its reason, end and liftability, and keeps `RaisedAt`. An end already in the past is ignored. |
| `Resume(kind)`, `ResumeAll()` | End what you reported, as soon as you know it is over. |
| `Current` | Your status as the core keeps it. |

- **Ends.** With a `resumesAt` the core clears the suspension once it passes,
  so you never need a timer of your own. Without one it lasts until you
  resume it or an admin lifts it.
- **Reasons.** Leave `reason` `null` unless the service told you something a
  client could not word from the kind. The core adds no text of its own.
- **Lifting.** Only a suspension reported with `isLiftable: true` can be
  lifted. The core calls your `Lift`, then removes it.
- **Timing.** Every reporter member throws `InvalidOperationException` until
  the providers are registered at start-up, and for a provider type that was
  not loaded.

`ISuspensionService` reads it all back: `GetAll`, `Get(providerID)`,
`GetForSource(source)` (the statuses holding a source's metadata providers),
`Lift`, and `SuspensionChanged`, raised after every change with what was
raised, updated and removed (and why: `Expired`, `Resumed` or `Lifted`).

Clients read the same statuses from `GET /api/v3/Suspension` and the
`suspension` SignalR feed; an admin lifts through
`POST /api/v3/Suspension/{providerID}/{kind}/Lift`.
