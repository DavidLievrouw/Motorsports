# .NET 11 upgrade plan

**Status (2026-12-23): upgrade implemented on `master`, not tagged.** Build `-warnaserror` clean, CSharpier clean, 423/424 tests green on first run (one characteristics flake, 139/139 on rerun; Playwright 210/210), 8/8 reconnect Node tests, EF `has-pending-model-changes` clean, Docker image builds and runs healthy non-root on `aspnet:11.0-resolute-chiseled-extra` (tzdata present). Image is 284,289,777 bytes (309,456,070 with ReadyToRun) vs 266,555,591 on 10.0-noble. Production CPU confirmed x86-64-v2/v3/v4.

Deviations from the plan below:
- The three `Microsoft.Extensions.*.Abstractions` packages are now in the shared framework (NU1510 pruning); their PackageReferences and versions were removed.
- CSharpier stays at **1.3.0**: 1.4.3 reformats lambda-argument layout across 19 files; no C# 15 syntax is used yet.
- New SDK 11 Blazor analyzers (BL0013, BL0016) fixed: `ChangePassword` uses the cascading `AuthenticationState`; JS interop calls in `Home.razor` and `MainLayout.razor` catch `JSDisconnectedException`.
- `ExecuteSqlInterpolatedAsync` (obsolete in EF 11) replaced by `ExecuteSqlAsync` in two tests.
- **ReadyToRun (5.1) done.** The Dockerfile publishes with `-r linux-x64` (`linux-arm64` via `TARGETARCH`) and `-p:PublishReadyToRun=true` on both restore and publish (a csproj condition on `RuntimeIdentifier` does not work: `dotnet restore -r` sets `RuntimeIdentifiers`, so the crossgen pack is not restored and publish fails with NETSDK1094). Local Docker, 5 cold starts each, schema-only MariaDB 12.3: `/health/live` ready 1,247 ms mean to 914 ms (-27%), first `/health` 42 ms to 29 ms, working set after startup 75.0 to 62.7 MiB (-16%), image 284.3 MB to 309.5 MB (+8.9%); first anonymous page request unchanged (~50 ms). Single-host developer measurement, not a production guarantee.
- **runtime-async (5.2) trialled, not adopted.** `<Features>$(Features);runtime-async=on</Features>` in `Directory.Build.props` works (verified in IL: 28 methods with the async impl flag and 0 compiler state machines in Infrastructure; default is off). Build `-warnaserror` clean, 423/424 tests (the one Playwright failure, `Round_create_rejects_duplicate_number_in_season`, is a date-typing race that passed 18/18 on rerun). Measured on the ReadyToRun image against an explicit `runtime-async=off` build, 4 cold starts each interleaved, plus 1,500 sequential `/health` requests (async DB round trip) after warmup: ready 936/968/919/918 ms (off) vs 933/990/971/1197 ms (on); `/health` mean 1.54-1.64 ms vs 1.55-1.65 ms; memory after load 106.8-107.4 MiB vs 106.7-107.1 MiB; image 309.46 MB vs 309.22 MB. No measurable gain, and Microsoft still describes the feature as preview, so it stays off. Revisit when it is the documented default.
- **Composite image (5.6) trialled, not adopted.** `aspnet:11.0-resolute-chiseled-composite-extra` vs `-chiseled-extra` (both with our ReadyToRun app), 5 interleaved cold starts each: ready 894-1030 ms vs 908-1022 ms; memory 61.8-62.2 vs 61.8-62.8 MiB; first `/health` and first page identical; image 308.36 MB vs 309.46 MB (-0.35%). No gain, so the Dockerfile stays on `-chiseled-extra`.
- **Home `GroupBy` rewrite (5.x) trialled, not adopted.** `GroupBy(sport).Select(g => g.OrderBy(Date).ThenBy(Id).First())` translates on Microting/MariaDB to a correlated `LIMIT 1` subquery on Venue plus a `ROW_NUMBER()` derived table and an extra Season join. Measured on 6,000 rounds / 6 sports: 28.6 ms vs 4.2 ms per call (~7x slower), and for one sport it picked a different round than the current query (the venue join was keyed on the subquery, not the selected round). The existing `GroupBy+Min` / join / in-memory tie-break stays. Reverted; the Home characteristics tests pass on the original code.

