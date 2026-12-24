# Demiurge start-up times

Every start and reply in Demiurge is timed, with how long each stage took (`StewardTimingLog`).

| Kind | From | Until | Stages |
| --- | --- | --- | --- |
| `computer-start` | the first tool that needs the computer | it passes its readiness check | docker check / start, desktop image, waiting for other computers, making room, create container, credentials, inspect container, stopping it (no screen port), network check, limits check, updating its scripts, start container, network ports, first screen, readiness check, repair, second readiness check, container restart |
| `browser-start` | the launch command | the browser can be controlled | none |
| `agent-start` | the agent is due | the model's first answer | waiting to be let in, model and its limits, recent events, log search, knowledge search, plan files and roster, KliveAgent summary, computer's state, reading its brief (the rest of it), waiting for an LLM slot, model |
| `reply` | Klives' message | the instant reply; separately, the Commander's own answer | reading the Steward's state, waiting for an LLM slot, model, posting |

- **Where to see it:** Computers page, "Start-up times"; `GET /demiurge/timings?days=7&stewardID=&kind=`. Computer and browser starts are also on the Steward's timeline and in the service log.
- **Where it is kept:** one JSON line per start in `Timings/timings-yyyy-MM.jsonl` in the Demiurge directory: this month and the two before.
- A start that failed is counted apart and left out of the usual times. One cancelled by its caller, such as by a pause, is not recorded, and paused time is no waiting time.
- A computer started only for a command or page tool does not wait for its first screen, so it is counted as its own case. So is a computer that needed Docker started first.
- **Measuring on any machine with Docker:** `ComputerStartMeasurement` starts real computers through the same code and prints every stage. Set `DEMIURGE_MEASURE_COMPUTERS=1`. The first run builds the desktop image (2.2 GB, under 5 minutes on the PC below); later runs take about a minute.

## Measured on 23 Dec 2026

Klives' PC (Ryzen 9 5900X, Docker Desktop 29.10.1), nothing else running in Docker. The server is slower and was not measured.

Demiurge used to look for the first screen only every 2 s. It now looks every 250 ms for the first 10 s, then every 2 s.

| | Every 2 s | Every 250 ms | Runs each |
| --- | --- | --- | --- |
| New computer, one at a time | 3.7 to 6.3 s | 3.1 to 3.8 s | 3 |
| New computers, three started together | 3.9, 4.8 and 5.8 s | 3.4, 4.1 and 5.6 s | 3 |
| Sleeping computer woken | 2.8 to 3.2 s | 1.7 to 2.0 s | 4 |
| Computer already running | 0.15 s | 0.09 s | 1 |
| Browser opened (not changed) | 1.2 to 1.9 s | 1.1 to 1.7 s | 7 |

Docker Desktop itself, from closed: about 11 s. The first screen is still the longest stage (1.2 to 2.5 s).

Later the same day, with control program and screen asked side by side and the container starting both before XFCE: new
computer 2.3 to 5.9 s (median 3.8 s, 6 starts, three of them together), woken 1.2 to 1.4 s (median 1.3 s, 4 starts). With the image
being rebuilt in the background: 4.5 s and 2.3 s.
