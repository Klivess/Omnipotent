# Omnipotent

**One .NET process that runs my digital life: a trading desk, teams of AI agents, a game studio, an intelligence archive, a hardware workshop and the security layer in front of them, all on one self-hosted server.**

| 36 modules | 385,000 lines of C# | 650+ API routes | 9,375 tests passing | 205 permissions |
|:---:|:---:|:---:|:---:|:---:|
| in one process | plus 144,000 lines of tests | behind one gate | [last full run](#measured) | in five tiers |

Built by one person, [Nourdin "Klivess"](https://github.com/Klivess), a Computer Science & AI student at the University of Bath.

<a href="Docs/assets/readme/omnitrader-chart.png">
  <img src="Docs/assets/readme/omnitrader-chart.png" alt="OmniTrader's security page: a live daily Bitcoin chart with two moving averages, volume and RSI, under a ticker strip and the terminal's navigation" width="100%">
</a>
<p align="center"><sub>OmniTrader's terminal on live market data. Every screenshot here is the real production dashboard on 23 December 2026, with balances, names, messages and account details removed.</sub></p>

**Read more:** [Service runtime](Docs/service-runtime.md) · [API and security](Docs/api-and-security.md) · [Agents and retrieval](Docs/agent-and-rag.md) · [Every system](#every-system) · [Run it](#build-and-test)

## How it fits together

Every module is a subclass of one base class, on its own thread, holding live references to the others. A new module gets storage, settings, scheduling, authenticated routes and health monitoring by inheriting them, and the agents can operate it straight away. The price is a shared blast radius, so the runtime isolates faults per thread, restarts critical modules, and has a separate watchdog program for the day the whole process dies.

```mermaid
flowchart LR
    Clients["Web dashboard<br/>Discord · mail<br/>devices"]

    subgraph proc ["One .NET 9 process"]
        direction LR
        Gate["OmniDefence<br/>+ KliveAPI<br/>one gate, one evaluator"]
        subgraph mods ["36 modules, one thread each"]
            direction TB
            Agents["Agents<br/>KliveAgent · Demiurge"]
            Work["Systems<br/>OmniTrader · OmniBlox<br/>Omniscience · Stratum · …"]
            Shared["Shared services<br/>KliveLLM · KliveRAG<br/>settings · scheduling · logs"]
        end
    end

    Outside["Models · markets<br/>Docker desktops<br/>hardware"]
    Dog["Watchdog<br/>separate program"]

    Clients --> Gate --> mods
    Agents -->|operate| Work
    Agents --> Shared
    Work --> Shared
    mods --> Outside
    Dog -.->|relaunches| proc
```

The [dashboard](https://github.com/Klivess/Klives-Management-Website) is its own Nuxt 3 / Vue 3 project of 114 pages.

## The systems

### OmniTrader: a trading terminal and a trading firm

The same strategy code runs in backtest, paper and live. Around it sits what a real desk needs: a [seven-layer risk engine](Omnipotent/Services/OmniTrader/README.md#22-risk-service) that must approve every order, an immutable ledger reconciled against the broker, and kill switches that survive a restart. Research has its own side: 92 indicators and a formula language, parameter sweeps, walk-forward and Monte Carlo tests, and an Alpha Lab that turns published papers into tested strategies. Market data comes from free sources, from Binance and SEC EDGAR to FRED and arXiv. [Guide →](Omnipotent/Services/OmniTrader/README.md)

### Omniscience: an archive that knows what it knows

5.7 million messages from linked conversations, searchable, with facts drawn from them that always carry their evidence. It maps who resembles whom, tracks how relationships move, and can simulate how someone writes, clearly labelled and never fed back as evidence. [Guide →](Docs/omniscience.md)

<a href="Docs/assets/readme/omniscience-people-map.png">
  <img src="Docs/assets/readme/omniscience-people-map.png" alt="A map of 630 people as coloured dots in six neighbourhoods named by writing habit, with no names shown" width="100%">
</a>
<p align="center"><sub>630 people placed by how they write: topics, tone, style and hours. Names are removed.</sub></p>

### Demiurge and KliveAgent: agents that run the place

**KliveAgent** operates the live platform. It has native tools and, where none fits, writes a script that runs inside the process against the real services, so a new module needs no new tool. **Demiurge** takes objectives that last weeks: a commander plans and delegates to workers, each team has its own Docker desktop that I can take over live, plans face an adversarial council, and everything needed to carry on is on disk rather than in a context window. [Full write-up →](Docs/agent-and-rag.md)

### OmniBlox: an autonomous game studio

It researches a Roblox game, builds it, tests it, draws its store page and launches it, on a budget of zero. It works from a library of 33,000 labelled 3D models, with its own reader and renderer for Roblox's file formats and a local engine for running tests. Two gates are mine alone: I play the build, and I approve the launch. [Guide →](Docs/omniblox.md)

<a href="Docs/assets/readme/omniblox-game.png">
  <img src="Docs/assets/readme/omniblox-game.png" alt="OmniBlox showing a pumpkin harvest game at its launch stage: the stage checklist, the generated store page and the game's icon" width="100%">
</a>
<p align="center"><sub>A game at the launch stage. The studio wrote the store page and composed the icon from the game's own world.</sub></p>

### OmniDefence: knowing who is at the door

Every request is recorded and every visitor classified, from verified crawler to vulnerability scanner. Hostile ones are slowed in a tarpit, sent to honeypots or blocked. The gate is working within a second of a restart, before the database has opened. 1.8 million requests so far. [Full write-up →](Docs/api-and-security.md#omnidefence)

<a href="Docs/assets/readme/omnidefence-map.png">
  <img src="Docs/assets/readme/omnidefence-map.png" alt="A world map of 325 visitors in seven days, coloured by class: vulnerability scanners, research scanners, scrapers, crawlers and people" width="100%">
</a>
<p align="center"><sub>Seven days of visitors by class. My own addresses are hidden.</sub></p>

### Stratum and KliveTech: past the edge of software

**Stratum** designs hardware: CadQuery parts whose mating faces come from a shared contract, collision checks on the real geometry, PlatformIO firmware, and gmsh / CalculiX stress analysis. **KliveTech** connects the devices that result, directly or through a relay, with live telemetry and firmware storage.

## Engineering worth a look

- **A cache that isn't on a timer.** Each response remembers which stores it read, and a write to any of them retires it. [How →](Docs/api-and-security.md#response-cache)
- **Every request, stage by stage.** Traces cover queueing, auth, the defence gate, the handler and compression, then join the browser's own timings into one waterfall. [How →](Docs/api-and-security.md#telemetry)
- **One gate for everything.** HTTP routes, batched calls and WebSockets go through the same evaluator, and a route can't be registered without naming its permission. [How →](Docs/api-and-security.md#the-gate)
- **One door for every model call.** KliveLLM routes each part of each system to its own model, prices every call, enforces budgets and protects prompt caches. [How →](Docs/klivellm.md)
- **Search that can't stall an agent.** Local embeddings and full-text search are fused by rank, and time out to nothing rather than hold up a reply. [How →](Docs/agent-and-rag.md#kliverag--shared-retrieval)

<a href="Docs/assets/readme/api-telemetry.png">
  <img src="Docs/assets/readme/api-telemetry.png" alt="API telemetry over 30 days: request count, latency percentiles and error rate, above one chart for each stage of a request" width="100%">
</a>
<p align="center"><sub>Thirty days of the API, split by stage. The median request takes 11 ms. The slow tail is heavy analytical reads, and this page is how they get found.</sub></p>

## How it grew

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="Docs/assets/readme/charts/growth-dark.svg">
  <img src="Docs/assets/readme/charts/growth-light.svg" alt="Lines of C# by month from April 2024: about 11,000 until early 2026, then rising to 385,000 of platform code and 144,000 of tests in December 2026" width="100%">
</picture>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="Docs/assets/readme/charts/systems-dark.svg">
  <img src="Docs/assets/readme/charts/systems-light.svg" alt="The 15 largest systems by lines of C#, led by Omniscience at 76,500, Demiurge at 58,800 and OmniTrader at 45,400" width="100%">
</picture>

## Every system

"Active" means running on my server. It doesn't mean finished, or supported for anyone else.

| System | What it does | Status |
|---|---|---|
| [KliveAPI](Docs/api-and-security.md) | HTTP and WebSocket surface, permissions, caching, telemetry | Active |
| [OmniDefence](Docs/api-and-security.md#omnidefence) | Visitor classification, blocking, tarpit, honeypots | Active |
| [Server Health](Docs/server-health.md) | Who uses the server's processor, memory and disks, two years of history, problems named with their cause | Built; not deployed yet |
| [KliveLLM](Docs/klivellm.md) | Model routing, call ledger, budgets, local models | Active |
| [KliveRAG](Docs/agent-and-rag.md#kliverag--shared-retrieval) | Search across agent history, knowledge, docs and the web | Active |
| [KliveAgent](Docs/agent-and-rag.md#kliveagent--the-platform-operator) | Operates the platform by chat, voice and Discord | Active |
| [Demiurge](Docs/agent-and-rag.md#demiurge--the-long-running-task-force) | Agent teams on objectives that last weeks | Built; teams paused for now |
| [Omniscience](Docs/omniscience.md) | Conversation archive, facts with evidence, people map | Active |
| [OmniTrader](Omnipotent/Services/OmniTrader/README.md) | Terminal, research lab, paper and live execution | Active on paper; live venues need credentials |
| [CS2 Arbitrage](Docs/cs2-arbitrage-bot.md) | Prices CS2 listings against real order books | Active |
| [OmniBlox](Docs/omniblox.md) | Autonomous Roblox studio | Three games in production, none public yet |
| [OmniTumblr](Docs/omnitumblr.md) | Runs Tumblr blogs, and learns what works | Active |
| [OmniGram](Docs/omnigram.md) | The same for Instagram, on the official API | Built; no account connected yet |
| [MemeScraper](Omnipotent/Services/MemeScraper) | Collects the media the publishers draw on | Active |
| [Stratum](Omnipotent/Services/Stratum) | Parts, assemblies, electronics, firmware, FEA | Works with local tools installed |
| [KliveTech](Omnipotent/Services/KliveTechHub) | Embedded devices, relays, telemetry | Active with hardware |
| [KliveLink](Omnipotent/Services/KliveLink) | Remote agent for my other machines | Active |
| [KliveGames](Omnipotent/Services/KliveGames) | Deploys and manages game servers | Active |
| KliveCloud, KliveMail, KliveChat | File storage with access lists, mail, chat rooms | Active |

<details>
<summary><strong>The other modules</strong></summary>

Account registry, host control, tripwires, notifications, settings, port forwarding, reachability monitoring, dashboard statistics, the Discord bot and its AutoGoat add-on, browser management, workout tracking, KliveMultiTool, the Discord reader that feeds Omniscience, and OmniTube (experimental).

</details>

## Measured

Counted at commit `38516ca3` on 23 December 2026. Lines are non-empty lines of C#.

| Measurement | Result |
|---|---:|
| Modules started by [`Program.cs`](Omnipotent/Program.cs) | **36** |
| Main project | **385,170 lines in 1,246 files** |
| Tests | **144,190 lines, 6,294 `Fact` and `Theory` declarations** |
| Last recorded full run, at `e28e6c05` | **9,375 passed · 0 failed · 66 skipped** |
| HTTP routes | **650+** (649 found by a text search that misses some) |
| Permissions | **205, in 5 tiers** |
| Commits | **1,621 since March 2024** |

The full run was made shortly before Omniscience's first engine and its tests were deleted, so the next one will count fewer.

## Build and test

```powershell
dotnet build Omnipotent.sln --nologo --verbosity minimal
$env:DOTNET_ROLL_FORWARD='Major'   # only if the .NET 9 runtime isn't installed
dotnet test Omnipotent.Tests/Omnipotent.Tests.csproj --no-build --no-restore
```

This is a personal research project, published to be read. Running it takes Windows, private configuration, service credentials and some of the hardware. It hasn't had an external security review: read the [security posture](Docs/api-and-security.md#security-posture--read-this-before-deploying-anything) before deploying any of it.

## Find your way around

| Area | Path |
|---|---|
| Startup | [`Omnipotent/Program.cs`](Omnipotent/Program.cs) |
| Runtime and base class | [`Omnipotent/Service Manager/`](Omnipotent/Service%20Manager) |
| Modules | [`Omnipotent/Services/`](Omnipotent/Services) |
| Profiles, permissions, sessions | [`Omnipotent/Klives Management/`](Omnipotent/Klives%20Management) |
| Tests | [`Omnipotent.Tests/`](Omnipotent.Tests) |
| Watchdog | [`OmnipotentProcessMonitor/`](OmnipotentProcessMonitor) |

**Built with** C# and .NET 9, SQLite with FTS5, WebSockets, Roslyn, Jint, ONNX Runtime, LLamaSharp, Docker, VNC, CadQuery, PlatformIO, gmsh and CalculiX. The dashboard is Nuxt 3, Vue 3 and TypeScript.

**Related:** [Klives Management Website](https://github.com/Klivess/Klives-Management-Website), the dashboard · [KliveTech-Ecosystem](https://github.com/Klivess/KliveTech-Ecosystem), the Arduino/C++ device library · [HevySharp](https://github.com/Klivess/HevySharp), a .NET wrapper for the Hevy API
