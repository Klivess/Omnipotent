# The service runtime

Omnipotent is not a collection of microservices. Every module is an `OmniService` subclass, and
they all run inside **one .NET 9 process**, sharing a service graph, a logger, a settings store, a
scheduler and an HTTP listener. This document describes the runtime that makes that safe.

Source: [`Omnipotent/Service Manager/`](../Omnipotent/Service%20Manager)

## Why one process

In-process modules share references, not serialised messages. A module can call another module's
methods directly, hold a live reference to its state, and subscribe to its events without a broker,
a network hop or a schema. The cost of that convenience is blast radius: an unhandled exception on
any thread can take the whole process down, and one blocking module can starve the rest. Most of the
runtime exists to pay that cost down.

## `OmniService` — the module contract

[`OmniService.cs`](../Omnipotent/Service%20Manager/OmniService.cs)

A module subclasses `OmniService`, declares a name and a priority, and overrides `ServiceMain()`:

```csharp
public class MyService : OmniService
{
    public MyService() : base("My Service", ThreadAnteriority.Standard) { }

    protected override async void ServiceMain()
    {
        await ServiceLog("Started.");
        await CreateAPIRoute("/myservice/status", HandleStatus,
                             HttpMethod.Get, MyServicePerms.StatusView);
    }
}
```

Subclassing gets the module, for free:

| Facility | Methods |
|---|---|
| Structured logging | `ServiceLog`, `ServiceLogError`, `ServiceUpdateLoggedMessage` |
| HTTP + WebSocket routes | `CreateAPIRoute`, `CreateBufferedAPIRoute`, `CreateStreamingAPIRoute` |
| Typed persistent settings | `GetBoolOmniSetting`, `GetIntOmniSetting`, `GetStringOmniSetting`, `GetDropdownOmniSetting`, `GetStringListOmniSetting` |
| Scheduled work | `ServiceCreateScheduledTask(dueDateTime, name, …)` |
| File and data access | `GetDataHandler()` |
| Service discovery | `GetServiceByName`, `GetServicesByType<T>`, `GetActiveServices` |
| Cross-module invocation | `ExecuteServiceMethod<T>`, `GetServiceObject<T>` |
| Lifecycle | `ServiceStart`, `TerminateService`, `RestartService`, `GetServiceUptime` |

Settings are declarative rather than config-file driven. A module asks for a value and describes it;
`OmniGlobalSettingsManager` persists it, exposes it to the dashboard, and can mark it `sensitive`
(hidden in UI) or `askKlivesForFulfillment` (prompt the owner over Discord when unset instead of
silently defaulting).

## Threading model

Each service runs on its **own dedicated `Thread`**, not a pooled task. The thread is named
`OmniServiceThread_<name>` — so a stack dump or debugger attach shows exactly which module is where —
and its OS priority is derived from the declared `ThreadAnteriority`:

```
Low  →  Standard  →  High  →  Critical
```

`ServiceMain()` runs on that thread, then the thread parks on `Task.Delay(-1).Wait()` so the module
stays alive to serve callbacks, routes and timers.

Because most modules do their real work in `async void` event handlers and continuations, exceptions
there would normally escape onto arbitrary pool threads and kill the process. The runtime installs a
custom `SynchronizationContext` per service thread
([`ServiceExceptionSynchronizationContext`](../Omnipotent/Service%20Manager/OmniService.cs)) that
routes every posted callback's exceptions back to that service's own handler. Faults stay attributed
to the module that caused them.

The process also raises the thread-pool floor to 128 at startup
([`Program.cs`](../Omnipotent/Program.cs)). The default floor is `ProcessorCount`, and the runtime
only grows the pool by roughly one thread per 500 ms — so a burst of dashboard requests that block on
synchronous SQLite I/O could pin every worker and leave the API's health endpoint queued behind them.

## Failure handling and recovery

`HandleUnhandledServiceException` is the single funnel for a module's fatal errors:

