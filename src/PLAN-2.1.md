# Motorsports 2.1.0 – review follow-ups

Implementation plan for the changes requested after the first review period. Read `AGENTS`/Copilot instructions and `src/PLAN.md` first;
all project rules (vertical slices, performance, EF rules, Vogen, CSharpier, `-warnaserror`) apply unchanged.
Release: **2.1.0** (features, so minor bump). Update `version.txt` and `src/PLAN.md` (new phase, Issues, Handover) when done.

Status legend: `[ ]` todo, `[x]` done. All open questions are answered (see the end of this file); no `OPEN` items remain.

## Working agreement

- **Order is binding: 1, 2, 4, 3.** One commit per work item (tests and docs for that item included), one release **2.1.0** at the end (`version.txt` bump in the last commit). Run the end-of-phase routine once at the end; build + relevant tests after each item.
- **No schema change, no migration, nothing persisted for new concepts** (e.g. "done" rounds, current season are computed by queries).
- Cross-item constants: `Status.Step` values differ per fixture (Home tests: Postponed 10; Playwright fixture: Postponed 2), so never compare Step values against a hardcoded Postponed step; use the status **name** (`StatusName.Postponed`) where this plan says so, and the documented `< 2` / `>= 2` otherwise.
- User-visible dashes in new text are the en dash `–` (U+2013), like the existing date range `start – end`. Files stay UTF-8.

## Work items

### 1. Seasons overview: collapsible sport list `[x]`

Problem: `/seasons` renders one `MudDataGrid` per sport with all seasons; on mobile it is very long and hard to scan.

Target (`Motorsports.Seasons/Pages/SeasonList.razor`):
- One `MudExpansionPanels` (`MultiExpansion="true"`) with **one panel per sport**, all **collapsed** by default.
  - Panel header: sport logo (existing `SportImage.Url`, `SportAccent.Style` thin accent), sport name, season count (e.g. chip).
  - Panel order: sports in `ListAsync` order (ordinal by sport name).
  - Panel body: plain list of seasons (newest first, same ordering as `SeasonService.ListAsync`). Each row is **one link** (`MudLink`, whole row clickable) to `/seasons/details/{id}`. Row text rules (decided, Question 3):
    - Season **with rounds**: link text = label, or the date range `start – end` (`DateDisplay.Format`) when the label is empty. Dimmed secondary text = `start – end` (omitted when it is already the link text) and the round count (`1 round` / `N rounds`).
    - Season **without rounds** (no dates): link text = `{Label} – no rounds` when it has a label, otherwise `{Sport} – no rounds` (the sport name as shown in the panel header). No secondary text.
    - No per-row child component, no buttons per row.
- Edit / Delete / Teams actions are removed from the list; they already exist on `SeasonDetails` (Edit, Season entries, Delete). Keep the "New season" button in the page header. The team count (`SeasonEntryCount`) is **not** shown on the list any more (decided, Question 7); it stays in `SeasonRow`/`ListAsync` untouched (no service change) and remains visible on `SeasonDetails`.
- Keep `?sport=` support: when present, only that sport is shown and its panel is expanded. When only one sport has seasons, expand it.
- Sports without seasons are not listed (current behaviour).
- Layout must work at 360 px and on desktop (tap target at least 48 px high on rows; header does not wrap awkwardly).
- Performance: no extra queries (reuse `ListAsync`; the group-by stays in memory over the single result). Do not make the page heavier than today; collapsed panels should not render large markup more than needed (rows are simple `MudLink`s; if a sport can exceed ~50 seasons, keep it simple anyway: seasons per sport are few).
- Tests: update bUnit/web/Playwright tests that expect the data grid on `/seasons` (`SeasonsRoundsBrowserTests`, `TeamsParticipantsSeasonsBrowserTests`, `ReferenceDataWebTests`, `SeasonCharacteristicsTests` as applicable). Add: panels exist per sport and are collapsed; expanding shows a link to `/seasons/details/{id}`; `?sport=` expands that sport only (and an unknown/season-less sport shows "No seasons found."); the three row-text cases above (label + rounds, no label + rounds, no rounds with and without label); at a 360 px viewport no horizontal overflow (Playwright). Also verify that no other page links to the removed list actions in a way that breaks (`/seasons/edit/{id}`, `/seasons/delete/{id}`, `/seasons/{id}/entries` routes themselves stay).

