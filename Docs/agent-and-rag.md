# Agents and retrieval

Three modules make up the AI layer, and they are deliberately different shapes:

| Module | Shape | Runs for |
|---|---|---|
| **KliveAgent** | Single conversational agent: native tools, plus scripts it writes itself | Seconds to minutes |
| **Demiurge** | Multi-agent task force with its own containers and budgets | Days to weeks |
| **KliveRAG** | Retrieval service, no agency of its own | Continuous indexing |

For KliveAgent's loop in full detail — prompt assembly, parsing, guardrails, the shipped-versus-open
status of each hardening phase — see
[`AGENT_ARCHITECTURE.md`](../Omnipotent/Services/KliveAgent/AGENT_ARCHITECTURE.md), which is
maintained alongside the code. This document covers how the three fit together.

## KliveAgent — the platform operator

Source: [`Omnipotent/Services/KliveAgent/`](../Omnipotent/Services/KliveAgent)

KliveAgent is not a coding agent for the Omnipotent source. It is an operator for the **running**
platform: an assistant that reads live service state, calls module methods, pulls logs, spawns
background work and remembers what it did.

Its distinguishing decision is the action surface. Most agents are given only a fixed set of
JSON-schema tools. KliveAgent has those for common work and, where none fits, **writes a script**:
`execute_js` runs its JavaScript in-process against the live service graph, through
[`KliveAgentJsEngine`](../Omnipotent/Services/KliveAgent/KliveAgentJsEngine.cs) (Jint, a JavaScript
interpreter written in .NET). Scripts reach the same live services any module uses to reach its
neighbours (see [the runtime doc](service-runtime.md)).

```mermaid
flowchart LR
    P["Context<br/>repo map · memories · history<br/>each on its own budget"] --> M["Model"]
    M -->|tool call| T["Native tool"]
    M -->|execute_js| J["Script in-process<br/>live services"]
    T --> O["Observation<br/>cut to budget"]
    J --> O
    O --> M
    M -->|no action left| A["Answer"]
```

The consequence is that **the tool catalogue is the platform itself**. Adding a module adds agent
capability with no tool definition, no schema and no registration. One script can do discovery,
action and logging in a single step, which a fixed tool list cannot express without several
round trips.

**Why JavaScript.** Until 22 November 2026 the scripts were C#, compiled by Roslyn. On the live
server 44% of them failed, most at compile time, where C#'s static types met the platform's internals,
and each failure cost a model round trip. JavaScript has nothing to compile and binds members at run
time. A runaway script can also be stopped at its deadline, where a timed-out C# script could only be
abandoned.

The trade-off that remains: scripts run inside the platform's own process, not in an isolated sandbox.
Local models and prose replies still use a text protocol, so its parser stays alongside native tool
calling.

A second engine is built and sits behind the `KliveAgent_Engine` setting (default `v1`). A run there
ends only through an explicit `finish`, which a separate check has to accept.

What surrounds the loop:

- **Context budgeting** — [`KliveAgentContextBudget`](../Omnipotent/Services/KliveAgent/KliveAgentContextBudget.cs)
  assigns separate budgets to the repo map, memories, conversation history, per-script output and
  replayed prior scripts. History turns are scored by recency plus keyword overlap and greedily fitted;
  the oldest are compacted into a summary rather than dropped.
- **Persistent memory** — [`KliveAgentMemory`](../Omnipotent/Services/KliveAgent/KliveAgentMemory.cs)
  gives cross-conversation recall, BM25-ranked, deduplicated on save.
- **Run budgets** — a per-run token *and* wall-clock budget warns at 80% and force-finalises at 100%.
  There is deliberately no fixed iteration cap: a task takes the steps it needs, and cost is what is
  bounded.
- **Breakers** — a two-strike breaker on no-op or malformed-envelope turns, plus an external
  zero-progress stall watchdog.
- **Scheduling** — the agent can schedule its own future work, giving it prospective memory rather
  than only reactive turns.
- **Streaming** — token streaming to the dashboard, including an immediate acknowledgement while
  data-gathering scripts run concurrently.

