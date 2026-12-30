# Agent computers: remote control without the delay — 25 December 2026

## What was failing

- **Every mouse movement queued for the computer again.** Each event took the action gate for itself, so while an agent was
  working Klives got one event in between two of its actions. What waited longer than 15 seconds was thrown away.
- **Every change sent the whole screen**, about 590 KB for a pointer that moved, and nothing limited how many pictures were on
  their way. On a line slower than that they queued in the network, and he saw his own mouse seconds late.
- **Events came in faster than they were played.** A scroll step took 25 ms and a key press 55 ms, while a held key repeats
  every 30 ms, so the screen went on for over a second after he had let go.
- **Scrolling froze for one to three seconds.** The server took only uncompressed pictures from x11vnc, 8 MB for each step of a
  page that scrolls. x11vnc's settings for slow lines also held pictures back while a wheel turned.
- **After a computer restarted, input went to the old connection**, and the other computers' live pictures kept coming
  behind the control window.

## What it does now

- **The computer is his while he uses it** (`RemoteControlSession`, `DesktopTurns`) and for 8 seconds after his last event, or 60
  while he holds a button down. An agent's wait ends at once, its typing within 2 seconds, and an action that only looks
  does not hold him up. If he does have to wait, the page says so. What he did more than 5 seconds before his turn is dropped.
- **Movements and scroll steps that pile up are joined** into one, and clicks and keys keep their order.
- **Only what changed is sent** (`ScreenStream`, `VncFrameEncoder.Changed`): up to four parts, 1 KB for a pointer. The page answers
  each picture, and nothing new is sent while two or more are on their way. On a slow line large pictures come rougher first and get sharp
  in strips once that part is still.
- **Pictures from x11vnc are compressed without loss** (Hextile, `RfbReader`), about a quarter of the bytes. x11vnc's
  settings for slow lines are off; a computer gets that part the next time it wakes or restarts.
- **Other computers' live pictures rest** while the control window is open.

`answers=1` in the stream's address turns the parts on, so an older website gets whole pictures as before. The full effect needs
both the server and the website.

## Checked on 25 December 2026 (Klives' PC, not the server)

`RemoteControlMeasurement` (`DEMIURGE_MEASURE_CONTROL=1`), one real computer and the same page before and after:

| | Before | After |
|---|---|---|
| Click until it is seen | 141 ms, worst 414 | 61 ms, worst 174 |
| The same while its agent works | 1,568 ms, worst 2,941 | 57 ms, worst 106 |
| The same at 10 Mbit/s, 20 ms away | 843 ms, worst 2,292 | 107 ms, worst 136 |
| Pointer behind the mouse | 123 ms, 5 pictures a second | 49 ms, 30 pictures a second |
| The same at 10 Mbit/s, 20 ms away | 1,468 ms, 2.5 pictures a second | 112 ms, 22 pictures a second |
| Longest freeze while scrolling | up to 2.7 s | 0.5 s |

## Seen on the live server on 26 December 2026 (build 905e1d32)

Watched only: input would have told a Steward's agent that Klives had taken over its computer. So the delay of a click is
not measured there.

- A computer whose agent was working sent 13 whole pictures of 64 KB at first, then 156 parts of about 1 KB, in 40 s: 0.03 MB/s.
  The live picture was there 0.1 to 0.4 s after the connection was open.
- **Waking is the slow part**: 37 s in the middle of seven, 214 s at worst. It goes into stopping another computer to make room
  and starting this one, on a D: drive that is 100% busy at about half a second a request.
- **KliveAgent's computer could not be woken from the page** ("unknown stewardID"), because it belongs to no Steward. The
  route now finds a computer by its own ID, as the repair route does.

# Agent computers: a dead browser starts again, and agents restart their own — 24 December 2026

## What was failing

- **A browser that died could never start again.** The computer's start-up script ended by becoming x11vnc, so x11vnc was
  process 1. Process 1 has to collect every program whose parent has gone, and x11vnc does not. A dead Chromium stayed in
  the process table (state Z), `pgrep` and the control program counted it as running, and every start ended with "Chromium
  still owns the profile after TERM/KILL". Only restarting the whole computer cleared it.