### 2. Home: "Next up" tile shows event history `[x]`

Problem: the very-next-up tile (top "Next up" block) has no event history, while the "Next up by sport" tiles do.

Target (`Motorsports.Home`):
- `HomeService.GetHomeOverviewAsync`: compute event history for `veryNextUp` too, using the **same batched** `GetEventHistoryAsync` call (pass `nextUpBySport` + `veryNextUp` concatenated, when `veryNextUp` is not null, so the SQL command count does not change; the history query already excludes the selected round ids and filters by sport, venue, championship/non-championship, Step > 1, last 10 years, cap 50). Keep the existing "no selected rounds, no query" guard (it now evaluates the concatenated list). `veryNextUp` and the by-sport rounds are always different sports (`nextUp` has one round per sport), so histories cannot mix. Consequence: an overview with **only** a very-next-up round (no by-sport rounds) now runs the two history commands where it ran none before; that is expected. Return it in `HomeOverview.VeryNextUp.EventHistory` (`with { EventHistory = ... }`, same as the by-sport tiles).
- `Home.razor`: render the same "Event history (last 10 years)" section under the very-next-up tile. **Extract the history list into one shared Razor fragment/component** (a single `RenderFragment<HomeHistoryItem[]>` or small component used by both tiles) so the two tiles cannot drift. No per-row child component.
- Rounds to acquire tiles: unchanged, no history (decided).
- Tests: extend `HomeCharacteristicsTests` (very-next-up has history within the ten-year bounds, excludes itself, respects the non-championship rule; the SQL command count of the existing seeded overview (very-next-up **and** a by-sport round) stays **exactly 4**, i.e. zero extra commands; the existing O(1) test keeps that expectation until item 4 raises it by one. The existing seed's very-next-up is round 6 (MotoGP, Spa, non-championship): assert its history contains the non-championship Spa rounds of the ten-year window and none of the numbered (championship) ones. Note the seed's 'Postponed' (Step 10) round is part of that history because history uses `Step > 1`; that is existing behaviour, do not change it) and `RoundsHomeBrowserTests` (history section visible under the very-next-up tile, and still under the by-sport tiles).

### 3. "Remember me" (longer sign-in) `[x]`

Reference: `C:\_git\MovieDB` (same setup). There the login form has a `RememberMe` checkbox, `LoginForm` has `bool RememberMe`, and `LoginAsync` signs in with `isPersistent: form.RememberMe`.

**Root cause of "asked to log in again within hours on my phone" (investigated, code read, not yet reproduced on the phone):**
- `AuthEndpoints.CompleteLoginAsync` calls `SignInAsync(user, isPersistent: false)`, so `ms.auth` is a **session cookie** (no `Expires`/`Max-Age`). The configured `ExpireTimeSpan` = 7 days / `SlidingExpiration` (`Program.cs`) only limits the *server-side ticket*; it never reaches the browser, so the "7 days" are theoretical. Mobile browsers (iOS Safari, Chrome Android, home-screen shortcuts) drop session cookies when the tab/app process is killed or discarded in the background, typically within hours. That matches the symptom exactly.
- Ruled out by code review: security stamp changes (nothing bumps `SecurityStamp` except a password change; `RevalidatingAuthStateProvider` and `SecurityStampValidator` compare the same value), key ring churn (keys persisted in the DB with a fixed application name `Motorsports`; verified across container replacement on 2026-10-26), circuit expiry (expired circuits reload the page, which re-sends the cookie), force-password-change middleware, `SecureCookies` (cookie is set `Secure` only; only a wrong proxy scheme could matter and it would break login entirely, not after hours).
- Still possible but unlikely (check only if the persistent cookie does not fix it): server restarts/deployments that restore a DB dump **without** the `DataProtectionKeys` rows (dumps ignore that table by design; see PLAN.md) invalidate every cookie; the Docker proxy IP in `ForwardedHeaders:KnownProxies` changing does not affect cookies.
- The implementer must confirm the diagnosis before and after: in the phone/desktop browser devtools (Application > Cookies) `ms.auth` currently shows *Expires: Session*; after the change with "Remember me" it shows a date about `RememberMeDays` away.
- Consequence for this plan: remember-me **is** the fix, not just a convenience. Decided (Question 3b): the checkbox is **unchecked by default**; the user ticks it on the phone.

