# ADR-0006: Live sync protocol

- **Status:** Accepted
- **Date:** 2026-11-19
- **Decider:** PatrykLazuk (tech lead)
- **Issue:** #13
- **Spec:** [§10 Live sync behavior](../../SPEC.md#10-live-sync-behavior) (S-7 to S-14), [F1 Live roll feed, F2 Sheet sync, F5 Party view, F6 Reconnect and catch-up](../../SPEC.md#6-user-stories-and-acceptance-criteria), [§4 Roles and permissions](../../SPEC.md#4-roles-and-permissions), [§13 Non-functional requirements](../../SPEC.md#13-non-functional-requirements) (NFR-01 to NFR-04, NFR-09 to NFR-12, NFR-23), [§14 What can go wrong](../../SPEC.md#14-what-can-go-wrong) (RISK-01, RISK-03, RISK-04)

## Context

In plain words: the server is the scorekeeper with a book of numbered lines (SPEC §10). This ADR decides how phones send commands to it, how it reads new lines out to everyone allowed to hear them, and how a phone that dozed off finds out what it missed.

### SignalR in short

Plain HTTP is request and response: the browser asks, the server answers, and the server can't speak first. SignalR, part of ASP.NET Core, keeps a connection open between the browser and the server, usually a WebSocket with automatic fallbacks when a network blocks it, so either side can send a message at any time. The terms used below:

- **Connection:** one open line from one running app. A phone and a laptop of the same user are two connections. A connection that drops and comes back is a new connection with a new id.
- **Hub:** a server class whose public methods the browser can call, and which can call functions in the browsers. A hub object lives for one call only, so it keeps no state between calls.
- **Invocation:** the browser calls a hub method and waits for its return value. Here that value is the acknowledgement of a command.
- **Group:** a named list of connections, kept in the server's memory.

What shapes the answer:

- **Phones drop the connection all the time** (RISK-01). Correctness must not depend on the live connection or on memory (S-12, S-13).
- **Speed:** a stored roll is visible on the other devices within 1 s (p95, NFR-01), and the state is current within 3 s after a reconnect (NFR-03).
- **Visibility:** GM-only rolls go to the GM and the roller, full sheets to the owner and the GM, and the party summary to the other players when Party view is on (S-7, §4, F5). Filtering lives in one place, used by push, catch-up and snapshot (NFR-12, RISK-04).
- **Catch-up never skips an event** (RISK-03). Gaps in `seq` are normal, because filtering hides other people's GM-only events (S-8).
- Commands go through `CommandPipeline` ([ADR-0007](0007-command-processing-and-concurrency.md)), and events hold references, not content ([ADR-0008](0008-persistence-model.md), Decision 4).

## Decision 1: Commands over the hub, reads over HTTP

### Options considered

| | **A. Commands over the hub, reads over HTTP GET** | **B. Everything over the hub** | **C. Commands over HTTP POST, the hub only for push** |
|---|---|---|---|
| Order of commands from one device | kept: SignalR runs one connection's calls one at a time | kept | not kept: two quick requests can arrive in the opposite order, and with "the last edit wins" (F2.2) the older edit would win |
| Snapshot and catch-up | plain GET requests: easy to test, authorized like any API call, fit for the offline cache (F9) | large responses over the WebSocket, harder to test | as A |
| Protection against cross-site requests (NFR-11) | GET requests change nothing; the hub's protection is decided in ADR-0009 | as A | antiforgery on every POST |

### Decision

**Option A.**

- Commands inside a campaign are hub method calls on that campaign's connection (Decision 3). The return value is the acknowledgement, a `CommandOutcome` (ADR-0007, Decision 6).
- By default SignalR runs one connection's calls one at a time, in order (`HubOptions.MaximumParallelInvocationsPerClient` is 1), so the commands from one device keep their order. We keep that default. The order across devices comes from the campaign lock (ADR-0007, Decision 1).
- Reads are plain HTTP GET: the snapshot, catch-up and older pages of the feed (F1.4).
- **Exception: the commands that create or enter a campaign, `campaign.create` and `member.join`** (joining by invite link, A2.2), are HTTP POST, because before them the user has no connection to that campaign (Decision 3). They go through the same `CommandPipeline` (ADR-0007). The tech lead chose this on 2026-11-19 over the alternative: a connection not tied to a campaign, with an `OpenCampaign(id)` hub method, which would make the server keep per-connection state about the watched campaign and restore it after every reconnect.
- Protecting the hub and these POST requests against cross-site requests (checking `Origin` for the WebSocket, antiforgery for the POSTs, NFR-11) is decided in ADR-0009.

## Decision 2: One typed hub method per command

### Options considered

| | **A. One typed hub method per command type** | **B. One generic method with a type field** |
|---|---|---|
| Example | `RollD20(RollD20Command) → CommandOutcome` | `Send(CommandEnvelope) → CommandOutcome` |
| Finding the handler | the method calls its handler, and Go to Definition reaches it (ADR-0014, rule 5) | a lookup table from type to handler: the indirection that ADR-0007, Decision 5 rejected |
| Payload | SignalR deserializes it into the typed parameter | deserialized by hand, depending on the type field |
| Size | one short method per command type, about 40 at the end of the MVP (SPEC §10.2) | one method |

### Decision

**Option A**, with three more choices:

- **Messages to the clients go through `Hub<ITableClient>`.** `ITableClient` lists the messages of SPEC §10.3 (`RollRecorded`, `CharacterSheetChanged`, …) as methods, so the compiler checks their names and parameters. Without it, a message is sent by name as a string (`SendAsync("RollRecorded", …)`), and a typo compiles and silently delivers nothing. SignalR implements this interface itself; it is not an abstraction of ours with a single implementation (ADR-0014, rule 3).
- **The JSON protocol.** Messages can be read in the browser's developer tools. MessagePack (binary and smaller) comes only if a measurement shows a need.
- **TypeScript types for the Angular client**, generated from the C# contracts (for example with TypedSignalR.Client.TypeScript) or written by hand, are decided in ADR-0012.

## Decision 3: The filter picks the recipients, a group per user is the address

### Options considered

| | **A. Groups by audience** (`campaign`, `campaign:gm`, …) | **B. `Clients.Users(...)`** | **C. Recipients from the filter and the database, addressed through a group per user and campaign** |
|---|---|---|---|
| Who decides the recipients | which groups each connection joined: state in memory | the filter | the filter, from the current memberships in the database |
| A removed player | keeps receiving until the connection leaves the group: a possible leak (RISK-04) | off the list at once | off the list at once |
| A user in several campaigns | fine | every connection of the user receives the messages of all their campaigns | fine: a connection belongs to one campaign |

### Decision

**Option C.**

- A connection is opened for one campaign. When it connects, the hub checks that the user is signed in and an active member of that campaign, and only then adds the connection to the group `campaign:{campaignId}:user:{userId}`. Otherwise it refuses the connection. Every reconnect is a new connection, so the check and the group join happen again.
- After a command commits, the fan-out asks the visibility filter (Decision 5) which active members of the campaign may see each event, using the memberships as of that commit, and sends the message to each recipient's group.
- **Groups are only addresses.** Who receives a message is always decided by the filter and the database, never by which groups a connection happens to be in.

## Decision 4: Push is fast, catch-up is complete

In plain words: push is the bank's text message, fast but able to get lost or to arrive out of order. Catch-up is the bank statement, complete. The snapshot is the current balance with the number of the statement it is valid for. You reconcile your account by the statement number, never by the last text message.

### Options considered

When does the client move its cursor, the number of the event up to which it is sure it has everything?

| | **A. Only with catch-up and snapshot responses** | **B. With every event received** | **C. Each push carries the previous visible `seq` for its recipient** |
|---|---|---|---|
| A lost or late push | caught by the next catch-up | lost for good once a later event arrives: the client can't tell an event it may not see from an event it lost, because gaps are normal (S-8) | detected as a hole, then fetched |
| Cost | the periodic catch-up also returns events that already came by push (at most about a minute of activity) | none | the server tracks, for each recipient, the last event that recipient may see |

### Decision

**Option A** (the tech lead, 2026-11-19).

1. **Snapshot** (S-10). One HTTP GET returns the visible state (the campaign, its members, the sheets the user may see and the latest 100 visible feed entries, F1.4) and `seq`, the campaign's `last_seq`. It reads in one read-only transaction at the `REPEATABLE READ` isolation level, so the state and `seq` come from the same moment. Without that, a change committed between reading the sheets and reading `last_seq` would be counted as received but missing from the sheets, and the client would never ask for it again. PostgreSQL serves these reads from row versions, so they neither wait for commands nor block them.
2. **Catch-up** (S-9). One HTTP GET with `after = cursor` returns, in order, the visible events with `seq` above the cursor, and `upTo`, the campaign's `last_seq`, read in the same `REPEATABLE READ` transaction. Every event up to `upTo` has committed, because `seq` is assigned under the campaign lock and commits happen in `seq` order (S-5). References are expanded through the same filter: a roll comes as its roll record, and several changes of one sheet collapse into its current version (the full sheet or the party summary, whichever the viewer may see). More than 500 visible events, or a cursor above `last_seq` (possible after restoring a backup, NFR-09), get `snapshotRequired`.
3. **The client:**
   - **(a)** connects to the hub first, and runs catch-up only once the server has confirmed that the connection joined its group (the signal is settled in #25). Anything that still slips between the two is recovered by (d) at the next catch-up;
   - **(b)** keeps the feed as a set ordered by `seq` and drops duplicates;
   - **(c)** keeps the sheet with the highest `version` (S-8);
   - **(d)** moves its cursor only to the `upTo` of a catch-up or the `seq` of a snapshot, never to the `seq` of a pushed event;
   - **(e)** treats gaps in `seq` as normal.

   How the Angular client does this is decided in ADR-0012 and built in #27.
4. **Fan-out is best effort.** It runs after the commit and outside the lock, so the messages of two consecutive commands can arrive in either order, and a send can be lost. It is not retried, and there is no outbox (a table of messages to send, emptied by a background worker): the events are already stored, and clients fetch what they missed. A crash between the commit and the send loses nothing.

## Decision 5: One visibility filter, written once

### Options considered

| | **A. One rule, written once as a LINQ expression** (the Specification pattern) | **B. Two implementations, in SQL and in C#, with one shared test table** | **C. Filter in C# after loading** |
|---|---|---|---|
| Catch-up's limit of 500 | counted in SQL, on visible events only | counted in SQL | wrong: loading 500 events and then filtering returns fewer than 500 visible ones, or needs more rounds |
| Push | the same expression, evaluated in memory for each member | the C# version | the C# version |
| Risk | an expression may use only what EF can translate to SQL, so the rule must stay simple | the two versions drift apart | — |

### Decision

**Option A.** The pattern earns its place through a problem we can name (ADR-0014, rule 4): one rule must serve both a SQL query and an in-memory check, and NFR-12 forbids two copies of it.

- One class in the Sync feature of `QuestMaster.Server` (called `Visibility` here; named in #25) is the only code that answers "who may see this". It does not live in `QuestMaster.Rules`: it is an access rule, not game math.
- It expresses each audience of S-7 as one condition of a single expression over a campaign event, built for one viewer (the user, their role, and the campaign's Party view setting). EF translates the expression into SQL for catch-up. The fan-out evaluates the same expression in memory for each active member; how it is compiled and cached is settled in #25. The snapshot uses the same rules to pick the feed entries and to decide whether a viewer gets a full sheet or a party summary.
- An event's audience is stored in plain columns (ADR-0008, Decision 1), so the conditions translate to SQL.
- **Readability requirement (the tech lead, 2026-11-19).** This class is the security core, so its comments explain why one expression serves both SQL and memory, and every condition names the SPEC row it implements (§4, S-7, D6 Roll visibility, F5). The goal: a reader understands the rule a year from now without the discussion that led to it.
- **Tests:** one table, audience × viewer (the GM, the owner or roller, another player) × Party view on or off, run through the in-memory path (#25) and through EF against a real PostgreSQL (#26), so the two uses of the rule can't disagree. A removed member is rejected before the filter is reached (S-14).

## Decision 6: Stateful reconnect stays off, and removed members are disconnected after the commit

### Options considered

SignalR's stateful reconnect (server: `AllowStatefulReconnects`; client: `withStatefulReconnect`):

| | **A. Off** | **B. On** |
|---|---|---|
| A short drop | the client reconnects, runs catch-up and gets what it missed | SignalR replays buffered messages and keeps the connection id, so the client may not notice |
| Paths that keep the client correct | one: every reconnect runs catch-up | two: the replay and catch-up, and correctness still relies on catch-up (S-13) |
| Cost | one catch-up request per reconnect | a message buffer for each connection, on the server and on the client |

### Decision

**Option A in M0.** Every reconnect goes through catch-up, the one path that correctness depends on, so that path is used, and tested, all the time. Revisit in M5 if the reconnects-per-session metric (NFR-23) shows many short drops.

- **Removed members** (S-14, A2.7–A2.8, built in M5). After `member.remove` or `member.leave` commits, the server closes that user's connections to the campaign, using a registry of connections per user and campaign kept in memory. The registry is best effort: correctness comes from the authorization under the lock (ADR-0007), the recipients taken from the database (Decision 3), and the membership check on every HTTP read.
- A connection keeps the identity it had when it was opened. How sign-out (A1.4) and an expired session end live connections is decided in ADR-0009.
- Presence (F3.3) is not part of this ADR. It comes in M5.

## Consequences

**Positive**

- Correctness rests on the database and catch-up; the live connection only makes things fast (S-12, S-13).
- A lost, late or duplicated push can't leave a phone wrong for good (RISK-01, RISK-03).
- One filter serves push, catch-up and snapshot, and it is tested both ways (NFR-12, RISK-04).
- The server's hub contracts are checked by the compiler.
- No outbox, no backplane and no extra service in M0.

**Negative**

- Two channels to secure: the hub for commands and push, and HTTP for reads and for the two commands outside a campaign (ADR-0009).
- About 40 hub methods at the end of the MVP, each a short call to its handler.
- The periodic catch-up repeats events the client already has, up to about a minute of activity.
- An expression limits how the filter can be written: it must stay translatable to SQL.
- The groups and the connection registry live in one server's memory. A second instance needs a backplane (ADR-0010).
- TypeScript types for the contracts are not solved here (ADR-0012).

**Revisit when**

- A second server instance is planned: then a SignalR backplane (for example Redis or Azure SignalR Service) for the groups and the registry (ADR-0010).
- Measurements show many short drops (stateful reconnect, Decision 6), or push latency misses NFR-01 (MessagePack, Decision 2).

**Follow-ups**

- #10 (ADR-0012): TypeScript types for the hub contracts, and the client rules of Decision 4, point 3.
- #15 (ADR-0009): the `Origin` check for the hub, antiforgery for `campaign.create` and `member.join`, and how sign-out and an expired session end live connections.
- #17: the hub, with the first command inside a campaign (`campaign.rename`): signed-in users only, one connection per campaign after a membership check. `campaign.create` over HTTP POST.
- #18: `member.join` over HTTP POST.
- #24: `RollD20` on the hub.
- #25: `Hub<ITableClient>`, the per-user groups and the signal that a connection joined its group, fan-out after the commit, and the visibility filter with its comments and in-memory tests. Stateful reconnect stays off.
- #26: snapshot and catch-up over HTTP GET at `REPEATABLE READ`, with `upTo`, collapsed sheets and `snapshotRequired`, the filter's tests against PostgreSQL, and a test in which a lost push is recovered by catch-up.
- #27: the client rules of Decision 4, point 3.
- M5: disconnecting removed members (Decision 6), presence, and a second look at stateful reconnect.