- **A computer whose ports had changed kept its old ones in the record.** The check each minute skipped a computer that was
  running and recorded as awake, without comparing ports. Until the next full pass its agent had no screen.
- **An agent could not restart its own browser or computer.** Only Klives could, so a Commander asked him and waited. The
  request stayed open after the computer had come back.

## What it does now

- **The start-up script stays process 1** and collects what ends. A computer gets it the next time it wakes or restarts.
- **"Is it running" leaves out programs that have ended** (`ContainerOrchestrator.AliveShellFunction`, and `running_command`
  in `browser-service.py`). The browser start uses it too, so it works on computers that still have the old script.
- **The check each minute compares ports** and reads them again when they differ, without restarting the computer.
- **`desktop op=restart`** (`what=browser` or `what=computer`) restarts the agent's own. It is refused while another agent is
  using a shared computer. Restarting the browser also closes Firefox.
- **A request to Klives that only asks for such a restart** is answered with that tool, unless a restart was tried within the
  last hour. One that is already open is taken back once the computer works.

# Agent computers: a picture the moment you look — 24 December 2026

## What was failing

- **The live view had one source, VNC.** It shows nothing until a handshake and one full 8.3 MB picture are through. A
  connection that was too slow for its time limit was thrown away and begun again. Agents already fell back to the
  control program's picture; the live view did not.
- **No picture was kept**, so every tile and every opened computer began with nothing.
- **Viewers who had left were not noticed** while no picture came. A blank tile tried again every 15 seconds and left a
  stream behind for up to 90 seconds each time, all waiting for the same connection.
- The page said "Watching live" before there was a picture.

## What it does now

- **The last picture is sent first** (`ScreenStream`, `LastPictures`), with the time it was taken. A picture of every running
  computer is taken each minute through the control program and kept in `Demiurge/Screens`, so it survives a restart.
- **The live picture comes from whichever answers first**, VNC or the control program. All viewers of a computer share one
  VNC attempt.
- **A sleeping computer shows what it last had on its screen.** Looking does not wake it; once it wakes, the stream goes live.
- **The website says what it shows**: how old a picture is, and "Watching live" only when it is. Clicks and keys go nowhere
  until the picture is live.
- Before a picture whose kind differs from the last, the stream sends a text note: `{"live":true}` or
  `{"live":false,"takenAt":…,"asleep":…}`. An older website ignores it.

## Checked on 24 December 2026 (Klives' PC, not the server)

`MeasureFirstPictures` (`DEMIURGE_MEASURE_SCREENS=1`), one real computer: a stored picture after 0.000–0.004 s. The live one
after 0.02–0.18 s while awake; just woken, 1.1 s with two processors and 3.0 s with a fifth of one, where VNC took 1.6 s and
5.3 s. The log line "live view had its first live picture after" gives the same figure on the server.

# Agent computers: Docker that goes down comes back — 23 December 2026

## What was failing

- **A busy Docker was taken for a dead one.** Docker.DotNet gives a named pipe 100 ms to accept a connection. The
  engine takes connections one at a time, so with five calls at once to a live but busy pipe, four failed after about
  112 ms with "The operation has timed out.", the same words as on the Computers page. Recovery then ended Docker
  with every computer in it.
- **Recovery repeated one repair.** It restarted Docker Desktop, waited 4 minutes and began again after a cooldown. A
  WSL that hangs survives that. Another distro that was running also kept WSL from ever being shut down.
- **Starts were asked one thing after the other.** Screen first, then the control program, each waited out in full.
  In the container, VNC and the control program waited for XFCE.
- **An outdated image held up every computer** for as long as its rebuild took, after each update that touched it.
- Records did not follow Docker: a computer that stopped by itself stayed "awake" and failed every action, and one
  whose start was given up on ran on with nobody counting it.

## What it does now

- **Waits before it acts** (`ContainerDependencyBootstrapper.ActAfter`). An engine that takes connections but answers
  late gets 5 minutes, one that fails 90 seconds, one with no pipe 45 seconds; 15 minutes while any computer still
  answers, and never less than Docker's own start-up time. Docker that is not running at all is started at once. One odd
  look or one silent round of the computers does not shorten this, and Docker is looked at once more right before it is
  ended: an engine that answers by then is left alone.