Target:
- `Motorsports.Auth/Validators.cs`: `LoginForm` gets `bool RememberMe` (default false; checkbox posts `RememberMe=true`). No validator rule needed.
- Failed login keeps the choice (decided, Question 8): `AuthEndpoints.LoginFailedUrl` (two call sites: invalid input, wrong credentials) gets a `bool rememberMe` parameter and appends `&rememberMe=true` only when ticked (`LoginFailedUrl(form.ReturnUrl, form.RememberMe)`); `Login.razor` reads `[SupplyParameterFromQuery] bool RememberMe` and renders `checked` accordingly. A plain visit to `/login` stays unchecked. The username is still not preserved (unchanged). 429 throttle rejections are direct responses, unchanged.
- `Login.razor`: add a checkbox `<label class="auth-remember"><input name="RememberMe" type="checkbox" value="true" checked="@RememberMe" />Remember me</label>` between the password field and the submit button. The label text is the static string "Remember me" (decided, Question 6; no option lookup in the page, no hint text). Add `.auth-remember` styling to `Motorsports.Auth/wwwroot/auth.css` (MovieDB has an example; checkbox + label inline, readable in dark and light theme, tap target at least 48 px high, 360 px OK). Unchecked by default (decided).
- `AuthEndpoints.CompleteLoginAsync`: sign in with `AuthenticationProperties { IsPersistent = form.RememberMe, ExpiresUtc = ... }` (see Lifetime below) instead of `isPersistent: false` (currently line ~197). Keep everything else (antiforgery check, throttle reservation before hashing, `returnUrl` validation, force-password-change redirect) unchanged. `ChangePassword` uses `RefreshSignInAsync`, which keeps the existing persistence choice; verify this (a remembered session must stay remembered after a password change; a non-remembered one must stay a session cookie).
- Lifetime (**decided, Question 3: 30 days sliding**): default `Auth:RememberMeDays` = 30. Mechanics: with `isPersistent: true` the cookie gets `Expires` = `ExpireTimeSpan` and is re-issued with a new expiry when it slides (after half the period has passed). With `isPersistent: false` it is a session cookie, but its server-side ticket also uses `ExpireTimeSpan`. Use a new option `Auth:RememberMeDays` (in `AuthOptions`, `int`, default 30, validated range 1–365 with `ValidateOnStart`, like the other auth options) for the remembered mode. The non-remembered ticket stays **7 days as a constant, not an option**: a `public const int SessionTicketDays = 7` on `AuthOptions` (must be public: `Program.cs` in `Motorsports.Web` currently hardcodes `TimeSpan.FromDays(7)` for the global `ExpireTimeSpan` and must reference the same constant, so the value lives in one place; internals are not visible to Web). Already-signed-in sessions (session cookies) are not converted; they keep working until the browser drops them, and the next login with the checkbox ticked creates the persistent cookie. Because `ExpireTimeSpan` is one global value, set the lifetime **per sign-in** with `AuthenticationProperties { IsPersistent, ExpiresUtc }` via `SignInManager.SignInAsync(user, properties)` (remembered: now + `RememberMeDays`; not remembered: now + 7 days) and keep the global `ExpireTimeSpan`/`SlidingExpiration` as the sliding window. The ASP.NET Core cookie handler renews with the ticket's own window (`ExpiresUtc - IssuedUtc`), so a 30-day ticket should renew to 30 days; **verify with a test** (below) rather than assume. Fallback only if the test shows the window collapses to the global value: set the global `ExpireTimeSpan` to `RememberMeDays` and cap non-remembered tickets through `ExpiresUtc` instead.
- `ChangePassword` / `RefreshSignInAsync`: it re-signs in with the existing auth properties, so persistence **and the existing `IssuedUtc`/`ExpiresUtc` window are kept** (no fresh window, no conversion between modes). This is the accepted behaviour (sliding renewal keeps extending it on later requests); the tests only assert that persistence/lifetime class is unchanged.
- Keep these working: `SecurityStampValidator` revalidation every 5 min (changing password invalidates other devices), `RevalidatingAuthStateProvider` for circuits, Data Protection keys persisted in the DB (Production: RSA certificate-encrypted) so remembered cookies survive restarts and deployments. Document in README that **losing the key ring or the certificate logs everyone out**, and that a remembered cookie is a long-lived bearer credential (HttpOnly, SameSite=Lax, Secure when `Auth:SecureCookies`).
- Update `AGENTS`/Copilot instructions "Auth" bullet and README with the new option and behaviour.
- Tests (characteristics, MariaDB): extend `AuthCharacteristicsTests`: without `RememberMe` the `Set-Cookie` for `ms.auth` has **no** `expires`/`max-age`; with `RememberMe=true` it has an expiry about `RememberMeDays` from now; a remembered session still works after a password change; logout removes the cookie in both modes; throttling/antiforgery behaviour unchanged for both modes. Add a test for the sliding-renewal question above **without a fake clock** (the test projects have no fake `TimeProvider` and the cookie handler reads its own): build an aged ticket with the app's `CookieAuthenticationOptions.TicketDataFormat` (`IssuedUtc` = now − 16 days, `ExpiresUtc` = now + 14 days, `IsPersistent = true`, real principal from the signed-in user), send it as the `ms.auth` cookie, call an authenticated endpoint, assert the re-issued `Set-Cookie` `expires` is about `RememberMeDays` (30) from now, not 7 days; same for a non-remembered aged ticket (`IsPersistent = false`, 7-day window): renewal re-issues a cookie **without** `expires`. Also test a failed login with `RememberMe=true` redirects to a URL containing `rememberMe=true` and the login page renders the box checked, and a plain `/login` renders it unchecked. Playwright: the checkbox is present on `/login`, unchecked by default, usable at 360 px; a remembered login produces an `ms.auth` cookie with `expires` > 0 (about `RememberMeDays` away), a non-remembered one has `expires == -1` (session cookie), and a new browser context seeded only with the **persistent** cookies of the first (simulating a browser restart, which drops session cookies) is still signed in for the remembered login and is redirected to `/login` for the non-remembered one.