1. **Deduplicate.** An `Interlocked.CompareExchange` latch ensures one crash produces one response,
   even when several threads fault at once.
2. **Mark inactive.** The module stops reporting healthy immediately.
3. **Log** the full exception.
4. **Alert the owner** with a formatted Discord embed.
5. **Terminate** the module cleanly — cancellation token, quit callback, thread interrupt.
6. **Restart if `Critical`.** Modules declared `ThreadAnteriority.Critical` self-restart after a
   2-second delay. Everything else stays down until restarted deliberately.

Each step is individually guarded, so a failure inside crash handling (a dead Discord connection, say)
cannot mask the original fault.

There are three tiers of recovery, in widening scope:

```mermaid
flowchart LR
    E["Exception in a module"] --> S["Thread<br/>caught and pinned<br/>on that module"]
    S --> H["Process<br/>log · alert · terminate"]
    H -->|Critical| R["Restarted after 2 s"]
    H -->|Anything else| D["Stays down<br/>until restarted by hand"]
    X["Whole process dies"] --> W["External watchdog<br/>relaunches it, posts<br/>the crash log to Discord"]
```

| Tier | Watcher | Handles |
|---|---|---|
| Thread | `SynchronizationContext` per service | Exceptions escaping `async void` |
| Process | `HandleUnhandledServiceException` + `OmniServiceMonitor` | Module crash, restart of Critical modules |
| External | [`OmnipotentProcessMonitor`](../OmnipotentProcessMonitor/Program.cs) | Whole-process death |

The external watchdog is a separate executable. When the main process dies it relaunches it with
`errorOccurred=<path>`; startup detects that argument, reads the crash log, and posts it to Discord as
a file attachment. A crash that happens while nobody is watching still produces a notification with
the log attached.

## Boot sequence

[`OmniServiceManager`](../Omnipotent/Service%20Manager/OmniServiceManager.cs) constructs the
platform in dependency order, because later stages need earlier ones to log and persist:

```mermaid
flowchart LR
    L["OmniLogging"] --> U["DataUtil"] --> M["OmniServiceMonitor"] --> P["OmniStartupManager<br/>at most 30 s"] --> T["TimeManager"] --> A["Program.cs<br/>starts 36 modules"]
```

1. `OmniLogging` — everything after this can report failure.
2. `DataUtil` — file and serialisation layer.
3. `OmniServiceMonitor` — begins sampling before modules start.
4. `OmniStartupManager` — one-shot prerequisite work, **bounded to 30 seconds**. If it overruns, the
   manager logs and continues rather than hanging boot forever.
5. `TimeManager` — scheduled and recurring tasks.

Then [`Program.cs`](../Omnipotent/Program.cs) starts the modules themselves via
`CreateAndStartNewMonitoredOmniService`, which rejects duplicate names (unless explicitly overridden),
attaches the shared manager, starts the thread and registers the module with the monitor.

Some modules are environment-gated: `OmniPaths.CheckIfOnServer()` decides what runs on the production
host versus a development machine.

## Service discovery

Modules find each other by name or by type rather than by injected interface:

```csharp
var rag = (await GetServicesByType<KliveRAG>())[0];
var result = await ExecuteServiceMethod<KliveRAG>("SearchAsync", query);
```

`GetServiceByClassType<T>` **waits** for the target to appear instead of failing, which removes
start-order coupling: a module that boots early can reference one that boots later without a barrier.
`ExecuteServiceMethod<T>` and `GetServiceObject<T>` resolve members reflectively, which is what allows
KliveAgent's scripts to reach any live module without a pre-registered tool list
(see [the agent doc](agent-and-rag.md)).

## Monitoring

[Server Health](server-health.md) is the place to look when the machine is slow: it charges every service, route and
job for its own processor time and memory, keeps two years of history, and says what is wrong and who is behind it.
What follows is the older, simpler status that the Admin page's tiles are drawn from.