- **Each failed repair is followed by a stronger one:** start Docker Desktop; restart it; restart it and WSL; restart
  it, WSL and the WSL and virtual machine services. Pauses between them: 1, 2, 5, 15, 30, then 60 minutes. Another
  distro is spared while it answers, until the last step; WSL that is late with its list of distros is asked again once
  Docker is ended. Going down again within 20 minutes of a repair goes
  straight to a stronger one.
- **It goes on by itself.** The repair belongs to the service, not to the agent whose tool met the problem. It is kept in
  `%ProgramData%\Omnipotent\DockerRecovery\state.json`, so a restart of Omnipotent goes on where it was and a restart of
  Windows begins again.
- **It asks a person once per outage**, by Discord, when everything was tried and only a Windows restart is left; and says
  when it is back after that. A message that did not arrive is sent again after the next try. It never restarts Windows, never unregisters a distro and never resets Docker.
- **Agents go on working while Docker is away** as long as their own computer answers: only creating and waking need Docker.
- **After an outage the computers are asleep** and wake when they are used. Docker starts none by itself (restart policy
  "no"): both "unless-stopped" and "on-failure" start all of them at once after a hard stop of the engine.
- **Records are matched with Docker every minute**, at once after an outage, and before the next use of a computer that does
  not answer.
- **One look decides whether a computer is ready** (`WatchUntilReadyAsync`): control program and VNC side by side, the first
  usable picture counts. It gives up when nothing changes, not after a fixed time, so a slow start is not started over.
- **The image is rebuilt in the background** at low priority; a computer made or woken meanwhile gets this build's scripts
  before it starts. A missing image that cannot be built is tried again every 20 minutes, not every minute, or at once
  when an agent needs it. A build that an outage cut off is tried again when Docker is back.
- **Memory is given back:** when Windows is short of it, Docker's Linux machine drops the files it only keeps read
  (4.6 GB to 1.5 GB in ten seconds on the PC below).
- `GET /demiurge/computers/health` answers from what is known and has `recovery` (state, since when, what it is doing, next
  try, likely cause, last 8 tries). `POST /demiurge/computers/recover` is the page's "Try now".