### 4. Home: "Current seasons" segment `[x]`

Add a new block to the home page (`Motorsports.Home`), placed **last** on the page, after "Next up by sport" and "Rounds to acquire" (decided, Question 4). Note: `PLAN.md` Phase 6 records that a "Latest seasons" block existed in legacy and was removed after review; this is a **different, cheaper** block, so keep it to one small query.

Round states for this block (**decided, Question 2**; computed in the query, nothing persisted):
- **Open** round: `Status.Step < 2` **or** status name = `StatusName.Postponed`. A postponed round is not finished: it keeps its season current.
- **Done** round: every other round (`Step >= 2` and not Postponed), i.e. Finished, Stopped and **Cancelled** (Cancelled is an end state).
- This differs on purpose from next-up, rounds to acquire and event history, which keep their existing pure-`Step` rules (a Postponed round is not in next-up). Do not change those. Compare the status **name** via the Vogen `StatusName.Postponed` instance directly in the predicate (no `.Value`), and never hardcode a Postponed `Step`.

Definition of "current season" (**decided, Question 1 = A**): for each sport, the season with the **latest start date** (earliest round date of the season, as `SeasonService` computes it) among the seasons that have at least one **open** round – i.e. the season in progress or upcoming. A stale old season with a forgotten open round can still win when the newer season is fully done; this is accepted (no recency guard). Ties on start date: highest season id. Sports without such a season are omitted; a season without rounds can never qualify. The block header is "Current seasons". Not date-based, so no `today` parameter needed.

Tile content (decided, Question 4):
- sport logo + name (same `home-round-heading` look, `SportAccent` border), season label (fallback: date range), date range (`DateDisplay.Format`, min/max over **all** rounds of the season), progress text `x/y rounds done` (`x` = done rounds, `y` = all rounds, per the definitions above) plus a small `MudProgressLinear` with `x/y`, and a link to `/seasons/details/{id}`.
- Tiles ordered **alphabetically by sport name (ordinal)** (decided, Question 4), in a `MudGrid` (`xs=12 sm=6 md=4`), same as "Next up by sport". No per-row child components.

