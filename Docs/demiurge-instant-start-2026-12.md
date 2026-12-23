# Demiurge: instant start and approvals that never freeze a Steward (23 December 2026)

Klives' report: a new Steward does nothing for a long time, and nothing says when or why. The causes come
from reading the code; there was no access to the live server.

## Why a new Steward sat still

- It was created in **Planning** and could not do real work until Klives approved its Grand Plan.
- Its first wake was ordinary background work: it queued behind the fleet's conversation budget and other
  agents' LLM turns, after the Discord channel had been created.
- Submitting the plan, like every approval, **froze the whole Commander** with no time limit. It did not read
  messages meanwhile, and the watchdog and the follow-up wake were off while any card was open.
- An answer given after a restart or a cancelled wake was saved but never carried out.
- The page said "Running submit_grand_plan" or "Thinking" for all of this.

## What happens now

- **Start.** A Steward is Active from creation. Its first wake skips the fleet budget, its first turn goes
  ahead of background work, and Discord follows in the background. A Steward still in Planning is activated
  by the next keepalive.
- **Plans take effect when submitted.** `PlanApprovalRequired` (default off; system or per Steward) brings the
  Planning phase and the approval back. Adopted plans and accepted risks are recorded as the Commander's.
- **Approvals.** An agent waits 60 seconds, or until Klives sends a message, then gets `APPROVAL_PENDING` and
  goes on with other work. That is never an approval. `Demiurge.ApplyLateDecisionAsync` carries out a later
  answer once and tells the agent that asked, quoting the request. The effect is stored on the gate
  (`StewardGateEffect`); older cards are read from their title. The same request opens one card.
- **Safety nets stay on while a card is open.** Watchdog, momentum and keepalive run. When a wake finds nothing
  to do without the answer, check-ins slow to one an hour. Only an open "Complete the Steward?" card lets a
  Steward rest, and a message or Discuss from Klives takes that card back.
- **Completion check.** Before Klives is asked, a model that did none of the work compares the goal with the
  recorded evidence. It can send the Commander back twice; after that the open points go on the card. If the
  check cannot run, Klives decides without it.
- **Momentum** also follows up on ready plan milestones, not only on step-ledger steps.
- **Messages to a worker** get an instant reply and an urgent wake, as messages to the Commander do.
- **The schedule** tells apart thinking, queued for an LLM slot, waiting for Klives and held by a fleet halt.

## Limits

- Three AIRouter slots serve the fleet. A new Steward goes first in the queue; it cannot interrupt a running turn.
- An agent still reads messages between its steps, so a long tool call delays its own answer (not the instant reply).
- If the process dies in the moment between saving an answer and carrying it out, the effect is not replayed.
  The answer still shows in the Commander's next wake.