- A wake goes on without a part of its brief that takes longer than 20 seconds (log search, knowledge, KliveAgent's
  summary, its computer's state), and each part is timed by name.

## Checked on 23 December 2026 (Klives' PC, not the server)

`ComputerStartMeasurement.BreakDockerAndWatchItComeBack` breaks the real Docker of the machine it runs on. Set
`DEMIURGE_BREAK_DOCKER=1`, and only where nothing else uses Docker or WSL.

| | Result |
| --- | --- |
| Engine frozen for 100 seconds, two computers running | left alone; both kept running; one ready for its agent in 0.14 s meanwhile |
| Docker's programs ended, two computers running | Docker back in 9 to 12 s; both computers asleep, the same one ready for its agent again 1.2 s after it was asked for |
| Computer with a tenth of a processor: control program answers | after 6 s (33 s before) |
| Computer with a fifth of a processor: control program answers | after 3 s (17 s before) |

VNC itself still takes 30 seconds with a fifth of a processor and more than 70 with a tenth. The control program's own
picture is used until it is there.

Restarting the WSL and virtual machine services needs administrator rights and was only tested against a stand-in.

# Steward computer control plane — 15 October 2026 (klive-computerd)

## What was failing

- Hot paths still went through `docker exec`: browser launch on every navigate, physical clicks,
  the terminal, window state, readiness probes and the clipboard. On this host an exec costs
  seconds and fails outright while dockerd is slow.
- Any readiness failure restarted the whole container, including failures of cosmetic parts
  (XFCE panel, session). The restart killed Chromium and every page the agent had open.
- A browser-service call that timed out *after* it was sent was retried through `docker exec`,
  so a click or a typed string could happen twice.
- Agents could not see crashes. An OOM-killed or hung Chromium looked like a tool error, and
  every wake re-derived what state its computer was in.
- Browser inspection returned large JSON with ~200-character base64 element refs. It truncated
  and spent context on refs.

## Changes

- **klive-computerd.** `browser-service.py` is now a stdlib-only control daemon inside each
  desktop (protocol 2), on the same port 5902, published to `127.0.0.1` only. `/run` keeps its
  allowlist, and needs the token once one is configured. New routes: `/exec`, `/input`, `/screenshot`, `/clipboard`, `/windows`,
  `/browser/state`, `/diag`. `/health` is a superset of the old response (components, browser,
  memory/OOM, load, disk, image version, event journal).
- **Per-container token.** Privileged routes need `X-Klive-Token` (or a bearer token): the
  first 48 hex characters of HMAC-SHA256(host key, `klive-computerd|<containerID>`). The host
  key lives next to the containers file (`computerd.key`). The token is written to
  `/etc/klive-computerd.token` (root, 0644) through the Docker archive API, on creation and on
  every helper sync. The daemon re-reads it on demand, so rotation needs no restart. With no
  token configured the privileged routes refuse (403) and the harness uses its pre-daemon paths;
  `/run` stays open.
- **Per-container VNC password.** Derived from the same host key and written beside the token as
  `/etc/klive-vnc.passwd` before the first start; the entrypoint passes it to x11vnc. Desktops
  with an older entrypoint serve VNC without one until they are rebuilt, and `VncTransport`
  answers whichever the server offers.
- **Exec without docker exec.** `/exec` runs an argv or `bash -lc` under a wall-clock budget,
  with bounded output and optional stdin. The client separates *not reached* (safe to fall back
  to `docker exec`) from *reached* (never re-run; the result or the timeout is final). Only
  idempotent desktop controls (launch/focus browser, focus terminal or window) may retry.
- **Input and screen.** VNC stays the primary input route (6 s connect budget; a failed VNC is
  skipped for 60 s). When it is down, the daemon's xdotool/XTEST route takes over, and
  `HumanizedInput` drives either one through `IDesktopInput`. Screenshots fall back to the
  daemon's `/screenshot` (JPEG, PNG or raw BGRA, via `python3-pil`).
- **Readiness ladder.** Required: display, window manager, a frame, input. Panel, session and
  desktop are advisory and never cause a restart. `EnsureDesktopReady` re-probes after 6 s,
  then restarts failed components in place, and restarts the container only when the display
  or the VNC server itself is gone.
- **Browser watchdog.** The daemon checks Chromium's debugger every 15 s. After six silent
  checks (about 90 s) it kills the hung browser, and the next browser tool relaunches it. It
  journals `started`, `oom-kill`, `browser-exited`, `browser-hung-killed` and `watchdog-error`.
- **Agents see their computer.** New journal events are prefixed to the agent's next computer
  tool result. Every wake seed carries a computer section (state, tabs, memory, recent crashes;
  450-token budget).
- **No double execution.** A mutating browser-service call that times out after sending now
  reports that it "may or may not have been applied" instead of re-running through `docker exec`.
  The connect timeout is 4 s.
- **Diagnostics and repair.** `GET /demiurge/computers/list[?stewardID]`,
  `GET /demiurge/computers/diagnostics?containerID=…` and `POST /demiurge/computers/repair`
  `{ containerID, action }`. Actions, gentlest first: `restart-browser`, `restart-components`,
  `restart-computer`, `refresh-helpers`. The agent using the computer is told what changed.
- Image v15 (process 1 stays a shell and collects ended processes, so a dead Chromium no longer counts
  as running); v14 added `python3-pil` and the computerd capabilities; Chromium runs with
  `--renderer-process-limit=4`. Running desktops receive computerd and their token through the
  in-place helper sync; nothing is recreated.

## Status

`Omnipotent.Tests/Demiurge/computerd_test.py` (19 cases, runs on Windows) and the C# Demiurge
suite pass. Not deployed. Still to verify on a live desktop: token delivery to existing desktops
through the helper sync, daemon input while VNC is down, and the watchdog killing a hung Chromium.

# Steward computer reliability — 23 September 2026 (Docker hardening, Incus removed)

## What broke

Live telemetry (`/demiurge/computers/health`, five Stewards' event logs) on KLIVESHOMESERVE
(Windows 10 19042, 16 GB, i5-3570, Docker Desktop 4.2):

- **Sep 10–11: load flaps.** The daemon went unreachable several times a day, image builds hit
  i/o timeouts and host shells took 120–180 s. Nothing capped how many 2 GB desktops ran, and an
  uncapped WSL VM competed with Windows and Omnipotent for the same 16 GB.
- **Sep 18 onward: "Docker Engine failed to start".** A Steward agent "repaired" the host through
  `run_powershell`. It ran `wsl --update` and a Docker Desktop reset, then installed the
  standalone WSL 2.5.10 MSI. That package does not run below build 19044, so every `wsl.exe` call
  answers `WSL_E_OS_NOT_SUPPORTED` and Docker's WSL backend cannot start. The daemon pipe has
  been absent since.
- **Sep 19–21: Incus.** The Incus migration disabled Docker auto-start/recovery
  (`DEMIURGE_LEGACY_DOCKER_AUTOSTART`) and idle suspension, and provisioned a Hyper-V VM that
  holds a fixed 6 GB while serving no Steward.

## Changes

- **Incus removed.** Both Incus commits are reverted: the Docker path, recovery, idle suspension,
  retired/finished teardown and tab hygiene are back. `LegacyWorkerDecommission` runs once at
  startup, elevated. It removes the SYSTEM setup task first, then the owned VM and its disks,
  the private switch and NAT, and `%ProgramData%\Omnipotent\AgentWorker`. It only touches objects
  carrying the installer's ownership marks.
- **WSL repair.** When WSL answers `WSL_E_OS_NOT_SUPPORTED` below build 19044, the bootstrapper
  removes the standalone "Windows Subsystem for Linux" package (never the "…Update" kernel MSI).
  It never unregisters a distro. It then reports `restartRequired`: **one Windows restart**
  restores the built-in WSL that ran Docker before Sep 18. Omnipotent never restarts the host.
- **Real Docker Desktop restart.** Launching an already-running Docker Desktop only focuses its
  window, and 4.2 has no `docker desktop restart`. A running Docker Desktop with a dead engine
  now has only its own processes killed and `com.docker.service` restarted, then it is
  relaunched. The start budget is back to 4 minutes (1 minute was shorter than this host's
  cold start). Docker's own WSL distros are terminated too, and the WSL VM is shut down when
  nothing else runs in it. The first live run after the WSL repair showed why: the
  `docker-desktop` distro stayed "Running" with a dead init ("Waiting for Procd service"), and
  every relaunch reattached to it.
- **Continuous supervision.** Every minute the daemon is probed. Recovery runs when it is down
  (single-flight, 10-minute cooldown), and desktops are reattached when it returns. Before this,
  recovery ran only at startup or when an agent tripped over it.
- **Memory admission** (`DesktopCapacityPolicy`). Each desktop's hard ceiling is 1.5 GB, plus
  512 MB swap, a 512 MB soft reservation, OOM score +500 and a 4096 pids limit. The sum of
  running ceilings never exceeds Docker's VM memory minus 1 GB for the daemon. When a new
  desktop would overcommit, the least-recently-used idle desktop is stopped in place. If none can
  be stopped, the request fails cleanly (`DesktopCapacityException`) instead of overcommitting.
  The VM can no longer reach global OOM, so dockerd cannot be the victim. Existing containers
  are moved onto the new ceilings during reconcile.
- **WSL VM cap.** `[wsl2] memory=` is set to host RAM minus 6 GB, clamped to 3–12 GB, only when
  the owner has not set one.
- **Idle release.** A desktop unused for `Demiurge_DesktopIdleSuspendMinutes` (default 20) is
  stopped in place. It is skipped while an action is in flight, while an input lease is held,
  while Klives has it open interactively, or while its CPU is at or above 25% of a core. Apps,
  home files and browser profiles survive; the next computer tool resumes it.
- **Guardrail** (`StewardHostInfrastructurePolicy`). Steward agents can no longer change WSL, run
  msiexec, reset or stop Docker Desktop, stop Docker/WSL/Hyper-V services, change Windows
  features or Hyper-V objects, reboot, remove or prune shared Docker objects, or edit
  `.wslconfig`/Docker settings. Read-only diagnostics stay allowed.
- `GET /demiurge/computers/health` now reports `restartRequired`, supervision time and a
  `capacity` block (VM memory, slots, running and stopped counts).

## Status

Omnipotent and the test Steward build. Deployment, the one Windows restart and live
verification are pending.

# Steward computer reliability — 18 September 2026

## Changes

- Idle cleanup stops a computer in place. Resuming reuses the same container, refreshes both published ports, and verifies the desktop frame. Installed system packages, home files and desktop settings survive sleep.
- Commander ownership is distinct from the active sub-agent roster. Cleanup no longer classifies the Commander as a retired worker.
- A rebuilt base image applies to new computers. Acquiring an existing computer no longer deletes its writable filesystem to pick up an image update. Existing computers will need an explicit, backed-up upgrade when base-image changes are required.
- Desktop repair restarts the existing container under provisioning/action locks. It does not replace the computer after a transient readiness failure. Finished Stewards and explicitly retired workers retain their existing teardown behavior.
- Native desktop readiness is independent of Chromium and its inspection helper. Application launches load the XFCE session environment, detach standard input, reject missing executables, and return immediate startup failures. Explicit Firefox launches now open Firefox; arbitrary window titles no longer get redirected to Chromium or Terminal.
- Daemon health probes enforce a wall-clock deadline and propagate caller cancellation. A failed Docker inventory cannot authorize cleanup.
- Host recovery respects the configured endpoint: it only manages local Docker Desktop named pipes. It uses bounded launch/restart attempts, a cooldown, and WSL diagnostics. Installer stdout and stderr are drained concurrently. No automatic WSL unregister, factory reset, global WSL shutdown, or host reboot is introduced.
- Owner-only `GET /demiurge/computers/health` reports host availability and recovery status without response caching. `POST /demiurge/computers/resume?stewardID=...` with `{ "containerID": "..." }` resumes an existing Steward computer. Inventory includes `suspended` and `lost`.
- The desktop wall distinguishes sleeping computers, missing computers and host outages, and offers an explicit Resume button. Agents can also wake their computers by using a computer tool.

## Live host observations

Authenticated diagnostics found Windows 10 Pro 19042.1288, Docker Desktop 4.2.0.70708, an inbox `wsl.exe` at 10.0.19041.1151, and a separately installed WSL 2.5.10.0. Docker's engine named pipe was absent. The legacy LxssManager service was stopped; starting it succeeded. Starting WSLService failed with service exit 1058. HNS, SharedAccess, vmcompute, HvHost and the Plan 9 redirector were running in subsequent diagnostics.

Docker's logs showed its internal WSL services failing to become reachable and repeated waits for Procd. These observations do **not** establish corruption of the Docker data filesystem. No distro was unregistered and no image, volume or Steward container was removed during this investigation.

Automatic approval review blocked a bounded WSL subprocess diagnostic and then a graceful Docker Desktop restart, giving only “blocked by policy”. The restart did not execute. Production recovery remains unverified; these source changes have not been deployed. A deployment or reboot must not be represented as completed based on these tests.

## Validation

Backend tests cover same-container suspend/reconcile/resume, fresh port discovery, failed inventory preservation, Commander ownership, remote endpoint isolation, process deadlines/stderr draining, native readiness and actual launcher failure exit codes. Browser tests cover sleeping-computer resume and a host outage with no misleading connecting tiles. The website production build passes.

The workstation lacks a .NET 9 runtime; tests use the installed .NET 10 runtime via `DOTNET_ROLL_FORWARD=Major`, while compilation still targets net9.0. Live Linux GUI/app-install and reboot persistence checks remain pending host recovery.

## Recovery references

- [Docker Desktop CLI](https://docs.docker.com/desktop/features/desktop-cli/) describes the supported restart/status commands available in modern Docker Desktop. The deployed 4.2.0 installation predates that CLI.
- [Docker WSL backend](https://docs.docker.com/desktop/features/wsl/) describes its data architecture. Distribution state alone is not a filesystem-integrity test.
- [Microsoft WSL commands](https://learn.microsoft.com/en-us/windows/wsl/basic-commands) documents that unregistering a distribution permanently removes its data.