Implementation:
- `HomeModels.cs`: `HomeCurrentSeason(SeasonId Id, SportName Sport, bool SportHasImage, string? Label, DateOnly Start, DateOnly End, int RoundCount, int DoneRoundCount)` (dates are non-null: a current season always has rounds). Decided (Question 9): the tile renders the logo `<img>` (`/sports/image/{sport}`) **only when `SportHasImage`**, projected in SQL as `Sport.Image != null` so the blob is never loaded; accent via `SportAccent.Style`. The existing Home tiles are not touched. When no sport qualifies, the whole block (header included) is omitted; add `HomeCurrentSeason[] CurrentSeasons` to `HomeOverview`.
- `HomeService`: **one** additional aggregate query (EF, `AsNoTracking`, projection, MIN/MAX/COUNT in SQL, no N+1, no entity loading); select the per-sport winner in SQL where it translates, otherwise a small in-memory `GroupBy` over the already aggregated season rows (one row per season that has an open round, which is bounded). The query must not filter rounds before aggregating counts (`RoundCount`/`DoneRoundCount`/dates cover all rounds of the season; only the season selection uses open rounds). Update the "Home = O(1) commands" test expectation from 4 to 5 reads (next-up, rounds to acquire, history rows, history winners, current seasons), and nothing more (item 2 must already have left it at 4). Consider `EF.CompileAsyncQuery` only if it measurably helps (existing Home benchmark `Motorsports.Benchmarks` must be re-run and result recorded in PLAN.md).
- `Home.razor`: new section, keep `home-round`/`app.css` classes, add new CSS only if needed.
- Does not depend on "today".
- Tests: `HomeCharacteristicsTests` with synthetic seed (extend the existing Home seed, which has Scheduled 0, ReadyToWatch 1, Postponed 10, Finished 20; **add** `Stopped` 21 and `Cancelled` 22 statuses and extra seasons/rounds in a new test with its own schema reset, so the existing test's ids and expectations stay untouched; include a sport whose image is null and one with an image to cover `SportHasImage`): sport with two seasons (old done, current with open rounds) shows the current one only; sport with only done seasons is omitted; a season whose only non-done round is **Postponed** is still current; a season whose remaining rounds are only **Cancelled** is done and omitted; a stale-open older season beats a fully done newer one (accepted behaviour, documents the rule); start-date tie resolves to the highest id; counts, `x/y` and dates cover all rounds; a season with zero rounds is never listed and does not crash; tiles ordered by sport name; SQL command count constant (5). Browser test (`RoundsHomeBrowserTests`): the block renders last, with the link to `/seasons/details/{id}`, on a 360 px viewport without horizontal overflow.

## Decisions and answered questions (kept for the record)

1. ~~What is a "current season"?~~ **Answered: A** (per sport, latest season with an open round; no recency guard for stale open rounds).
1b. ~~Done/open semantics?~~ **Answered:** Postponed is **open** (not finished, keeps the season current); Cancelled is an end state (done). Counter is `Done`, computed by query, not stored.
1c. ~~Seasons list row text without rounds?~~ **Answered:** `{Label} – no rounds`, or `{Sport} – no rounds` without label.
1d. ~~Current seasons tile order?~~ **Answered: alphabetical by sport name.**
1e. ~~Work order / commits?~~ **Answered:** 1, 2, 4, 3; one commit per item; single 2.1.0 release.
3c. ~~Remember-me label?~~ **Answered:** static "Remember me".
2. ~~Should the "Rounds to acquire" tiles also show event history?~~ **Answered: No.**
3. ~~How long should "remember me" keep you signed in?~~ **Answered: 30 days sliding**, option `Auth:RememberMeDays`.
3b. ~~Checked by default?~~ **Answered: No.**
4. ~~What should a current-season tile show, and where should the block sit?~~ **Answered: defaults** (tile content as listed in item 4; block at the bottom, after "Next up by sport" and "Rounds to acquire").

7. ~~Seasons list: show team count?~~ **Answered: No** (A); see item 1.
8. ~~Remember-me state after a failed login?~~ **Answered: preserved** via `rememberMe=true` query (B); see item 3.
9. ~~Sport logo on current-season tiles?~~ **Answered: only when the sport has an image** (B); see item 4.

## Definition of done (all items)

1. `dotnet build src/Motorsports.slnx -warnaserror` clean.
2. `dotnet csharpier format .` then `dotnet csharpier check .`.
3. `dotnet test --solution src/Motorsports.slnx` green (characteristics via Testcontainers; Playwright suite for the browser cases).
4. Visual check at 360 px and desktop (dark + light theme) for `/seasons`, `/`, `/login`.
5. `version.txt` -> `2.1.0`; update README/Copilot instructions (auth option, current release), `src/PLAN.md` (new phase ticked, Issues, Handover). No schema changes expected, so no migration.
