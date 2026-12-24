# Server Health

What the machine is doing, who is using it, and what is wrong with it. The service reads the machine every
5 seconds on its own thread, keeps two years of history, and names the cause of every problem it reports.

- **Page:** `/administration/server-health`. The Admin page lists what Server Health has open and what happened lately,
  in the same words, and leads there. It judges memory and drives by limits of its own only when Server Health
  gives no answer. For the processor and garbage collection it also warns by its own limits while Server Health has
  nothing open about them.
- **Permission:** `system.health.view` (administrators and the owner by default).
- **Source:** [`Omnipotent/Services/ServerHealth/`](../Omnipotent/Services/ServerHealth), and
  [`WorkMeter.cs`](../Omnipotent/Service%20Manager/WorkMeter.cs) in the runtime.
- **Setting:** `ServerHealth_DiscordAlerts` (on). Urgent problems only, see [Messages](#messages).

## Who is using the processor

Windows can only say how busy *Omnipotent* is. All services share one thread pool, so it cannot say which of them
is. `WorkMeter` can: a tag (service, and the route or job it is busy with) travels with each piece of work through
awaits, tasks, timers and new threads. The runtime calls the meter whenever a thread goes from one tag to another.
There it reads the thread's own cycle counter and charges the difference to the tag the thread just stopped working
for. It does the same with allocated memory. Nothing is sampled, so short work is counted too.

- **A service's share** is its cycles, divided by those of the whole program, times Omnipotent's processor time as
  Windows measures it. Every percentage is of the whole machine, and all parts together add up to the total.
- **The caller pays.** A service that calls another service's method is charged for that call.
- **Not put to a service:** garbage collection, compiling, sockets and native threads. The page shows each of these
  as itself. `monitor.accountedPct` says how much of Omnipotent's use has a name.
- **Memory held cannot be divided.** Services share one heap. What can be measured is who allocates ("memory churn"),
  which is also what makes the garbage collector run.
- **Naming work:** routes, Steward runs, Omniscience modules, trading strategies and market data already have names, and
  a scheduled task is charged to the service that scheduled it. For other work use
  `WorkMeter.EnterActivity("nightly import")` at the top of the async method that does it: the name ends with that
  method. When another service can be what starts it, use
  `WorkMeter.Enter(WorkMeter.TagFor(nameof(MyService), "nightly import"))`, or the one that happened to call pays.
  A name comes from a fixed set or from something with a name of its own (a Steward, a strategy), never from an id.
- **What has ended** stays in the list for five minutes, so whatever caused a spike can still be found.
- **What it costs:** about 0.6 millionths of a second for each change of tag. The page shows the total.

⚠ The meter's handler runs inside every context switch of the process, and .NET ends the process at once if it
throws. Keep it tiny.

## What counts as wrong

Rules run every 15 seconds ([`HealthRules.cs`](../Omnipotent/Services/ServerHealth/HealthRules.cs)). Each has a
lower mark at which the problem counts as over, so a value that hovers around the limit is one incident, not twenty.

| What | Warning | Critical | Over |
|---|---|---|---|
| Processor full | 90% for 5 min | 97% for 15 min | under 75% for 3 min |
| Memory | under 8% free for 3 min | under 4% free | over 12% free |
| Memory and page file taken | 90% for 3 min of all Windows can hand out once the page file has grown as far as it may | 96% | under 85% |
| Garbage collection | stopped 10% of the time, or 40 full collections a minute, for 5 min | stopped 25% of the time | under 5% and under 25 a minute |
| Disk overloaded (each by its own figures; USB sticks and memory cards are not judged) | 90% busy with waits of 25 ms, for 5 min | waits of 100 ms; or it hardly answers: waits of 1 s while next to nothing is read or written, or next to no request finished for half of the time | under 60% busy |
| Drive almost full | under 10% and under 50 GB free, or full within 14 days | under 4% or 5 GB free, or full within 3 days | over 12% or 60 GB free, and not full within 21 days |
| Disk health | what the disk itself reports, or 90% worn | the disk says it is failing | the report is clean |
| Disk too hot | its own limit (when it gives none: 70 °C for an SSD, 60 °C for a hard disk), or the alarm an NVMe disk raises itself | | 5 °C under the limit and the alarm off |
| Processor slowed down | under 70% speed for 5 min while over 40% busy | | over 85% |
| Heat, by the mainboard's or processor's own sensor | 90 °C for 5 min | 98 °C | under 80 °C |
| Leak | memory or handles rising in a straight line for 8 hours or more | under 6 hours of memory left | flat for 2 hours |
| Work not getting done | 200 pieces of work waiting for 2 min while the processor is under 75% busy | | under 50 |
| Freeze | the whole program stood still for 10 s | | at once |
| From Windows' own log | a hardware or disk error that was corrected, a crash of Omnipotent | a power cut, a blue screen, a serious hardware or disk error, Windows out of memory | at once |

The rules for the processor, garbage collection, disks and waiting work start 10 minutes after Omnipotent does:
starting is busy by nature.

A value between the two marks says nothing. After ten minutes of that an incident no longer counts as going on, and when
it comes back within two hours it is the same one, "on and off". An open incident survives a restart of Omnipotent, with
the time it really began.

### Messages

Discord is told only about what can lose data or stop the server and needs a person: a disk that is failing, too hot or
hardly answers, a drive about to be full, memory running out, a power cut or blue screen. A full processor or a busy
garbage collector is never a message. It is on the page.

- **Memory** is told when under 4% has been free for 15 minutes, or at once when 96% of memory and the
  largest page file there can be is taken. The two are one message.
- **Once each.** The same problem is told again only when it becomes more serious or clearly worse (a quarter of the room
  that was left, 5 °C hotter, ten times the errors on a disk), or when it is new again after three days. For a drive that
  was fine in between, one day. The same error on a second disk is a problem of its own.
- **A crash** is told once, with its time, for up to a day after the server is back.
- **When Discord does not take it,** it is tried again after 1, 5 and 15 minutes, then every hour.

## Routes

All `GET`, all need `system.health.view`. Times are Unix milliseconds. A value that is not known is `null`, never 0.

| Route | What | Renewed |
|---|---|---|
| `/serverhealth/now` | the machine, who uses it, open incidents and the verdict | 5 s |
| `/serverhealth/history?range=1h\|6h\|24h\|7d\|30d\|1y` | averages and peaks, who used the processor, starts, incidents | 5 s to 1 h |
| `/serverhealth/hardware` | disk health, memory modules, temperatures, crashes, pending restart, and what is not known | 30 min |
| `/serverhealth/storage` | free space with history and forecast, size of each service's folder | 1 min, folders once a day |
| `/serverhealth/incidents?days=1..730` | what went wrong and who was behind it; an error when the file cannot be read, never a short list | 15 s |

## Where it is kept

`SavedData/ServerHealth/health.db` (SQLite). Written once a minute. Two years take about 70 MB. If the disk is full, the
last day stays in memory until it can be written. If the file cannot be opened, it is tried for a minute; one that is
damaged is set aside and a new one begun; and the page works without history.

Not everyone is kept by name for two years. Of every five minutes the 40 busiest parts of Omnipotent, the 40 busiest
programs and the 15 that hold the most memory keep their names, of every hour 25, 25 and 15. The rest is added together
under "Other …", so the sum is always the whole.

A chart marks up to 300 incidents: every critical one, then the longest, spread over the whole range. `incidentsFromMs`
says from when on none is left out; it is `null` when all are there.

## Not known, and said so

- **Processor temperature and fans:** most machines do not give them to Windows. No driver is installed to get them.
- **Wear, hours and errors of SATA disks:** only when Omnipotent runs as administrator.
- **How fast a drive fills:** after about four days of readings. **Growth of a folder:** after a week.

⚠ No thread of this service runs below normal priority, and none should. When the processor is full, a thread with
low priority can hold up a garbage collection, and with it the whole program, for seconds.
