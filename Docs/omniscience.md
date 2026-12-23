# Omniscience

Omniscience is the local archive of linked conversations and what can be worked out from it: who people are, what is known about them and on what evidence, how they relate, what needs an answer, and clearly labelled simulations of how someone writes. Raw messages, facts, operator notes and generated replica chats are stored apart, and generated text never becomes evidence.

Since 2026-12-23 there is one engine. It was built as "Omniscience v3" beside the first one and keeps that name in code (`OmniscienceV3`), in its routes (`/omniscience/v3/*`) and in its data folder; everywhere a person reads it, it is "Omniscience". The design notes are in [omniscience-v3/](omniscience-v3/progress.md).

## The two services

| Service | Folder | What it does |
|---|---|---|
| `OmniscienceV3` | `Omnipotent/Services/OmniscienceV3/` | The engine: stores, jobs, extraction, search, tactics, signals, replicas, API |
| `OmniscienceCapture` | `Omnipotent/Services/OmniscienceCapture/` | Reads Discord through the linked accounts and KliveBot, and nothing else |

`OmniscienceCapture` is what is left of the first Omniscience. The engine has no reader of its own for linked accounts, so the old reader stayed as a small feeder: it writes messages, attachments, edits, deletes, reactions, presence and typing into `omniscience.db`, and the engine's `ingest.legacy` module copies what is new every two minutes. It prunes its own event streams once a day (`OmniscienceEventRetentionDays`; its settings are still saved under "Omniscience") and has no routes: accounts are managed on the Sources page.

Both start with the server and there is no switch between engines. The engine opens its stores and brings its schemas up to date at every start; until it is done its routes answer 503 with the stage it is at.

## Data

| What | Where |
|---|---|
| The engine's stores (`corpus`, `intel`, `operator`, `vectors`), models, imports inbox | `SavedData/Omniscience/v3/` |
| What capture writes, including the encrypted account tokens | the first Omniscience's database, in `SavedData/Omniscience/` |

The first engine's facts, profiles, replicas and fidelity runs stay in its database and are not read. What Klives entered there (tiers, pins, notes, watchlists, saved questions, replica chats, identity decisions) is imported once more by the first pass after the switch. After that pass the import of operator data is closed (`operator:closed` in `legacy_import_state`), so changes made in the engine stand.

## Alerts

Alerts, reply reminders, notices and digests are on the website only (Signals, Digests, and the Brief). The first engine's Discord messages for radar hits, watchlists and the daily briefing stopped with it.

## API

Every route is under `/omniscience/v3/`; the contract is [api-contracts.ts](omniscience-v3/api-contracts.ts), generated from the C# types by the test `Contracts_TypeScriptFileIsCurrent`. The Discord accounts are at `sources/accounts` (list) and `sources/accounts/{add,remove,backfill}`; a token is checked with Discord, stored encrypted and never returned. The first engine's routes (`/omniscience/persons`, `/omniscience/workspace/*`, `/omniscience/replica/*` and the rest) are gone.

KliveAgent reaches the engine through the `omniscience_v3` tools, and KliveRAG indexes it through `OmniscienceV3Connector`; message search is federated at query time.

## Website

The pages are at `/omniscience` and below. Links to the first console (`/omniscience?view=…`), to the pages before it (`/omniscience-person` and so on) and to `/omniscience-v3/*` are sent to the page that has the same thing now (`scripts/omniscience/legacyLinks.ts`).

## Verification

```powershell
$env:DOTNET_ROLL_FORWARD='Major'
dotnet test Omnipotent.Tests/Omnipotent.Tests.csproj --filter "FullyQualifiedName~Omniscience"

cd C:\Projects\Websites\klives-management-website
npx vue-tsc --noEmit
npx playwright test omniscience
```

Tests use synthetic people only.
