# ADR-0001: Stack confirmation and solution layout

- **Status:** Accepted
- **Date:** 2026-10-29
- **Decider:** PatrykLazuk (tech lead)
- **Issue:** #4
- **Spec:** [§18 Proposed first ADRs](../../SPEC.md#18-proposed-first-adrs), [§13 Non-functional requirements](../../SPEC.md#13-non-functional-requirements) (NFR-16, NFR-25, NFR-26), [§14 What can go wrong](../../SPEC.md#14-what-can-go-wrong) (RISK-14)

## Context

QuestMaster is built by one person leading an AI coding agent. The MVP has about 45 stories (SPEC §6) and the whole thing has to reach a real table, so the cost of ceremony matters (RISK-14).

Three facts shape the layout:

1. **The rules engine must stay pure.** `QuestMaster.Rules` has no dependency on ASP.NET, EF Core or I/O, enforced by an architecture test (NFR-25).
2. **Correctness of the live table depends on database behavior.** A command's result, its roll or log entry, its event and the campaign's next `seq` are stored in one transaction under the campaign lock (SPEC §10, S-4 and S-5). Hiding that behind an abstraction would hide the thing that must be right.
3. **Integration tests run against a real PostgreSQL** (Testcontainers, NFR-26), not against a substitute.

The stack was proposed in `CLAUDE.md`. This ADR confirms it as a whole and decides how the .NET solution is cut into projects. Sub-decisions that have their own ADR stay there.

## Decision 1: Confirm the stack

| Part | Choice | Details decided in |
|---|---|---|
| Language and runtime | C# on .NET 10 | this ADR |
| Server | ASP.NET Core | this ADR |
| Live connection | SignalR | ADR-0006 |
| Persistence | EF Core + PostgreSQL (Npgsql provider) | ADR-0008 (JSONB document or tables) |
| Local orchestration | Aspire (AppHost + ServiceDefaults) | this ADR; hosting in ADR-0010 |
| Authentication | cookie session, Google/Discord OAuth | ADR-0009 |
| Frontend | Angular, shipped as a PWA | ADR-0012 (state, i18n, UI kit, Node version), ADR-0011 (PWA, M5) |
| Tests | xUnit v3, Testcontainers, Playwright for .NET (all test code is C#; TypeScript is only the Angular app) | ADR-0013 |
| CI | GitHub Actions | issue #6 |

Versions verified on 2026-10-28 (a snapshot, the pins live in `global.json`, `Directory.Packages.props` and `package-lock.json`): .NET SDK 10.0.403 (.NET 10 is supported until 2028-11-14), Aspire 13.6.4, Angular 22.2 (its CLI requires Node `^22.22.3 || ^24.15.0 || >=26`), Playwright 1.64.1, xUnit v3 4.0.2, Testcontainers 4.16.0.

## Decision 2: Solution layout

### Options considered

| | **A. Pure domain + one server project** | **B. Layered projects** | **C. One project per module** |
|---|---|---|---|
| Projects | `Rules`, `Server`, `AppHost`, `ServiceDefaults`, test projects | `Rules`, `Application`, `Infrastructure`, `Api`, `AppHost`, `ServiceDefaults`, test projects | `Rules` plus a project per module (Campaigns, Characters, Rolls, Sync...) |
| Boundary between server layers | folders, guarded by architecture tests and review | separate projects, guarded by the compiler | separate projects per module |
| Cost for a solo developer | lowest: one feature lives in one folder | higher: one feature touches 3-4 projects, with mapping between layers and interfaces that have a single implementation | high, and the module boundaries are not known yet |
| Fit with this system | keeps the transaction and lock logic visible | the persistence interface would hide the transaction semantics that S-4 and S-5 depend on, and the SPEC chose real-database tests over mocks, so the usual payoff of the extra layer (testing with a fake repository) does not apply | boundaries guessed too early |
| Reversibility | splitting a folder into a project later is cheap if the folder boundaries are clean | merging projects back is possible but pointless | merging is costly |

Option B's real benefits are replacing the database, supporting a second entry point to the same use cases (a background worker or a CLI), and compiler-enforced boundaries for a larger team. None of these applies today.

### Decision

**Option A.** The one boundary that matters most, the pure domain, is a project of its own, so the compiler enforces it. The server is one project organized in feature folders.

```
src/
  QuestMaster.Rules/             pure domain: game math, no ASP.NET, EF Core or I/O
  QuestMaster.Server/            ASP.NET Core: API, command pipeline, SignalR, persistence; feature folders
  QuestMaster.AppHost/           Aspire: starts the server, PostgreSQL and the web app locally
  QuestMaster.ServiceDefaults/   shared telemetry, health checks and resilience defaults
tests/
  QuestMaster.Rules.Tests/         unit tests and golden scenarios
  QuestMaster.Server.Tests/        integration tests (Testcontainers)
  QuestMaster.Architecture.Tests/  dependency rules
  QuestMaster.E2E.Tests/           browser tests (Playwright for .NET)
```

The Angular app is placed by ADR-0012.

Project references:

```
Rules               -> (nothing)
Server              -> Rules, ServiceDefaults
AppHost             -> Server (as an orchestrated resource)
Rules.Tests         -> Rules
Server.Tests        -> Server, Rules
Architecture.Tests  -> Rules, Server (inspects their assemblies)
E2E.Tests           -> AppHost (starts the app through Aspire.Hosting.Testing, see ADR-0013)
```

### Enforcement

- `QuestMaster.Rules` has no project references and no references to ASP.NET Core, EF Core, Npgsql, SignalR or I/O APIs. An architecture test fails the build otherwise (NFR-25). It is introduced in issue #5 and shown failing once before it passes.
- Boundaries between feature folders inside `Server` are written as architecture tests when the second feature exists. Until then they are a review rule: a feature does not use another feature's internal types.

### When to revisit

Move to option B (or split `Server` further) through a new ADR when any of these is true:

1. a second entry point, such as a background worker or a CLI, needs the same use cases;
2. a second developer joins and needs enforced ownership boundaries;
3. we must abstract or replace persistence;
4. the architecture tests keep being bypassed or disabled, which would show that discipline is not enough.

## Decision 3: Build setup and dependency policy

Build setup, created in issue #5:

- **Central Package Management:** all package versions live in `Directory.Packages.props`.
- **NuGet lock files** (`packages.lock.json`) and `dotnet restore --locked-mode` in CI, so CI installs exactly the reviewed versions. Not verified yet: whether Dependabot refreshes lock files. If it does not, issue #6 drops `--locked-mode` and records why.
- **`global.json`** pins the .NET SDK to 10.0.403 with `rollForward: latestPatch`.
- **`Directory.Build.props`:** nullable reference types on, warnings as errors; `.editorconfig` is followed (see `CLAUDE.md`).
- **Node** is pinned for the web client. The pinning mechanism is decided with the Angular shell (issue #11) and the major version in ADR-0012.

Dependency policy: **external packages and tools only where they earn their place.** A dependency is judged case by case on:

1. **License:** OSI-approved, and no history or risk of turning commercial.
2. **Maintenance:** a recent release or push, and an active issue tracker.
3. **Size of the problem solved:** a small dependency for a small problem is a liability, and we prefer to write and own it.
4. **Exit cost:** how hard it is to remove later.
5. **Layer:** `QuestMaster.Rules` takes no third-party dependencies.

This is a balance, not a ban. We do not hand-write security-critical or large, well-solved infrastructure (cryptography, OAuth handling, the ORM, SignalR). Each case is decided as it comes up and recorded in the pull request, or in an ADR when it is architectural.

Case that motivated this policy: FluentAssertions 8 and later is free for open-source and non-commercial use, but commercial use requires a paid license (per its README). We use the plain xUnit `Assert` instead (ADR-0013). Another case to be decided in issue #5: `NetArchTest` (last repository change in July 2024) versus `ArchUnitNET` (active) versus a hand-written reflection test.

## Consequences

**Positive**

- Fewer projects and less mapping code, so features are cheaper to build and review.
- A feature's code sits in one place, and the transaction and lock logic stays visible.
- The decision is reversible, and the conditions for reversing it are written down.

**Negative**

- The compiler does not enforce boundaries inside `Server`. We rely on architecture tests and review, and `Server` can degrade into a tangle if they are neglected.
- A reader who expects a layered structure will find this one unfamiliar. This ADR is the explanation.

**Follow-ups**

- Issue #5 creates the solution and the first architecture test.
- Issue #6 sets up CI and checks the Dependabot and lock-file question.
- Issue #5 compares architecture-test libraries.

## Decisions made during implementation

Each task starts without the discussion that led to it, so decisions that settle, defer or change a point of this ADR are recorded here.

### Move to .NET 11 (2026-12-23, no issue)

- **Runtime (Decision 1).** C# on .NET 11 instead of .NET 10. Both versions are supported until 2028-11-14 (checked on 2026-12-23 in Microsoft's [release data](https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json)), and the development machine now has only the .NET 11 SDK.
- **SDK pin (Decision 3).** `global.json` pins 11.0.101, still with `rollForward: latestPatch`.
- **Packages.** They keep their versions, except for two security patches without which the restore fails: Aspire 13.6.5 (CVE-2026-120006) and YamlDotNet 18.1.2 (GHSA-r5w3-c3gf-w53h). YamlDotNet is a direct reference of the AppHost only until Aspire depends on a fixed version.

### Dependabot and lock files (2026-12-23, #37)

- **Finding (Decision 3).** Dependabot does not refresh every lock file. Projects that get a package through another project (`Server`, `Server.Tests`, `AppHost`) keep a stale one, so the locked restore in CI fails with `NU1004`. It is a known bug, still open on 2026-12-23: [dependabot/dependabot-core#13950](https://github.com/dependabot/dependabot-core/issues/13950).
- **Decision.** CI keeps `--locked-mode`. The workflow `dependabot-lock-files.yml` regenerates the lock files and commits them to the Dependabot branch. This replaces two earlier choices: dropping `--locked-mode` (Decision 3) and fixing every PR by hand (#37).
- **Why not drop `--locked-mode`.** The updates would pass, but CI would install versions that nobody reviewed in the PR, and the lock files on `main` would go stale.
- **Why not by hand.** It was done once (#36). After that all 11 CI runs of Dependabot NuGet PRs failed (2026-11-06 to 2026-12-18) and none of those PRs was merged.
- **Cost.** One job may write to the repository. It runs no .NET tooling, changes only lock files that already exist and cannot push to `main` (ruleset). It needs no extra token, but GitHub holds back the checks of its commit until someone clicks "Approve workflows to run" on the PR.
- **Exit.** Delete the workflow when the Dependabot bug is fixed. #37 stays open until then.
- **Vulnerabilities.** The repository settings "Dependabot alerts", "Dependabot security updates" and "Automatic dependency submission" are on since 2026-12-23. The last one is needed for NuGet: GitHub reads no versions from `Directory.Packages.props`, so after a push to `main` it restores the projects with the SDK from `global.json` and records the resolved versions. Independently of that, a restore fails on a package with a known vulnerability, transitive ones included (NuGet audit, warnings as errors).

### Aspire 17 (2026-12-23, no issue)

- **Why now.** Only the newest Aspire release gets fixes, and support for 13.6 ended on 2026-11-18 ([support policy](https://aspire.dev/support/), checked on 2026-12-23). The AppHost starts one project today, so the move is small.
- **AppHost project.** `Aspire.AppHost.Sdk` is obsolete in Aspire 17. The AppHost uses `Microsoft.NET.Sdk` with the packages `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`. Their versions are in `Directory.Packages.props`, where Dependabot updates them; it never proposed an update for the version in the `Sdk` attribute.
- **Reference to the server (Decision 2).** The AppHost starts `Server` by the path of its project file (`AddDotnetProject`) instead of a project reference. The compiler no longer checks that link: a wrong path shows up only when the app starts.
- **YamlDotNet** stays a direct reference, because Aspire 17.0.2 still brings in the vulnerable 18.1.0.
- **Not available yet:** `aspire run --watch` for projects added with `AddDotnetProject`.