Original plan follows.

Research date 2026-12-23. Sources: Microsoft Learn (What's new in .NET 11 / C# 15 / ASP.NET Core 11 / EF Core 11, breaking changes), dotnet/core release notes, MCR tag manifests, NuGet metadata, MySqlConnector version history, this repository.

## 1. Summary

- **Feasible, low-to-medium risk.** Every dependency we use already ships a `net11.0` build or is TFM-independent (see 3.3). The one non-trivial dependency jump is **MySqlConnector 2.x → 3.0** (pulled in by Microting EF provider 11.x).
- **.NET 11 GA 2026-11-10**, current servicing **11.0.1 / SDK 11.0.101 (2026-12-08)**.
- **Support window is not a reason to move.** .NET 11 is STS: supported 2026-11-10 → **2028-11-14**, the same end date as .NET 10 LTS. The case for upgrading is features/performance and staying on the newest EF/ASP.NET line; the next LTS is .NET 12 (Nov 2027).
- **Container base image changes distro.** .NET 11 images are Ubuntu 26.04 **`resolute`**. There are **no `noble` tags for 11.0** (verified on MCR: `11.0-noble*` is 404, `11.0-resolute*` exists). Dockerfile must switch `10.0-noble` → `11.0-resolute` (SDK stage) and `10.0-noble-chiseled-extra` → `11.0-resolute-chiseled-extra` (runtime stage).
- **New hardware floor:** .NET 11 refuses to start on CPUs without x86-64-v2 (SSE4.2/POPCNT/CX16, i.e. anything since ~2013); R2R code targets x86-64-v3 on Linux. Check the production host CPU before deploying.
- **Biggest wins for this app** (details in section 5): free runtime/JIT/EF SQL improvements, actually turning on ReadyToRun (documented in AGENTS.md but **not configured anywhere**), a measured trial of `runtime-async`, and a simpler Home query using EF 11's improved `GroupBy`. Most C# 15 headline features (unions, closed hierarchies) have **no strong use here**; don't adopt them for their own sake.

## 2. Decisions needed from the owner

1. **Version bump:** owner tags manually; no tagging or release work in this plan. (Suggestion for when you do: 2.2.0, since the base image, CPU floor and provider major are ops-visible.)
2. **Production host CPU:** resolved 2026-12-23. `dalion-host` supports x86-64-v2, v3 and v4 (glibc `ld.so --help`, AVX2 present). Hardware floor (R10) is a non-issue and the v3 R2R code will be used.
3. **Composite image trial** (5.6) and **runtime-async trial** (5.2): OK to keep only if measured gains justify them?
4. **Keep .NET 10 LTS until .NET 12 (Nov 2027)?** Valid alternative: skip 11 entirely. The plan below assumes we go.

## 3. Upgrade scope

### 3.1 Toolchain and repo config

| File | Change |
| --- | --- |
| `global.json` | SDK `10.0.200` → `11.0.101` (`rollForward: latestFeature` kept). Install .NET 11 SDK locally first (only 8/9/10 are installed on this machine). |
| `src/Directory.Build.props` | `TargetFramework` `net10.0` → `net11.0`. `LangVersion` `14` → remove (C# 15 is the default for net11.0) or set `15`. Keep `AnalysisLevel=latest`; expect **new CA/IDE diagnostics under `-warnaserror`** that must be triaged (fix cause; suppression needs a comment). |
| `dotnet-tools.json` | `dotnet-ef` `10.0.14` → `11.0.1` (note: AGENTS.md says 10.0.16, manifest says 10.0.14: drift); `csharpier` `1.3.0` → `1.4.3` (1.4.x adds C# 15 syntax and targets net11). |
| `.github/workflows/release.yml` | Uses `global-json-file`, so the SDK follows `global.json`. Fix the two hard-coded Playwright paths `bin/Debug/net10.0/playwright.ps1` → `net11.0`. |
| `README.md` | "Requirements: .NET SDK 10.0.200", "uses .NET 10", Playwright paths `net10.0` → 11. |
| `AGENTS.md` | Update the facts: ".NET 10" (line 10), `net10.0`/C# 14 (121), Docker images (157), provider/`dotnet-ef` versions (162, 198), SDK (193, 198), current release. Also fix the stale `PublishReadyToRun true` claim (see 5.1). |
| `src/PLAN.md` | Table row Target (`net10.0`, C# 14), Data row (Microting "10.0.13 + EF 10.0.14... move to .NET 11 line when available" → done), SDK mentions, Docker section (`noble-chiseled-extra` → `resolute-chiseled-extra`), add this upgrade to Issues/Handover. |
| `src/PLAN-PW.md` | One ".NET 10" mention. |

Test projects inherit the TFM from `Directory.Build.props`; no per-project TFM edits are expected.

### 3.2 Dockerfile (`src/Motorsports.Web/Dockerfile`)

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
...
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra
```

- Verified tags exist: `sdk:11.0-resolute`, `aspnet:11.0-resolute-chiseled`, `-chiseled-extra`, `-chiseled-composite`, `-chiseled-composite-extra`.
- Keep `-extra` (tzdata is required for IANA zones such as `Europe/Brussels`; AGENTS.md gotcha). **Smoke-test time-zone resolution** in the new image, don't assume it carried over.
- Keep `USER $APP_UID`, exec-form `dotnet Motorsports.Web.dll --health-check` probe, `ENV DOTNET_*`. Re-verify non-root + port 80/8080 behaviour as in PLAN.md (the chiseled-image smoke test recorded there is the template: schema-only MariaDB, `/health` healthy on 8080 and on production-style port 80 with the `ms.dalion.eu` Host header).
- Record image size and `/health` ready time vs the 10.0 baseline recorded in PLAN.md (266,555,591 bytes, 2.38 s).
- `docker-compose/*` need no edit (they pull `ghcr.io/davidlievrouw/motorsports-web:${MOTORSPORTS_VERSION}` or the local `motorsports:latest`); their dotnet-based health probe is unchanged.
- MariaDB images (12.3.3 dev/prod, Testcontainers) are **unaffected**.

### 3.3 Packages (`src/Directory.Packages.props`)

Latest stable on nuget.org on 2026-12-23.

| Package | Now | Target | Note |
| --- | --- | --- | --- |
| Microsoft.EntityFrameworkCore, .Relational, .Design | 10.0.16 | **11.0.1** | `.Design` stays `PrivateAssets=all` in Web. |
| Microting.EntityFrameworkCore.MySql | 10.0.16 | **11.0.1** | Requires EF `[11.0.1, 11.0.999]` and **MySqlConnector `>= 3.0.0`**. |
| MySqlConnector (transitive) | 2.x | **3.0.0** | See risk R1. |
| Microsoft.AspNetCore.DataProtection.EntityFrameworkCore | 10.0.16 | **11.0.1** | |
| Microsoft.Extensions.Identity.Core / DependencyInjection.Abstractions / Hosting.Abstractions / Logging.Abstractions / Validation | 10.0.16 | **11.0.1** | |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.16 | **11.0.1** | |
| Serilog.AspNetCore | 10.0.0 | **11.0.1** | Has `net11.0` TFM; keeps Serilog.Sinks.Console 6.1.2 (unchanged). |
| MudBlazor | 9.17.0 | 9.17.0 | Already ships a `net11.0` asset group (needs Components.Web >= 11.0.0). |
| FluentValidation(+DI) 12.2.0, Vogen 8.0.7 (netstandard2.0 generator), Roslynator 5.1.0, Testcontainers.MariaDb 4.17.0, bunit 2.15.2, Playwright 1.66.1, NetArchTest.Rules 1.3.2, xunit.v3 4.0.4, xunit.runner.visualstudio 4.0.2, Microsoft.NET.Test.Sdk 18.13.0, Shouldly 4.3.0 | | unchanged | TFM-independent. Do **not** move to prerelease lines (BenchmarkDotNet 0.16-preview, Shouldly 5-preview, Vogen 9-beta). |

Do not mix 10.x and 11.x `Microsoft.*` packages (central pinning is off: `CentralPackageTransitivePinningEnabled=false`, so check `dotnet list package --include-transitive` for stragglers).

### 3.4 Ordered steps

1. Branch `net11`. Install SDK 11.0.101 (`global.json` pin forces it).
2. Baseline on 10: `dotnet build -warnaserror`, `dotnet test`, record Home SQL command count, Home timings, image size, startup time. (Done *before* any edit so before/after is comparable.)
3. Bump `global.json`, TFM, `LangVersion`, tools; `dotnet tool restore`.
4. Bump packages (3.3). `dotnet restore`; fix compile errors (expect none or few).
5. `dotnet build src/Motorsports.slnx -warnaserror`; triage new analyzer findings.
6. EF model check: `dotnet ef migrations has-pending-model-changes --project src/Motorsports.Infrastructure --startup-project src/Motorsports.Web`. **Do not add a migration** just because the snapshot `ProductVersion` differs; only add one if the model diff is real. Check `dotnet ef migrations script --idempotent` output is identical to the 10.x output (diff the two scripts).
7. `dotnet csharpier format .` then `dotnet csharpier check .`.
8. `dotnet test --solution src/Motorsports.slnx` (Testcontainers MariaDB, bUnit, architecture, Playwright) and `node --test src\tests\browser\reconnect.test.cjs`.
9. Dockerfile switch (3.2), local `docker build`, smoke test.
10. Docs (3.1). Do not tag; the owner tags and releases manually.
11. Only **after** the plain upgrade is green and committed: opportunity work (section 5), each item as its own measured commit.

## 4. Risk screen (breaking changes that touch this app)

| # | Area | Change | Applies? | Action |
| --- | --- | --- | --- | --- |
| R1 | **MySqlConnector 3.0** | Drops net9/net6 TFMs (we're on 11, fine); pooled-connection `ChangeDatabase`/`USE` semantics; `VARBINARY(16)`-as-Guid removed; XA isolation; experimental OTel conventions removed | Low. We use `MySqlException`/`MySqlErrorCode` (`DbOperations`), `MySqlConnectionStringBuilder` (`DatabaseConfiguration`), a dedicated `GET_LOCK` connection (migrator) and `AuthThrottleStore`. No Guid/XA/OTel use found. | Run the characteristics suites that cover deadlock retry/error classification, migrator lock concurrency, auth throttle, connection recovery (`ConnectionRecoveryCharacteristicsTests`). Verify `MySqlErrorCode` members used still exist (compile will tell). |
| R2 | **Antiforgery** | Razor Components endpoint no longer validates tokens itself; new automatic cross-origin CSRF middleware (`Sec-Fetch-Site`/`Origin`) | We call `app.UseAntiforgery()` explicitly, so token behaviour is unchanged. The new middleware **also** runs. | Keep `UseAntiforgery()` (cookie follows `Auth:SecureCookies`). Verify login, change-password and logout POSTs via browser **and** `WebApplicationFactory` clients (test clients send no `Origin`/`Sec-Fetch-Site`; confirm they are not newly rejected). Verify behind the reverse proxy that `Origin`/forwarded host agree (`ForwardedHeaders` known-proxy config). |
| R3 | Response compression | Always emits `Vary: Accept-Encoding` | Brotli on HTTPS enabled | Check any header-asserting test. |
| R4 | Kestrel strict HTTP compliance | Rejects extra connection-specific headers on h2/h3; closes h1 conn on CL+TE | Behind Nginx Proxy Manager; h1 upstream | None expected. Smoke through the proxy. |
| R5 | Blazor enhanced navigation | No `preload` hints on enhanced-nav responses | Yes (enhanced nav) | Cosmetic; verify page transitions still load scoped CSS (AGENTS: scoped stylesheet bundle in `App.razor` is needed for the reconnect dialog). |
| R6 | **Blazor JS / reconnect** | `blazor.web.js` changes (circuit pause, auth refresh, browser-options API) | **Highest-risk area.** `ReconnectModal.razor(.js/.css)` and the recovery logic hook Blazor internals. | `node --test src\tests\browser\reconnect.test.cjs` + `CircuitRecoveryBrowserTests` must pass unchanged; test mobile-sleep recovery manually (retention is 5 min / 20 circuits by design). |
| R7 | Obsolete Blazor APIs removed | `Router.PreferExactMatches`, `AddDataAnnotationsValidation`, etc. | Not expected (we use FluentValidation) | Compile will tell. |
| R8 | EF Core 11 | Throws when no migrations found; scaffolded migration class names include migration ID; split queries throw on concurrent modification; owned-JSON key obsoletions; Cosmos/SqlClient items | Not applicable except "no migrations found" (we have them) | Migrator tests (run twice / concurrently / against existing schema) must pass unchanged. |
| R9 | EF SQL shape changes | Pruned to-one joins, no redundant ORDER BY keys, no-op `CAST` stripping, reused single-result subqueries | **Positive, but changes SQL.** Anything asserting SQL text or command counts could shift. | Re-run the SQL-command-count tests (Home = O(1)). Diff generated SQL for Home/Rounds lists once, both versions. |
| R10 | Hardware floor / R2R target | x86-64-v2 required; R2R x86-64-v3 on Linux/Windows | Production host OK (v2/v3/v4). Dev machines: check if old. | Prod confirmed (decision 2). |
| R11 | Analyzer churn | New CA rules in SDK 11 (e.g. improved CA1873), IDE0410 | Under `-warnaserror` | Triage in step 5; don't blanket-suppress. |
| R12 | Roslynator/Vogen/CSharpier on new compiler | Source generators/analyzers built for older Roslyn | Vogen is netstandard2.0, Roslynator 5.1.0, CSharpier 1.4.3 | Build + format check will reveal; if Roslynator throws analyzer exceptions (AD0001), pin/wait for a newer release rather than suppress. |
| R13 | `Microsoft.Extensions.Validation` | Attributes no longer experimental | Package referenced | Remove any `#pragma`/`NoWarn` for the old experimental diagnostic if present. |
| R14 | OTel HTTP semconv tags by default | Hosting | No OTel in app | None. |

Not applicable (checked): Cosmos, SqlClient, OpenAPI 3.x, MVC, HttpSys, passkeys, WebAssembly, ImageTagHelper.

Rollback: revert the branch; the app and DB schema are unchanged by the upgrade (no migration), so .NET 10 images keep working against the same database.

## 5. Opportunities

Rule from AGENTS.md applies: *measure, don't guess*. Every item below is a candidate; adopt only with a before/after number or a clear readability win. Baselines: PLAN.md records Home = 11.156 ms / 272.17 KB per call (Windows/.NET 10.0.4, local MariaDB) and chiseled image 266.6 MB / 2.38 s ready. No BenchmarkDotNet project exists in the tree today (`Motorsports.Benchmarks` is in `InternalsVisibleTo` but not in `Motorsports.slnx`); use the Home characteristics harness with warmup+timed loops, or re-add a small benchmark project if repeatable numbers are wanted.

### 5.1 Turn on ReadyToRun properly (startup/CPU) — **recommend, independent of 11 but best done with it**

AGENTS.md states `PublishReadyToRun` is true, but no `.csproj`/`.props`/Dockerfile sets it (only `TieredPGO` is in `Motorsports.Web.csproj`), so the image ships JIT-only. R2R needs a RID at publish: `-r linux-x64` (or `$(TARGETARCH)`-mapped for arm64) with `--self-contained false`. .NET 11 raises the Linux R2R target to x86-64-v3 (better codegen, requires modern CPU; older CPUs just JIT more). Expect lower cold-start CPU and faster first requests; trade-off is larger image layer. Measure ready-time, first Home request, image size. If adopted, make AGENTS.md true.

### 5.2 `runtime-async` — **trial, keep only if it wins**

`<Features>runtime-async=on</Features>` (no `EnablePreviewFeatures` needed on net11.0; opt out per project with `UseRuntimeAsync=false`). The BCL (and MySqlConnector 3.0, per its release notes) is already built with it, so our own code is the only part left on compiler state machines. Our code is async-heavy at the edges (handlers, `InTransactionAsync`, `LookupCache` `ValueTask` paths, EF interceptors). Expected: fewer allocations and cleaner profiler stacks, smaller assemblies. Trial scope: Infrastructure + slice projects + Web via `Directory.Build.props`. Gate: full test suite green, Home allocation/time not worse, no debugger/diagnostics regressions. Microsoft's own page still calls it "preview" in one place, so keep it behind a single property that is trivial to remove.

### 5.3 EF Core 11 SQL improvements — **free, verify**

- To-one join pruning / redundant `ORDER BY` removal / reused single-result subqueries: our Home and list queries navigate `SeasonRef!.Sport`, `StatusRef!.Step` heavily. Diff the SQL for Home, Round list, Event history.
- No-op `CAST` stripping: possibly relevant to Vogen-converted string keys (`SportName`, `VenueName`, `StatusName`) compared in predicates/joins; a stripped cast can let MariaDB use the index. Check generated SQL for `CAST(` before/after.
- `MaxBy`/`MinBy` translation and `List<T>.Exists` translation: available if a query wants them; not a reason to rewrite anything.

### 5.4 Simplify the Home query with improved `GroupBy` — **candidate, measure**

`HomeService.GetHomeOverviewAsync` computes the earliest open round per sport with a `GroupBy` + `Join` on anonymous `{Sport, Date}` keys, fetches all ties, then regroups client-side (`GroupBy(...).Select(g => g.OrderBy(Id).First())`). EF 11 can compose after `First()` per group (`GroupBy(sport).Select(g => g.OrderBy(date).ThenBy(id).First())` then join the venue). Benefits: one server-side shape, no over-fetch of ties, less client LINQ, less code. Must keep **Home = O(1) SQL commands** and identical results (existing Home characteristics tests are the safety net). Only merge if SQL plan/time is not worse on MariaDB (the Microting provider's translation of this shape is the unknown; try it, check `EXPLAIN`).

### 5.5 LINQ `Join` ergonomics — **optional, readability**

~16 `.Join(... (round, venue) => new { Round = round, VenueCountry = venue.Country })` sites (Home 5, Rounds 5, Sports, Venues, Seasons). .NET 11 adds tuple-returning `Join`/`GroupJoin` overloads and `FullJoin`. EF Core 11 documents `FullJoin` translation; **tuple-returning `Join` translation is not documented for EF, verify before relying on it.** Only worth it if it translates cleanly and reads better; not worth a mass edit otherwise.

### 5.6 Container: composite runtime image — **trial**

`aspnet:11.0-resolute-chiseled-composite-extra` ships the framework R2R-compiled as a composite image: better startup/steady-state at some size cost. Compare against `-chiseled-extra` on the same numbers PLAN.md tracks (image bytes, `/health` ready time, working set under `DOTNET_GCHeapHardLimitPercent=50`). Keep the smaller one unless composite shows a clear startup win. Re-check GC env settings (`DOTNET_gcServer=0`, concurrent GC off, `TieredPGO`) still behave; re-measure container memory vs the run-script limit.

### 5.7 Blazor Server features — pilot only if a problem exists

| Feature | Fit | Verdict |
| --- | --- | --- |
| **Auto circuit pause on tab inactivity** (`Microsoft.AspNetCore.Components.Server.AutoPause`, opt-in via `WithBrowserOptions(o => o.AddAutoPause(...))`) | Matches the "memory bytes are gold" rule: hidden-tab circuits free server memory. | Overlaps with our custom reconnect/recovery and mobile-sleep handling; unsaved form state is not durable by design. Pilot behind the browser tests; don't ship without them. |
| `WithBrowserOptions` / `ConfigureBrowser` (server-side C# browser startup options) | Could replace parts of custom `Blazor.start` options | Look at `ReconnectModal.razor.js`; migrate only if it deletes code. |
| `Circuit.RequestCircuitPauseAsync` (server-triggered pause) | Planned shutdowns | No: needs durable circuit state; deploys are manual restarts. Skip. |
| Circuits pick up refreshed `ClaimsPrincipal` | Auth cookie sliding/`RefreshSignInAsync` flows | Automatic; verify `UseForcePasswordChange` still behaves after password change. |
| `[SupplyParameterFromTempData]` / `ITempData` for SSR | Flash messages after POST-redirect-GET (login failures carry `rememberMe=true` via query today) | Possible readability win on auth pages only; low priority. |
| `Virtualize` improvements (variable heights, `OverscanCount` default 3 → 15, `AnchorMode`) | App uses `MudDataGrid`, not `Virtualize`/`QuickGrid` | No action. If `Virtualize` is introduced later, note the new default overscan. |
| `QuickGrid` URL-driven paging/sorting, `OnRowClick` | App uses MudBlazor only (binding rule) | No action. |
| `EnvironmentView`, `GetUriWithFragment`, `DisplayName<T>`, async form validation, SSR client-side validation | Forms use FluentValidation with inline errors | No action. |

### 5.8 C# 15 / .NET 11 language & library features

| Feature | Use here? |
| --- | --- |
| Collection-expression arguments `[with(capacity: n), ..x]` | Small, opportunistic: places that construct `HashSet`/`Dictionary` with a comparer or capacity (e.g. winners `ToHashSet()` in `RoundWinnersFields`/`SeasonWinnersFields`, test fixtures `new(StringComparer.Ordinal)`). Apply when touching the code; no sweep. |
| Union types (`union`) | `Result<T>`/`Error` is a purpose-built `readonly record struct` with `IsSuccess/Value/Error`, and `DbOperations` consumes it via `IsSuccess`. A union would change every call site for little gain and adds tooling risk (EF/Vogen/analyzers). **Skip.** Revisit if a real closed set of outcomes appears (e.g. a typed result of a handler with several distinct success shapes). |
| Closed hierarchies (`closed`) | No abstract hierarchies in the codebase. Skip. |
| Labeled `break`/`continue`, IDE0410 | No `goto`/flag-loops found. IDE0410 will flag any; let the analyzer decide. |
| Extension indexers | The extension-member style is already `extension(T x)` (C# 14). No indexer needs. |
| `EqualityComparer<T>.Create`, `LINQ FullJoin`, new Stream types, ZSTD, `Decimal*`, `Process` helpers, MemoryCache metrics, async options validation (`IAsyncStartupValidator`) | No current need. `LookupCache` is bespoke (stale-while-revalidate with `Interlocked.Exchange`) and not a `MemoryCache`. Sport images are already served from byte arrays. |
| MySqlConnector 3.0 typed reads without boxing, zstd wire compression | Boxing win is automatic. Wire compression is pointless on a Docker-local link; leave `UseCompression` off. |
| Memory-safety preview (`unsafe` relaxations) | `FuzzyMatcher` uses `stackalloc`/spans; **no** need to enable `LangVersion=preview`. Skip. |

## 6. Validation matrix (must all be green before tagging)

1. `dotnet build src/Motorsports.slnx -warnaserror` (clean)
2. `dotnet csharpier format .` then `dotnet csharpier check .`
3. `dotnet test --solution src/Motorsports.slnx` (unit, characteristics on Testcontainers MariaDB, architecture, Playwright)
4. `node --test src\tests\browser\reconnect.test.cjs`
5. Migrator: run twice, concurrently, against an already-migrated DB; `dotnet ef migrations script --idempotent` diff vs 10.x output is empty
6. Docker: build, run non-root, `/health` healthy on 8080 and on port 80 with `ms.dalion.eu` Host, time zone `Europe/Brussels` resolves (tzdata), image size/ready time recorded
7. Unicode regression (synthetic accented text) passes with MySqlConnector 3.0
8. Manual: login/remember-me/change-password/logout via the reverse proxy (CSRF changes, R2), phone-width pass for reconnect modal

## 7. Estimated effort

- Plain upgrade (3.1–3.4 steps 1–10): ~0.5–1 day, dominated by test runs and Docker smoke test.
- Opportunity work (5.1–5.4, 5.6): ~1–2 days including measurements; 5.5 and 5.7 only if the earlier numbers justify it.
