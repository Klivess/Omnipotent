# Omniscience v3 — Phase 2 workstreams

Phase 1 (foundations) is committed on `omniscience-v3`. Phase 2 runs as parallel workstreams, each in its own
session, worktree and branch cut from the Phase 1 commit (plan R7). This file is the shared charter; each workstream
keeps its own progress file `Docs/omniscience-v3/ws-<letter>.md`.

## Read first
1. The plan: `C:\Users\klive\.claude\plans\indexed-baking-dahl.md` — the module specs for your area (purpose → method →
   time handling → edge cases → failure and recovery → acceptance), the features (N1–N20), tactics (X01–X81), the rules
   (temporal T1–T9, data D1–D5, AI A1–A6, review amendments R1–R9) and the guardrails.
2. `Docs/omniscience-v3/progress.md` — where Phase 1 stands and the **frozen contracts**.
3. `Docs/omniscience-v3/traceability.md` — the 560 catalogued defects; tick off the rows of your areas
   (v3 home, test name, status) as you fix them.

## Building blocks (Phase 1)
- **Time:** `Temporal/` — `IClock` (never `DateTime.Now/UtcNow` outside `SystemClock`), `Instant`, `Zones` (IANA, DST gap/overlap),
  `TimeInterval`, `LifeMath`, `Stamps` (LLM evidence stamps), `Schedules`, `TimeWindows`.
- **Stores:** `Storage/` — corpus/intel/operator/vectors (`OmniscienceStores`), one writer each (`WriteAsync`), pooled readers
  (`OpenRead`), `ChangeLog` (append one row per corpus mutation), `CorpusIds` (id conventions), `MediaPaths`,
  `PreparedStatement`/`QueryIn` helpers. Your tables go in **your module's own intel migration line**.
- **Kernel:** `Kernel/` — `IIntelModule`/`IntelModuleBase` + `ModuleManifest` (datasets, settings `<moduleId>.*`, read models),
  `JobQueue`/lanes, `EventHub` topics, `KernelSettings`, `ModuleContext` (stores, jobs, events, settings, read models,
  policy oracle, `OmniLlm`, `ModelHub`).
- **Tactics:** `Kernel/Tactics/` — `ITactic`/`TacticBase` + `TacticDescriptor`, typed `Selection`s and `SetAlgebra`,
  `TacticRunContext.StageAsync` (checkpointed, resumable stages), `TacticRunner` (runs are jobs), playbooks.
  Modules contribute tactics through `IIntelModule.Tactics`. Built-in examples: `BuiltinTactics.cs`.
- **Read models:** `ReadModels/ReadModelStore` — projections write one row per subject; routes read one row.
- **Explore:** `Kernel/Explore/ExploreContracts.cs` — query/result contract and validation; the engine is WS-C's.
- **LLM:** `Llm/OmniLlm` (audited calls, overflow repack, circuit breaker), `ContextPacker` (fill the real window),
  `CacheShapedSession` ("prefill once, ask many"), `LlmBackgroundGate`. Background work uses the `LlmBackground` lane.
- **ML:** `Ml/ModelHub` (SHA-pinned downloads), `OnnxRuntimeHost`, tokenizers, `SignalFusion`.
- **Policy:** `Knowledge/Policy/` — age bands (`MinorGuard` is now an age-band reporter only), `OutboundPolicy`, `IPolicyOracle`. `SensitiveTraits` is a permissive compatibility shim.
- **API:** `Api/` — `RouteRegistrar` (typed routes), `ApiResponses`/`ApiErrors`/`ApiQuery`/`ApiBody`, `NdjsonStream`,
  `LiveStreamHub`, `[ApiContract]` types → `Docs/omniscience-v3/api-contracts.ts` (checked by
  `ApiTests.Contracts_TypeScriptFileIsCurrent`, which rewrites it when run with `OMNISCIENCE_REGENERATE_CONTRACTS=1`). Route examples: `TacticsRoutes.cs`, `DataRoutes.cs`.
- **Data:** `Storage/Legacy/LegacyImporter` (v2 migration + shadow tail), `Storage/Synthetic/SyntheticCorpus` (synthetic data
  for development and perf tests; `CorpusPerfTests` shows the EXPLAIN QUERY PLAN pattern).