Each route names its own `kliveagent.*` permission (see [permissions](api-and-security.md#permissions)).
Over Discord it answers only its owner; anyone else reaches the plain chatbot.

The website chat accepts files through the picker or drag and drop. It streams each file to
`PUT /kliveagent/attachments/upload` with `conversationId`, `name`, and `contentType` query
parameters, then passes the returned IDs as `attachmentIds` to `POST /kliveagent/chat`.
Uploads are bound to their conversation, limited to 100 MB each and eight files per message,
and recorded in durable conversation history. Small text files enter the prompt; other files
are available to the agent at their local paths. Images enter the vision message directly.
Video is decoded with the bundled FFmpeg/FFprobe executables (or ones on `PATH`) and sampled
into up to eight frames across its duration. Image and video turns require a vision-capable
remote model with native tool calling. The original files remain downloadable through
`GET /kliveagent/attachments/download`.

Each successful KliveAgent model call also writes provider-reported prompt-cache and latency
telemetry, without storing prompt content. `GET /kliveagent/stats/prompt-cache?range=30d`
uses the same cache analytics calculations as Demiurge; the KliveAgent analytics view shows
hit rates, reusable-prefix efficiency, provider breakdown, time series, and recent calls.

## Demiurge — the long-running task force

Source: [`Omnipotent/Services/Demiurge/`](../Omnipotent/Services/Demiurge)

Where KliveAgent handles a request, Demiurge owns an objective for weeks. A
[`StewardCommanderRunner`](../Omnipotent/Services/Demiurge/StewardCommanderRunner.cs) plans and
delegates; [`StewardSubAgentManager`](../Omnipotent/Services/Demiurge/StewardSubAgentManager.cs)
staffs workers against milestones, mixing bounded "task" missions with ongoing "standing" ones.

The hard problems here are not prompting problems. They are the ones any autonomous system hits once
it runs unattended for longer than a context window:

**Continuity.** Agents wake, work a slice, and sleep. Everything that matters is in durable stores —
event logs, digests, a plan of record, budget ledgers, observables — so the next wake reconstructs
state rather than inheriting it. `StewardWakeCycle`, `StewardDigestStore` and `StewardLoopRecovery`
carry that.

**Not repeating itself.** A journal of tool calls plus convergence detection
(`StewardToolCallJournal`, `StewardToolCallConvergence`) catches an agent re-running the same failing
action across wakes, which is invisible within any single wake.

**Bounded cost.** `StewardBudgetLedger` and `StewardTokenUsageStore` track spend per Steward;
`StewardTierRouter` routes work to a model tier proportional to its difficulty rather than sending
everything to the largest model.

**A coherent tool surface.** Related tools fold into one definition with an `op` parameter
([`StewardToolFacade`](../Omnipotent/Services/Demiurge/StewardToolFacade.cs)), so a capability group
reads as one vocabulary rather than a dozen sibling names. Folding is presentation only: every call
is unfolded back to its canonical `(name, arguments)` pair before contract validation, tier gating,
auditing and dispatch. There is no cap on the number of offered definitions — a new capability is
added as whichever shape fits it, a new tool or an op on an existing group.

```mermaid
flowchart TB
    O["Owner"] <-->|"goal · gates · chat"| C["Commander<br/>plans and delegates"]
    Co["Council<br/>argues against the plan"] --> C
    C --> W1["Worker: task mission"]
    C --> W2["Worker: standing mission"]
    W1 --> D["Docker desktop<br/>browser and shell, over VNC"]
    W2 --> D
    O -.->|can take over live| D
    C <--> S[("On disk<br/>event log · digests · plan<br/>budgets · observables")]
    W1 --> S
    W2 --> S
```

**Real environments.** [`Containers/`](../Omnipotent/Services/Demiurge/Containers) gives each Steward
an isolated Docker desktop, reachable over VNC. Agents get a browser and a shell; the owner can take
over the same desktop live from the dashboard to clear a CAPTCHA or an OAuth prompt.

**Human checkpoints.** `StewardGateManager` and `StewardGrandPlanStore` stop the task force at
plan approval, spending and escalation — not at every step. `StewardCouncilRunner` runs adversarial
review of a plan before it is committed.

## KliveRAG — shared retrieval

Source: [`Omnipotent/Services/KliveRAG/`](../Omnipotent/Services/KliveRAG)

Both agents share one retrieval service, which is local and free to run: MiniLM ONNX embeddings, a
SQLite store with an FTS5 lexical leg alongside BLOB vectors, brute-force cosine similarity, and a
self-hosted SearXNG container for web search — no external API keys.

**Hybrid retrieval.** Embedding search and FTS5 search run in parallel, fuse by Reciprocal Rank
Fusion, then get a recency boost and a per-document diversity cap. Lexical search alone misses
paraphrase; vector search alone misses exact identifiers and error strings. Fusion is cheaper and
more robust than tuning either one.

**Connectors** index incrementally by watermark and hash: Demiurge event logs and digests (live, and
across Stewards), KliveAgent conversations and memories as turn-pair chunks, Omniscience's distilled
knowledge, repository markdown, and TTL'd cached web pages. Omniscience's raw message corpus is
**federated at query time** rather than re-embedded — it already has its own index, and duplicating it
would double storage for no recall gain.

**Delivery is both push and pull.** A budgeted `[Relevant Knowledge]` block is auto-injected into
KliveAgent's system prompt and into Demiurge wake seeds, *and* both agents get explicit
`search_knowledge`, `read_knowledge_doc`, `web_search` and `web_fetch` tools. Auto-injection races a
~300–400 ms timeout and **fails soft**, returning empty: retrieval degrading must never be able to
stall a turn.

A background embed queue, live connector scans and a nightly sweep keep the index current and evict
expired web documents.

## How they compose

```mermaid
flowchart LR
    KA["KliveAgent"] --> SG["Live services<br/>in-process scripts"]
    KA --> R["KliveRAG<br/>hybrid recall"]
    DE["Demiurge"] --> R
    R --> I["Own index<br/>histories · knowledge · docs · web"]
    R -.->|asked at query time| OM["Omniscience"]
    KA --> L["KliveLLM<br/>routing · budgets · ledger"]
    DE --> L
```

Nothing here is a wrapper around a single model call. The model is one component inside a runtime
that owns the context budget, the action surface, the durable state and the cost ceiling — and each
of those exists because the version without it failed in a specific, observed way.
