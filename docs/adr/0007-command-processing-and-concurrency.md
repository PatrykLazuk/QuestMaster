# ADR-0007: Command processing and concurrency

- **Status:** Accepted
- **Date:** 2026-11-19
- **Decider:** PatrykLazuk (tech lead)
- **Issue:** #13
- **Spec:** [§10 Live sync behavior](../../SPEC.md#10-live-sync-behavior) (S-1 to S-6, S-12), [F7 Idempotent, ordered commands](../../SPEC.md#6-user-stories-and-acceptance-criteria), [§13 Non-functional requirements](../../SPEC.md#13-non-functional-requirements) (NFR-07, NFR-10, NFR-15, NFR-23), [§14 What can go wrong](../../SPEC.md#14-what-can-go-wrong) (RISK-02, RISK-03, RISK-08)

## Context

In plain words: every change at the table is a **command**, such as "roll a Dexterity check" or "take 7 damage", and the server is the one scorekeeper (SPEC §10). This ADR decides how the scorekeeper takes commands one at a time, recognizes a command it has already handled, stops floods, and says no.

The requirements:

- **One at a time per campaign.** A campaign's commands are processed in arrival order (S-3, F7.2). The GM's "take 7 damage" and the player's "heal 3", sent in the same second, both apply (RISK-08).
- **One transaction, numbered under the lock.** The state change, the roll, the log entry and the events are stored in one transaction before the acknowledgement (S-4, NFR-07). Each event gets the campaign's next `seq` inside that transaction, under the campaign lock, so `seq` order equals commit order. Otherwise catch-up could skip an event that commits late (S-5, RISK-03).
- **Idempotency.** Every command carries a client-generated `commandId`. A repeat returns the stored outcome and creates no new event (S-6, F7.1, RISK-02).
- **Authorization on every call:** membership, role, ownership and state preconditions (S-2, NFR-10).
- **A rate limit:** more than 10 commands per second from one user are rejected with "Slow down" (F7.5, NFR-15).
- **Observability:** `commandId`, `campaignId` and `seq` on every log line about a command, and metrics for command latency and rejections by reason (NFR-23).
- **Nothing in memory is needed for correctness** (S-12). An acknowledged command survives a restart (NFR-07).

Constraints from earlier ADRs: the transaction and lock logic stays visible instead of hidden behind an abstraction (ADR-0001, Context point 2); a dependency must earn its place and carry no history or risk of turning commercial (ADR-0001, Decision 3); a request can be followed with Go to Definition (ADR-0014, rule 5, which names this ADR).

How commands reach the server is decided in [ADR-0006](0006-live-sync-protocol.md), and how they are stored in [ADR-0008](0008-persistence-model.md).

## How one command flows

The six decisions below combine into one flow. It answers "what happens when a phone sends a command" across all three ADRs. Names are sketches, settled in #17.

```
hub method or HTTP endpoint                                         ADR-0006, Decision 1
  → CommandPipeline.Execute(user, command, handler)
     1. rate limit: at most 10 commands per second per user   → Rejected(SlowDown)            Decision 4
     2. BEGIN; SET LOCAL lock_timeout = '5s';
        SELECT … FROM campaigns WHERE id = @campaignId FOR UPDATE                              Decision 1
     3. is commandId already stored?
          same user, same command type → return the stored outcome                            Decision 3
          otherwise                    → Rejected(CommandIdConflict)
     4. authorize: membership, role, ownership                → Rejected(Forbidden)           S-2, NFR-10
     5. handler: validate the input, load the state, call QuestMaster.Rules,
        check the rule preconditions                          → Rejected(<reason>)            Decision 6
     6. store the state change, the roll, the CommandRecord and the events;
        each event gets seq = ++campaigns.last_seq                                             S-4, S-5
     7. COMMIT
  → return Accepted to the caller: this is the acknowledgement                                 S-4, F7.3
  → send the events to permitted users                                                         ADR-0006
```

- A rejection in steps 1 to 5 stores nothing (Decision 3).
- Every log line inside the pipeline carries `commandId` and `campaignId`, and `seq` once it is assigned (NFR-23).
- Sending to other users happens after the commit and never undoes or fails the command (ADR-0006, Decision 4).
- Authorization runs under the lock, not before it. Removing a member is itself a command in the same queue, so a check under the lock can't race with a removal ("removed, but still managed to roll").

## Decision 1: A campaign's commands wait for a lock on its row

In plain words: there is one pen for the campaign's book, and whoever wants to write waits until the previous writer puts it down.

### Options considered

| | **A. Row lock on the campaign** (`SELECT … FOR UPDATE`) | **B. PostgreSQL advisory lock** (`pg_advisory_xact_lock`) | **C. In-process queue per campaign** (for example a `Channel` per campaign) |
|---|---|---|---|
| How it works | the transaction locks the campaign's row until it commits or rolls back | the transaction locks a number derived from the campaign id | one worker per campaign takes its commands from a queue in memory |
| Fit with S-5 (`seq` under the lock) | natural: the locked row holds `last_seq`, which the command increments | yes | only while exactly one server instance runs |
| After a restart, or with two instances | works | works | two instances have two queues that don't see each other, and the queue is state in memory (S-12) |
| Visible and testable | one SQL statement, tested against a real PostgreSQL (ADR-0013) | the key is a `bigint` derived from a UUID, so collisions are possible, and the lock is invisible in the schema | multithreaded code to write, test and shut down cleanly |

### Decision

**Option A.** The tech lead's reason: there will not be many users, and keeping one source of truth at all times matters most.

- The pipeline takes the lock as the first statement of the transaction, before it reads anything else, and holds it until commit or rollback. Every command therefore sees the result of the previous one.
- `SET LOCAL lock_timeout = '5s'` bounds the wait. In normal play a command holds the lock for milliseconds, so a 5-second wait means something is wrong. The wait then fails with an exception (Decision 6): the command is not acknowledged, and the client may retry it with the same `commandId`. How the client retries is decided in ADR-0012.
- The lock is per campaign, not per character. S-3 allows this ADR to relax it to per character. We keep it per campaign: `seq` is per campaign anyway, a campaign has at most 10 members (NFR-05), and commands are short.
- The server does not retry by itself: EF Core's retrying execution strategy (`EnableRetryOnFailure`) stays off. With a transaction opened by our code it would have to wrap the whole command, and a retry from the client is already safe through idempotency (Decision 3).
- **Commands that create or enter a campaign** arrive over HTTP (ADR-0006, Decision 1). `campaign.create` has no campaign row to lock yet. The new campaign's first event gets `seq` 1, and duplicates are caught by the unique `commandId` (Decision 3). `member.join` takes the lock of the campaign being joined, like any other command.

## Decision 2: The character's version is a safety net against writes outside the pipeline

In plain words: optimistic concurrency is a check at save time: "has anyone changed this record since I read it?"

### Options considered

| | **A. `Character.version` as the EF concurrency token** | **B. PostgreSQL's hidden `xmin` column as the token** | **C. No safety net** |
|---|---|---|---|
| Cost | one line of EF configuration; `version` exists anyway (S-8) | no column of our own, but tied to PostgreSQL internals and invisible in the model | none |
| What it catches | a change to a character that did not go through the pipeline | the same | nothing: such a change would be silently overwritten |

### Decision

**Option A.** Under the lock of Decision 1 a conflict should never happen. If one does, something wrote outside the pipeline, which is a bug or an attempt to tamper with the data. The tech lead's reason: conflicts must be avoided at any cost, and this also adds to security.

- The save fails loudly: EF throws `DbUpdateConcurrencyException`, the transaction rolls back, the command is not acknowledged, and the error is logged (Decision 6). The conflict is never resolved by retrying or merging.
- Campaigns are protected by the lock itself. Rolls, events and command records are added, not changed, by normal commands, so they need no token. M5 revisits this when undo marks a roll as reverted (F8.5).

## Decision 3: Processed commands are stored in the same transaction

### Options considered

| | **A. A `CommandRecord` table, checked under the lock, in the same transaction** | **B. An external cache, such as Redis** | **C. A cache in the server's memory** |
|---|---|---|---|
| Atomic with the change | yes: the record commits or rolls back together with the change | no: two stores, so a crash between the two writes loses the record, or keeps one for a change that never happened | no |
| After a restart | kept | kept, if configured to persist | lost (S-12) |
| New infrastructure | none | a service to run, secure and back up | none |

### Decision

**Option A.**

- Each accepted command stores a `CommandRecord` ([ADR-0008](0008-persistence-model.md)) in the same transaction as its change. `commandId` has a unique index.
- After taking the lock, the pipeline looks the id up. For a repeat from the same user with the same command type, it returns the stored outcome unchanged (for a roll: the same roll, D7.3) and stores nothing new. An id that is already stored for another user or another command type is rejected with `CommandIdConflict`, so nobody can read someone else's outcome, such as a GM-only roll, by reusing an id.
- **Only accepted commands are stored.** A rejected command leaves no record, and its retry is evaluated again. If the conditions changed in between, the retry can succeed. That is acceptable: a client retries only when an acknowledgement was lost, usually within seconds, and a "Slow down" rejection must not be remembered anyway.
- The unique index is the final guarantee where the lock does not order the duplicates: two copies of `campaign.create` (no row to lock yet), or one id reused in two campaigns. The second insert fails, and the pipeline then answers as for a repeat: the stored outcome, or `CommandIdConflict`.
- Retention: for the campaign's lifetime. The same records are the change log and the basis for undo (SPEC §11, F8), which more than covers the 24 hours of F7.1. What deleting an account removes is OQ-3.
- Whether a repeat with the same id but a different payload is also rejected is settled in #17.

## Decision 4: The rate limit is the pipeline's first step

### Options considered

| | **A. In the pipeline, with .NET's built-in `System.Threading.RateLimiting`** | **B. ASP.NET Core's rate limiting middleware** | **C. A hub filter (`IHubFilter`) for the hub, plus the middleware for HTTP** |
|---|---|---|---|
| Hub calls | covered | not covered: the middleware sees the HTTP request that opens a connection, not the calls made over it | covered |
| Commands over HTTP (`campaign.create`, `member.join`) | covered | covered | covered, by the middleware |
| Where the rule lives | one place, next to the other command steps | one place, but it misses most commands | two places for one rule |

Microsoft documents no built-in rate limiter for hub calls; the documented way to run logic around them is a hub filter ([hub filters](https://learn.microsoft.com/en-us/aspnet/core/signalr/hub-filters)).

### Decision

**Option A.** A `PartitionedRateLimiter` with one partition per user and a limit of 10 commands per second (the tech lead: in this app that is already a lot). It runs before the transaction, so a flood never reaches the database, and its rejection (`SlowDown`) is not stored (Decision 3).

- The counters live in memory. That is fine under S-12: the limit protects against abuse, it does not make results correct. After a restart the counters start again, and with several instances each instance counts on its own.
- The algorithm (fixed window, sliding window or token bucket) is chosen in #17, where a test pins the behavior.
- Join attempts per IP address (NFR-15) are a separate limit on one HTTP endpoint. They use the ASP.NET Core middleware (#18).
- `System.Threading.RateLimiting` is part of .NET since .NET 7, so no package is added.

## Decision 5: Plain handlers, no mediator

In plain words: a mediator is a telephone exchange. Code hands a command to the exchange, and the exchange finds who handles it. The alternative is calling the handler directly.

### Options considered

Checked on 2026-11-18.

| | **A. MediatR 13 or later** | **B. Mediator** (martinothamar/Mediator, a source generator) | **C. Wolverine** (JasperFx) | **D. Plain handlers and one `CommandPipeline` class** |
|---|---|---|---|---|
| License | RPL-1.5 or a commercial license, with a free Community license for organizations under USD 5 million of yearly revenue ([mediatr.io](https://mediatr.io/)); versions before 13 keep their Apache 2.0 or MIT license | MIT | MIT | no dependency |
| Maintenance | active | latest stable 3.0.2 (March 2026), last push September 2026 | very active (6.64.2 on 2026-11-16) | ours |
| Go to Definition from the call site (ADR-0014, rule 5) | lands on the mediator's interface, not on the handler | the same | conventions and generated code | lands on the handler |
| Notes | fails the dependency policy: it has already turned commercial (ADR-0001, Decision 3) | an indirection for a problem we don't have | includes idempotency and ordering, but it is a large framework that hides the transaction (ADR-0001, Context point 2) | the shared steps are written once, in one method |

### Decision

**Option D.** The tech lead's reason: the core mechanisms stay fully under our control, so we are not surprised later when a library develops in a direction other than ours.

- One handler class per command type, for example `RollD20Handler`.
- The entry point (a hub method or an HTTP endpoint) receives the concrete handler and passes it to the pipeline: `pipeline.Execute(user, command, rollD20)`. The call site names the handler, so Go to Definition reaches it in one step.
- `CommandPipeline` runs the steps of "How one command flows" as plain statements in one method. Shared steps are not plugged in from the side as "behaviors": adding a step means adding a line that every reader sees.
- The handlers share one small interface, so the pipeline can call any of them. It has many real implementations, as ADR-0014 (rule 3) requires. Its shape is settled in #17.

## Decision 6: Expected rejections are results, bugs are exceptions

### Options considered

| | **A. A small result type of our own** | **B. A result library** (for example FluentResults or ErrorOr) | **C. Exceptions for every rejection** |
|---|---|---|---|
| Expected rejections | a value that the caller must handle, visible in the method's signature | a value | a `throw`, caught and translated at the edge |
| Bugs | exceptions | exceptions | exceptions, mixed with rejections in one mechanism |
| Cost | one small type | a dependency for a small problem (ADR-0001, Decision 3) | rejections are invisible in signatures, and the code that translates them sits far from the code that throws |

### Decision

**Option A.** The tech lead's reason: planning this early means we handle the rejections we expect, and everything else is a bug that is best caught early and fixed.

- Every command ends with a `CommandOutcome`: **accepted**, with its result (for example the stored roll), or **rejected**, with a reason code and, for invalid input, field-level errors (B1.1).
- The expected rejections are: Slow down (Decision 4), a conflicting `commandId` (Decision 3), not allowed (S-2), invalid input, and rule preconditions such as "no Long Rest at 0 HP". Reason codes are stable identifiers: the web app translates them (G2), and the metrics count rejections by reason (NFR-23).
- Exceptions are kept for what should never happen: bugs, such as an invalid value reaching the domain (`AbilityScore`, `D20RollPlan.Resolve`), and failures of the infrastructure, such as the lock timeout (Decision 1), a concurrency conflict (Decision 2) or a database outage. The transaction rolls back, nothing is acknowledged, the error is logged with `commandId` and `campaignId`, and the client may retry with the same `commandId`.
- Dice values typed in by a player (manual dice, M2) are input, not bugs: the handler validates them and rejects the command with a reason code before it calls `Resolve`, which keeps throwing as a guard. This settles the point that ADR-0003, Decision 3 left open (see "Decisions made during implementation" there).

## Consequences

**Positive**

- One method shows the whole path of a command, including the transaction and the lock (ADR-0001, ADR-0014).
- Correctness depends only on the database: an acknowledged command survives a restart (S-12, NFR-07), and a repeated command never applies twice (RISK-02).
- `seq` order equals commit order, which catch-up relies on (S-5, RISK-03, ADR-0006).
- No new dependency: the lock comes with PostgreSQL and the rate limiter with .NET.
- Rejections are visible in method signatures and counted by reason.

**Negative**

- All commands of a campaign wait for each other. With at most 10 members and commands that take milliseconds this is invisible, but one slow command delays the whole table.
- Authorization runs under the lock, so a signed-in user who is not a member can make the server take a campaign's lock briefly before being rejected. The rate limit bounds this.
- Rejected commands are not remembered, so a retry may get a different answer than the original (Decision 3).
- Rate limits are counted per server instance and start again after a restart.
- We write and maintain the pipeline ourselves instead of reusing a library.

**Revisit when**

- The wait for the campaign lock shows up in the command latency metrics (NFR-02, NFR-23), for example because commands get heavier. Then consider per-character locks (S-3), with the campaign lock taken only to assign `seq`, just before the commit.
- A second server instance is planned (ADR-0010). Then decide whether per-instance rate limits are still acceptable.

**Follow-ups**

- #14: EF Core with PostgreSQL, and integration tests against a real database.
- #15 (ADR-0009) and #16: the signed-in user and the authorization policies that the pipeline calls.
- #17: `CommandPipeline`, `CommandOutcome`, `CommandRecord`, the campaign lock with `lock_timeout`, the rate limiter and its algorithm, the logging scope (NFR-23), `campaign.create` over HTTP, `campaign.rename` over the hub, and whether a repeat with a different payload is rejected.
- #18: `member.join` through the pipeline, under the campaign lock, and the per-IP join limit.
- #22: `Character.version` as the concurrency token (Decision 2).
- #24: `roll.d20`, the first command that returns a stored result on a repeat (D7.3).
- M2: manual dice validated in the handler (Decision 6).
- M5: the change log and undo built on `CommandRecord` (F8).
