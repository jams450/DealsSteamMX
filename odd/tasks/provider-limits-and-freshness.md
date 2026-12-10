# Provider rate limits and per-provider freshness window

Close the existing base before adding stores: one rate limit per provider in its own configuration section, and a freshness window in hours per provider.

Specs quote the requester's own strings. No requirement is added that they did not state.

## Specs

**S1** — Configuration keys follow the sections already in use, never a new `ProviderLimits` group:

> "que las keys sean como las que tenemos no  ProviderLimits sino ITAD__RateLimit GgDeals__RateLimit etc."

**S2** — The freshness window is per provider and expressed in hours:

> "colcoar ventana por provedor en horas para que igual quede configurable"

**S3** — Only what exists is changed; no new store is added in this work:

> "primero modifiquemos lo que ya tenemos antes de agregar tiendas para cerrar la base antes de agregar"

**S4** — The window value is 24 hours everywhere (chosen answer to the freshness question):

> "Ventana diaria: 24 h en todo"

## Tasks

| ID | Spec | Route | Task | Commit |
| --- | --- | --- | --- | --- |
| T1 | S1 | inline | Move every provider budget into its own section (`ITAD__RateLimit`, `GgDeals__RateLimit`, `Epic__RateLimit`, `Microsoft__RateLimit`, `Steam__RateLimit`), defaults equal to today's values, `JobBudgets` keeps retention/purge only | |
| T2 | S1 | inline | RED check: the new keys drive each governor, and the old keys no longer exist | |
| T3 | S2, S4 | inline | `FreshnessHours` per provider (default 24) feeds the per-phase gates; `CatalogFreshness.Hours` becomes 24 | |
| T4 | S1 | inline | Steam gets a governor of its own (store search, app details, wishlist) | |
| T5 | S4 | inline | Notifier snapshot window defaults to 24 h, aligned with the freshness window | |
| T6 | S4 | inline | Frontend fallback constant and the Spanish badge labels stop saying 72 | |
| T7 | S1, S2 | inline | Documentation: `AGENTS.md` config section, `docs/JOBS_RATE_LIMITS.md`, notifier docs | |

## Log

**L1** (original request, verbatim):

> "que las keys sean como las que tenemos no  ProviderLimits sino ITAD__RateLimit GgDeals__RateLimit etc. puedes leer el example del env @.env.example o mejor o paso a txt y colcoar ventana por provedor en horas para que igual quede configurable. primero modifiquemos lo que ya tenemos antes de agregar tiendas para cerrar la base antes de agregar"

**L2** (decision, selected option): "Ventana diaria: 24 h en todo" — monitor, per-phase gates, wishlist badge, discover page and the notifier snapshot window all move to 24 h. The bundle-expiry 72 h window (`BundleAlertPolicy`) is a different rule and is **not** touched.

**L3** (evidence, not a requirement): `.env.example` cannot be read or written in this session — the harness safety policy blocks every `.env*` path. The convention was taken from `AGENTS.md` and from the provider `SectionName` constants, and the new keys are documented in `AGENTS.md` instead. The example file remains for the requester to update.

**L4** (measured, before any edit): `EpicRequestGovernor` and `MicrosoftRequestGovernor` already exist (`ServiceCollectionExtensions.cs:197,202`); Steam and SteamGridDB have no governor. Per-provider limits live today in `JobBudgets:<Provider>`, which is the group this work replaces.

**L5** (scope, own decision): SteamGridDB and IGDB stay outside this work. They are not price phases, they never appear in a freshness gate, and adding a governor to the cover chain multiplies the surfaces this slice has to verify. They are recorded as pending, not silently governed.

**L7** (inventory, measured, not from the `.env` file — the harness blocks every `.env*` path): the code expects 87 configuration keys across 17 sections, handled by 100+ option properties, and **every property is read outside its own class** — there is no dead option. The real gap was delivery: `docker-compose.yml` enumerates the `api` environment with no `env_file`, so 39 keys the code already read never reached the container and silently fell back to code defaults. The parent added all 39 (24 of them the new per-provider keys) plus the two `Auth` knobs, `Ntfy__PollSeconds`, `JobBudgets`, `Wishlist`, `SteamGridDb` and the `Proxy`/`Database` trio, all interpolated with `:-default` values identical to the code defaults. The `api` environment now carries 105 variables and zero expected keys are missing. `docker-compose.yml` is delivery configuration: restarting with it is `Risk: item 5` and belongs to the requester.