[`OmniServiceMonitor`](../Omnipotent/Service%20Manager/OmniServiceMonitor.cs) samples continuously:

- **Per-thread CPU and memory** for every monitored module.
- **System CPU**, computed from `GetSystemTimes` deltas, and total system RAM.
- **Uptime statistics** — every run is recorded as a period with start and end; the store derives
  total uptime, average uptime, current uptime, period count and cumulative outage, and persists to
  disk so history survives restarts.

These feed the dashboard tiles, and the same data is what makes "recovered automatically at 03:14"
verifiable after the fact rather than a claim.

[`GeneralBotStatisticsService`](../Omnipotent/Klives%20Management/General%20Analytics/GeneralBotStatisticsService.cs)
rebuilds one status snapshot every 5 seconds (`/GeneralBotStatistics/GetFrontpageStats`) and keeps
the last hour of them:

- **Vitals history** — `/GeneralBotStatistics/History?minutes=1..60` returns CPU, memory, process and
  heap size, threads, and running totals (gen-2 collections, network bytes, errors logged, API
  requests and 5xx answers) as one column per metric. Totals are cumulative: a reader takes
  differences to get a rate. The Admin page draws its trend lines from this, so they are complete
  when the page opens.
- **Per-service state** — each service reports its tier, its uptime in seconds, and how many errors
  it logged in the last hour, counted from the log buffer in the same pass.
- **Build identity** — `Build.Commit` is read from the assembly's informational version, which the
  SDK stamps with the commit the build was made from. Next to `Updater.LastSeenSha` (what
  `OmniUpdater` last saw on GitHub) it shows whether the running process is the latest commit. A
  publish that fails leaves the previous binaries in place and starts them again, so the two
  disagreeing is how a deploy that did not take becomes visible.
- **Automatic updates** — `OmniUpdater` (not registered in `Program.cs` at present, so updates are
  started by hand) deploys a new `master` commit only when it adds to the commit the server last had
  or is running. A rewritten history is announced on Discord and held. It checks GitHub at most every
  90 seconds unless the `OmniUpdaterGitHubToken` setting holds a token, and waits as long as GitHub
  asks when the request limit is used up. `OmniUpdaterRequireSignedCommits` (off by default) also
  holds commits without a signature GitHub verified as the owner's. The update script receives the
  announced commit in `OMNIPOTENT_DEPLOY_SHA`.
- **TLS certificate files and rollback** — `PfxStore` keeps the certificate in
  `SavedData/KliveAPI/KliveAPI.machine.pfx`, under a password generated for this machine
  (`KliveAPI.pfx.key`, DPAPI-protected). The `KliveAPI.pfx` an older build wrote is left unchanged, so
  rolling back to a build that only knows that file (up to `61031d93`) needs no manual step. That file is
  not renewed: roll back only while the certificate in it is still valid. Once no such rollback is
  needed, delete `KliveAPI.pfx`; its old password is public.

The polled routes take a window so a poll does not carry the whole history:
`/System/UptimeStatistics?days=N` (periods overlapping the last N days) or `?periods=0` (totals
only), and `/KliveAPI/Statistics?days=N`.

## Rolling back

Before starting a build from before December 2026 (`61031d9` or older) on data a newer build has used,
stop the server and run [`Docs/rollback/demiurge-rollback.ps1`](rollback/demiurge-rollback.ps1)
`-DataFolder <server folder>\SavedData\Demiurge`. Without it the old build has black Steward desktops (it
does not know their VNC password), no artifact records, and delivers finished stimuli again.

## Known limitations

- One process means one blast radius. Critical-tier restart and the external watchdog reduce the
  consequences; they do not give per-module isolation the way separate processes would.
- `TerminateService` interrupts the service thread. A module blocked in unmanaged code may not
  respond promptly.
- `GetServiceByClassType<T>` waits indefinitely for a module that never starts.
- Restart is not backoff-limited: a module that crashes deterministically on start and is marked
  Critical will restart on a 2-second cycle.
