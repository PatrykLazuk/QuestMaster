# ADR-0008: Persistence model

- **Status:** Accepted
- **Date:** 2026-11-19
- **Decider:** PatrykLazuk (tech lead)
- **Issue:** #13
- **Spec:** [§11 Data model](../../SPEC.md#11-data-model-conceptual), [§10 Live sync behavior](../../SPEC.md#10-live-sync-behavior) (S-4 to S-9), [B11 Breakdown, F8 Change log and undo](../../SPEC.md#6-user-stories-and-acceptance-criteria), [§13 Non-functional requirements](../../SPEC.md#13-non-functional-requirements) (NFR-05, NFR-08, NFR-13, NFR-25), [§14 What can go wrong](../../SPEC.md#14-what-can-go-wrong) (RISK-04), [§17 Open questions](../../SPEC.md#17-open-questions) (OQ-3)

## Context

In plain words: we store what people typed (inputs), what happened (state, rolls, the command log and the events), and nothing that can be recomputed (SPEC §11). This ADR decides the physical shape: how a character is stored, how that shape changes over time, how long history is kept, and what the keys look like.

What shapes the answer:

- **A character is read and written whole.** Every command that touches a character loads its inputs and state, the rules engine computes the whole sheet (B11), and the result is saved in the same transaction as the command ([ADR-0007](0007-command-processing-and-concurrency.md)). Nothing queries across characters by their inputs.
- **Inputs are nested and varied:** class levels, skills, an inventory of item instances, custom entries with effects of several types, each with targets and gates (SPEC §9), adjustments and overrides.
- **Sizes are small:** at most 10 members per campaign, and at most 50 custom entries and 200 inventory items per character (NFR-05).
- **History is append-only.** Rolls are never deleted (SPEC §11). The command records are also the idempotency store and the basis for undo (ADR-0007, Decision 3; F8). Catch-up reads the events after a `seq` (S-9).
- **The stack** is EF Core with PostgreSQL through Npgsql (ADR-0001). From EF Core 10 on, .NET types map to JSON columns as complex types with `ToJson()`. Npgsql recommends this mapping and marks its older POCO mapping as deprecated, and Microsoft advises moving from owned entities to complex types ([Npgsql: JSON mapping](https://www.npgsql.org/efcore/mapping/json.html), [What's new in EF Core 10](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-10.0/whatsnew)).

## Decision 1: A character is one row with two JSONB documents

In plain words: a character sheet is one page in a binder, not entries scattered across ten notebooks. We always take the whole page out and put the whole page back.

### Options considered

| | **A. One row with two JSONB documents** | **B. Normalized tables** | **C. Hybrid** | **D. Marten** (a document database on PostgreSQL) |
|---|---|---|---|---|
| Shape | plain columns for identity and status, plus `inputs jsonb` and `state jsonb` | about ten tables: class levels, skills, inventory, custom entries, effects, gates, adjustments, overrides, conditions… | `inputs` as JSONB, `state` (HP, temporary HP, conditions…) as columns | documents in JSONB, managed by Marten |
| Loading a character | one query | many joins or queries | one query | one query |
| Effects of §9 (several types, nested gates) | natural | painful: tables for each variant | natural | natural |
| Integrity in the database | no foreign keys from inside a document (for example to SRD catalog entries); the code keeps references valid | full foreign keys | partial | as A |
| Changing the shape | a data migration of the JSON (Decision 3) | an ordinary EF migration | both kinds | Marten's own tooling |
| Notes | the mapping that Npgsql recommends for EF 10 | a lot of mapping code, while the domain needs the whole character anyway | two shapes to maintain, with no real gain | MIT and very active (9.62.0 on 2026-11-16), but a second persistence library next to EF Core, with its own unit of work (against ADR-0001) |

### Decision

**Option A.** The tech lead: clearly the best fit.

```
characters
  id              uuid      primary key (Decision 5)
  campaign_id     uuid      → campaigns
  owner_user_id   uuid      → users
  status          Active or Archived
  version         integer   increases on every change (S-8); the concurrency token of ADR-0007, Decision 2
  schema_version  integer   the shape of the two documents (Decision 3)
  inputs          jsonb     what the player typed (SPEC §11)
  state           jsonb     what happened at the table (SPEC §11)
```

Column names are illustrative; the naming convention is set in #14.

- The other entities of SPEC §11 are ordinary tables: users, external logins, devices, campaigns (with `last_seq`, ADR-0007), memberships, command records, roll records and campaign events. Nested values on those rows, such as a roll's dice and breakdown snapshot or a command's payload and outcome, are JSONB columns.
- **Values that a query filters on are plain columns.** The visibility filter is translated to SQL ([ADR-0006](0006-live-sync-protocol.md), Decision 5), so an event's audience is a column, not a field inside JSON.
- Where the SRD catalog lives is decided in ADR-0002.
- Estimated size, not measured: a few kilobytes for a typical character, and roughly 100 KB at the NFR-05 limits. PostgreSQL compresses large values by itself.

## Decision 2: Separate document classes, mapped explicitly

### Options considered

| | **A. Map the domain types of `QuestMaster.Rules` directly** | **B. Document classes in `QuestMaster.Server`, mapped explicitly to and from the domain** |
|---|---|---|
| Code | less | the document classes and the mapping |
| What the stored format depends on | the domain's names and shapes: renaming a property in the domain silently changes what is stored, and old documents stop loading | the document classes only: the stored format is a contract of its own, and every change to it shows in the diff |
| Domain types | EF must be able to create them; types that validate in their constructor, such as `AbilityScore`, may need changes for EF (not checked) | unchanged; loading goes through their constructors, so an invalid stored value fails loudly |
| `QuestMaster.Rules` free of persistence concerns (NFR-25) | at risk, if the mapping needs changes in the domain | yes |

### Decision

**Option B.** The tech lead's reason: B is safer for the future of this key part of the app.

- The Characters feature of `QuestMaster.Server` holds the document classes (for example `CharacterInputsDocument` and `CharacterStateDocument`; names settled in #22), mapped with `ComplexProperty(...).ToJson()`, and plain mapping methods between the documents and the domain types.
- No mapping library. AutoMapper has moved to the same commercial licensing as MediatR (ADR-0007, Decision 5), and hand-written mapping can be followed with Go to Definition (ADR-0014).
- This is not a speculative layer (ADR-0014, rule 3): it solves a named problem, a stable stored format while the domain keeps changing.
- Blog posts report problems in EF Core 10.0.x with collections of complex types mapped to JSON (assigning `null` inside such a collection), and with `ExecuteUpdate` on JSON properties under Npgsql. They are not verified. #22 checks them with tests as soon as the first document exists. We don't need `ExecuteUpdate` for documents anyway: a command loads the character, changes it in memory and saves it.

## Decision 3: Every document is migrated when the shape changes

### Options considered

| | **A. Migrate all documents during the deploy** | **B. Upgrade each document when it is read** | **C. No versioning, only additive changes** |
|---|---|---|---|
| How | a migration rewrites the stored JSON; the code knows only the current shape | the code keeps a converter from every old shape, and a document is upgraded when it is next saved | new fields are optional, nothing else changes |
| Code | the simplest: one shape | converters pile up with every version, forever | simple until the first rename |
| Risk | the migration must be tested | old documents can stay in the database for years | a rename or a changed meaning breaks the data |

### Decision

**Option A.**

- The code knows only the current shape of the documents. `schema_version` on each character records the shape its documents have.
- Every change to the document classes raises the version and comes with an EF migration that brings the existing documents to it: SQL on the JSONB for a rename, a move or a changed meaning, and only the new number for a new optional field.
- Each such migration is tested against a real PostgreSQL with documents in the previous shape (ADR-0013).
- Loading a document whose `schema_version` is not the one the code expects throws an exception. A document is never read half right.
- Migrations run during deploys, outside announced game nights (NFR-08). How deploys run is decided in ADR-0010.

## Decision 4: Events hold references and are kept for the campaign's lifetime

### Options considered

What an event row holds:

| | **A. References** (the id of the roll or the character) | **B. A copy of the content** |
|---|---|---|
| Duplicate data | none | every message stored twice |
| Leak risk (RISK-04) | catch-up reads the referenced rows through the visibility filter, the one place that decides | the copy is a second place that must be filtered, and a GM-only roll could leak through it |
| Several changes of one sheet | catch-up returns the current sheet once (ADR-0006, Decision 4) | catch-up returns every old copy |

How long events are kept:

| | **A. For the campaign's lifetime** | **B. Delete events older than N days** |
|---|---|---|
| Cost | the table only grows: estimated a few hundred to about a thousand rows per 4-hour session (not measured) | a background job to write, run and test |
| Clients | unaffected | a client further behind than N days gets `snapshotRequired`, which already exists (S-9) |

### Decision

**Option A in both cases.**

- An event row holds the campaign, the `seq`, the type, the audience (plain columns, Decision 1) and references. It holds no copy of the content.
- Events are kept for the campaign's lifetime. Deleting old events can be added later without breaking clients, because a client far behind already gets `snapshotRequired`.
- Roll records are never deleted (SPEC §11). Command records are kept for the campaign's lifetime (ADR-0007, Decision 3). What deleting an account removes is OQ-3, outside this ADR.

## Decision 5: Ids are UUID v7, generated by the server

### Options considered

| | **A. UUID v7** | **B. Random UUID v4** | **C. `bigint` identity from the database** |
|---|---|---|---|
| Known before saving | yes | yes | no, only after the insert |
| Index | new rows go to the end of the index, because a v7 id starts with a timestamp | inserts land all over the index | sequential |
| Guessable | no (random part) | no | yes: neighbouring ids are obvious |
| Reveals | the creation time | nothing | the creation order and the count |

### Decision

**Option A.** Ids come from `Guid.CreateVersion7()`, built into .NET since .NET 9, and are stored as PostgreSQL `uuid`.

- Command ids come from the client (S-1); the server only requires them to be UUIDs.
- Campaign events use the key `(campaign_id, seq)`. `campaigns.last_seq` is the counter, advanced under the campaign lock (ADR-0007, Decision 1).
- Invite tokens are not ids: they are random secrets of at least 128 bits, stored hashed (NFR-13, #18).
- The naming convention in the database (for example `snake_case`) is a configuration detail, set in #14.

## Consequences

**Positive**

- Loading and saving a character touches one row, in the same transaction as the command (ADR-0007).
- Nested, varied inputs (effects with gates) fit without a table for each variant.
- The stored format is an explicit contract with a version, and a mismatch fails loudly.
- History needs no cleanup jobs in the MVP.

**Negative**

- No foreign keys from inside a document, for example to SRD catalog entries. The code and stable catalog ids (ADR-0002) keep references valid.
- Ad-hoc SQL over inputs is harder; reports across characters would need JSON queries.
- The mapping between documents and domain types must be written and kept in step (tested in #22).
- Every change to the document classes needs a migration with a test.
- Tables only grow. Size is not a concern at this scale, but it is not bounded.
- UUID v7 ids reveal when a record was created. The app shows those times anyway.

**Revisit when**

- A feature needs to query or index inside documents across characters. Then consider generated columns or JSON member indexes (EF 11), or moving part of a document into tables.
- Measured document size or save time becomes noticeable (NFR-02).
- The event table grows enough to slow catch-up. Then add deletion of old events (Decision 4).

**Follow-ups**

- #14: EF Core with Npgsql, migrations, UUID v7 ids and the database naming convention.
- #17: `campaigns.last_seq`, `CommandRecord`, and `CampaignEvent` with plain audience columns.
- #22: the character row with its two documents, the document classes and their mapping, the `schema_version` check on load, `version` as the concurrency token, and tests for the reported EF Core 10 problems.
- #24: `RollRecord`.
- M5: the before and after values of the change log in `CommandRecord` (F8).