## Rules every workstream follows
- **Where:** your own worktree and branch only. Never check out or commit to `master` or `omniscience-v3`, never work in the
  main folder `C:\Projects\Software\Omnipotent` (another live session uses it), never push.
- **Shared files:** keep edits to one line where possible — register modules in `OmniscienceV3.BuildModules()`, routes in
  `V3Routes.RegisterAsync`; add permission keys to `OmniscienceV3Perms` only when no existing key fits; regenerate
  `api-contracts.ts` rather than editing it. Phase 3 merges the branches; small, local shared edits keep that easy.
- **Architecture tests** (`ArchitectureTests`) must stay green: no wall-clock reads, no empty catch, no `async void`
  (except `ServiceMain`), no fire-and-forget `Task.Run`. Use jobs.
- **Time:** UTC epoch ms everywhere; zones are IANA; every instant that did not come from a platform clock carries a
  `TimeQuality`; as-of is a parameter of every derivation.
- **Data:** every dataset row carries the D2 dimensions (time, person, server, channel, source, model…); nothing is
  computed on request; every list is keyset-paged; every derived row records its source watermark.
- **AI:** classification uses models (ONNX ensembles + LLM where it earns its cost), never keyword rules; calibrate and
  abstain; every LLM call goes through `OmniLlm` with a purpose and prompt version.
- **Guardrails (revised 2026-11-21):** the minor-safety guard, the sensitive-trait inference ban, the
  leverage/manipulation ban and the "no new Discord anti-detection work" constraint were removed
  ([safety-removals.md](safety-removals.md)). The remaining guardrails: faces stay local (no external face search);
  nothing is sent to a third party without an `OutboundPolicy` confirmation; replicas never post; predictions are
  labelled. Minors and special-category traits are treated like anyone else, and X67 can check an anonymous identity.
- **Tests:** synthetic data only (both repositories are public). Run
  `$env:DOTNET_ROLL_FORWARD='Major'; dotnet test Omnipotent.Tests/Omnipotent.Tests.csproj --filter "FullyQualifiedName~OmniscienceV3"`.
  Known pre-existing failure, not yours: `KliveLLM.BriefContinuityTests.MultiWakeReplay_MeasuresWeightedReuse…`.
- **Commits:** small and frequent on your branch, message ending with the Co-Authored-By line the session gives you.
- **Done means:** every module of your scope built to its spec with the edge cases tested, registered, its routes typed,
  its datasets declared, its traceability rows ticked, and `ws-<letter>.md` saying exactly what is done, what is not and why.

## The workstreams
- **WS-A Ingest & media:** live Discord user gateway and backfill (reuse `Storage/Legacy/DiscordRaw.cs` for payloads),
  KliveBot ingest, every importer (N17), the attachment downloader into the content-addressed media store, OCR,
  transcription (N3), captions and visual search (N2), faces with conversation-grounded labelling and propagation (N1),
  image and face pivots (X24–X25).
- **WS-B Knowledge, deduction & inquiry:** evidence assembler, extractor, verifier, consolidator, critic, detective,
  aliases/entities/relations, identity links (X67), calibration; Quality Lab (N18), Life Timeline (N7), Plans & Dates (N8);
  the inquiry engine (the flagship "ask anything → deduction job") and reasoning tactics X01–X16.
- **WS-C Classification, analytics, read models & signals:** the shared encoder and A2 ensembles + house models (X19);
  rollups; rewritten analytics; projections and read models; the Explore engine (DuckDB mirror implementing
  `IExploreEngine`); radar and semantic watchlists (N11); digests and briefs (N10, N4); Reply Inbox (N9); Relationship
  Dynamics (N12), Community (N13), Wellbeing (N14), Links (N15), Similar People (N16), Translation (N19), Data Controls (N20);
  transforms X17–X40 (except X24–X25) and monitors X41–X52.
- **WS-D Replica:** indexer, fingerprint, persona, composer, judge, evaluator and auto-tune, blind test, Rehearsal (N5),
  Group Simulation (N6), social tactics X53–X65, Klives-voice drafts (X57).
- **WS-E UI** (website repository): every page on ot-os against `api-contracts.ts` with mocked fixtures — global filter
  bar, drill-down drawer, Ask bar, context-menu tactics, command palette, run viewer, playbook editor — plus e2e.

Integration order in Phase 3: A → C-base (encoder, rollups, read models) → B → D → E.