**L8** (keys that die with this work): `JobBudgets__Itad__*`, `JobBudgets__GgDeals__*`, `JobBudgets__Epic__*` and `JobBudgets__Microsoft__*` are no longer read. `JobBudgets` keeps only `RetentionDays` and `PurgeBatchSize`. Their values move to `ITAD__RateLimit` (per minute) and the equivalent keys of each provider.

**L9** (delegation result, T2/T3/T4/T5): Steam now draws every attempt from `SteamRequestGovernor` (`SteamStoreClient`, `SteamWishlistClient`, one lease per attempt, 429 reported back), and ten checks pin it: five section defaults, the 24 h window, two burst bounds, cross-provider independence and the shared-budget attempt. Freshness became `ProviderFreshnessSettings` (business layer, injected, 1..720 refused instead of coerced), each phase gate reads its own provider's hours, and `CatalogFreshness.Hours`, `CatalogPriceRefreshLimits.DefaultAgeHours` and `Ntfy:MaxSnapshotAgeHours` are 24.

**L10** (parent fixes after the handoff): `checks/Jobs.Checks/NumericJobOptionChecks.cs` still asserted the old 72 h job default in five places — updated to 24, that project is green. `Steam:FreshnessHours` was validated, loaded and then read by nobody, because the Steam phase is gated by the caller's window: `RefreshStalePricesAsync` now takes `int? ageHours` and falls back to the configured Steam window, so the key either works or does not exist.

**L11** (accepted consequence, must stay visible): the background provider pass used to gate ITAD, gg.deals, Epic and Microsoft at `ITAD:RefreshAfterDays` (7 days). It now gates each of them at its own `FreshnessHours` (24 h), so that pass asks roughly **seven times more often** for the same game. That is what S4 asked for, and the per-provider governors bound it — but it is a real increase in provider traffic, not a free win. `ITAD:RefreshAfterDays` still governs the offer cache window and the offers/bundles stale display flags; those are different rules and were left alone.

**L12** (process lesson from this session): never serialize `dotnet build` with `flock`. The Roslyn compiler server inherits the lock file descriptor and keeps the lock held after the command exits, so every later build waits forever. Both backend workers deadlocked that way. Use `-p:UseSharedCompilation=false -nodeReuse:false` instead.

**L13** (commit map on `feat/provider-limits-and-freshness`):

| Commit | Holds | Tasks |
| --- | --- | --- |
| `b8b5abd` docs(odd) | this document | — |
| `0b0021b` feat(pricing) | options, governors, Steam clients, freshness settings, gates, notifier default, backend checks | T1, T2, T3, T4, T5 |
| `73cf7aa` feat(web) | badge, panel, fallback constants, AGENTS.md, jobs/notifier docs | T6, T7 |
| `11b0300` chore(compose) | the 108-variable api environment | — |

**Slice boundary, recorded as required**: `0b0021b` is ~800 authored lines, above the ~400-line review slice. It cannot be split without leaving a commit that does not compile: moving the budgets out of `JobBudgetOptions` breaks `ServiceCollectionExtensions` in the same edit that registers the new governors, and that same file also registers `ProviderFreshnessSettings`. A path-based split therefore produces a non-building intermediate. If this is ever published, the delivery shape should be chained review slices over that single commit, not a rewrite of it.

**L6** (state after T1, already implemented by the parent — do not redo it): every provider section now carries `RateLimit` (per minute), `RateLimitPerHour`, `MinDelayMilliseconds` and `FreshnessHours`; ITAD and GgDeals additionally carry `RateLimitBurst`. Defaults preserve today's effective values: `ITAD` 180/10800/burst 25/delay 200, `GgDeals` 90/900/burst 90/delay 200, `Epic` 30/600/delay 1000, `Microsoft` 30/600/delay 1000, `Steam` 60/600/delay 500, all `FreshnessHours` 24. `JobBudgetOptions` now holds only `RetentionDays` and `PurgeBatchSize`, and `ItadRequestGovernor` takes requests per minute instead of per five minutes. `SteamRequestGovernor` exists and is registered as a singleton. `dotnet build Deals.sln` is green. The per-provider `FreshnessHours` values are **not yet read by any gate** — that is T3.
