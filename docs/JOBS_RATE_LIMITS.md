# Jobs outbound budgets

Configuration: `JobBudgets` for retention, plus one section per price provider (`ITAD`, `GgDeals`, `Epic`, `Microsoft`, `Steam`), in `appsettings.json` or environment variables using the standard double-underscore form.

Retention:

| Setting | Default | Unit |
|---|---:|---|
| `JobBudgets__RetentionDays` | `1` | completed-run retention days |
| `JobBudgets__PurgeBatchSize` | `500` | rows per purge batch |

Provider budgets (each one belongs to its provider section, next to that provider's credentials and base URL):

| Setting | Default | Unit |
|---|---:|---|
| `ITAD__RateLimit` | `180` | ITAD HTTP requests / minute |
| `ITAD__RateLimitPerHour` | `10800` | ITAD HTTP requests / hour |
| `ITAD__RateLimitBurst` | `25` | requests admitted back to back |
| `ITAD__MinDelayMilliseconds` | `200` | minimum delay between requests |
| `GgDeals__RateLimit` | `90` | requested Steam IDs / minute |
| `GgDeals__RateLimitPerHour` | `900` | requested Steam IDs / hour |
| `GgDeals__RateLimitBurst` | `90` | records admitted back to back (maximum `100`, matching the client hard limit) |
| `GgDeals__MinDelayMilliseconds` | `200` | minimum delay between requests |
| `Epic__RateLimit` | `30` | Epic HTTP requests / minute |
| `Epic__RateLimitPerHour` | `600` | Epic HTTP requests / hour |
| `Epic__MinDelayMilliseconds` | `1000` | minimum delay between requests |
| `Microsoft__RateLimit` | `30` | Microsoft HTTP requests / minute |
| `Microsoft__RateLimitPerHour` | `600` | Microsoft HTTP requests / hour |
| `Microsoft__MinDelayMilliseconds` | `1000` | minimum delay between requests |
| `Steam__RateLimit` | `60` | Steam HTTP requests / minute |
| `Steam__RateLimitPerHour` | `600` | Steam HTTP requests / hour |
| `Steam__MinDelayMilliseconds` | `500` | minimum delay between requests |

Defaults leave a 10% margin below the verified provider quotas: ITAD 1000 requests/300 seconds (read here per minute: `180`/minute is the same sustained `900` in five minutes), and GG.deals 100 records/minute plus 1000 records/hour. The unit is one HTTP request, except in `GgDeals`, where it is one requested Steam app id — a single call carries up to 100 ids. `GgDeals__RateLimitBurst` may be configured up to the client's hard limit of `100`, and validation keeps it at or below `GgDeals__RateLimit`; `ITAD__RateLimitBurst` must be positive and no larger than `ITAD__RateLimit`. Only those two providers have a burst window. These are local safety budgets, not claims about provider behavior.

Each provider section also carries `FreshnessHours` (`ITAD`, `GgDeals`, `Epic`, `Microsoft`, `Steam`; default `24`, accepted range `1..720`). It is a freshness window, not a rate limit: it decides whether a stored price from that provider still counts as fresh. It is documented with the rest of the configuration in `AGENTS.md`.

`GgDealsClient` emits structured rate-limit telemetry with provider name, requested record count, and the provider's `x-ratelimit-limit`, `x-ratelimit-remaining`, and `x-ratelimit-reset` values. It never logs API keys, request URLs, or response payloads.

The daily purge deletes only finished `job_runs` older than `RetentionDays`, in bounded batches. Rows with status `running` are never deleted. Database migrations are not applied by this unit.

## Bundles are configured separately from prices

Bundle sweeps have their own sections and their own schedules. They are neither a provider rate limit nor a
freshness window, and nothing in the tables above changes when they run:

| Section | Setting | Default | Meaning |
|---|---|---:|---|
| `GlobalBundles` | `Enabled` | `true` | ITAD bundle sweep (`bundles/v1`) |
| `GlobalBundles` | `RefreshHours` | `12` | hours between scheduled sweeps |
| `GgDealsBundles` | `Enabled` | `false` | gg.deals active-bundle sweep (`bundles/active/`) |
| `GgDealsBundles` | `RefreshHours` | `24` | hours between scheduled sweeps |
| `GlobalDeals` | `Enabled` | `false` | ITAD global deals feed (`deals/v2`) |
| `GlobalDeals` | `RefreshHours` | `24` | hours between scheduled sweeps |

Each section also carries its own page, jitter and startup switches (`PageSize`/`MaxPages`, `JitterMinutes`,
`StartupDelaySeconds`, `MinHoursBetweenRuns`, plus `CursorValidityMinutes` in `GgDealsBundles` and
`MinDiscountPercent` in `GlobalDeals`).

Consequences worth knowing, because wiring a bundle into the price limits looks reasonable and is not:

- A bundle pass only spends the ITAD/gg.deals calls it makes under those two governors. It never touches the
  `Epic`, `Microsoft` or `Steam` budgets, and its `RefreshHours` is a schedule, not a quota: raising
  `ITAD__RateLimit` does not make a sweep more frequent, and lowering it does not change the schedule.
- A bundle pass never writes into `game_offers`. Bundle rows live in `external_bundles` and
  `external_bundle_games`, so they never enter the per-provider freshness gate (`*__FreshnessHours`), the
  wishlist badges or any savings math.
- The 72-hour bundle-expiry alert window (`BundleAlertPolicy`, `docs/2026-10-22_BUNDLE_ALERTS.md`) is a
  separate rule. It is not the price freshness window, which is now 24 hours.

## Manual runs (admin Jobs page)

`POST /api/jobs/{job}/run` is the only way to start a job by hand. It is `AdminWithId`, limited to the seven
jobs in the catalog, and rate limited by its own policy:

| Policy | Default | Partition | Rationale |
|---|---:|---|---|
| `jobs-dispatch` | 6 requests / minute | administrator id | every accepted request spends a provider budget; the duplicate guard is the queue, not this limit |

The request only records a `job_runs` row with `trigger = manual` and hands the run to a hosted consumer; it
answers `202` with the `jobRunId` instead of waiting for the work. The consumer executes one manual run at a
time per process, under the **same PostgreSQL session advisory lock as the scheduled cycle**: wishlist
`7_831_442_091`, ntfy `7_831_442_092`, ITAD bundles `7_831_442_093`, gg.deals bundles `7_831_442_094`, ITAD
deals `7_831_442_095`, FX `7_831_442_096` and purge `7_831_442_097`. FX and purge had no lock before this
unit; they have one now because a manual trigger made an overlap possible.

Consequences worth knowing:

- Manual rows use `trigger = manual`, which `JobRunLog.RanWithinAsync` excludes from the start-up gate, so a
  manual run never delays or cancels the next scheduled one.
- A `running` row older than six hours is treated as an abandoned process: it is reported as
  `stale` in the catalog and no longer blocks a new request. Until the `abandoned` status is persisted, this
  window is where the distinction lives.
- `ntfy.alerts` and `jobs.purge` are now recorded like the other five jobs, so the history is the whole host
  and not only the provider sweeps. The ntfy polling cycle (default 15 minutes) writes one row per cycle;
  raise `JobBudgets__RetentionDays` only if that history is needed for longer than a day.
- `details` is sanitised on read (`JobDetailsSanitizer`): a credential-named property never renders its
  value, `key=…`/`password=…`/bearer fragments and URL userinfo are redacted, and a string value is
  truncated to 2000 characters. The shape of the JSON is preserved.

Bounded options, per job (unknown keys are rejected, not ignored):

| Job | Option | Default | Meaning |
|---|---|---:|---|
| `wishlist.sync` | `includePriceRefresh` | `false` | also run the per-game price pass (tens of minutes) |
| `ntfy.alerts` | `produce` | `true` | fill the outbox from persisted snapshots |
| `ntfy.alerts` | `dispatch` | `true` | send due outbox rows (already-sent alerts are deduplicated) |
| `jobs.purge` | `dryRun` | `false` | count what would be deleted, delete nothing |

The purge is the only destructive job: it refuses to run without `confirm: true` unless `dryRun` is set, and
the page asks for an explicit acknowledgement first. The three sweeps and the FX refresh take no options —
their page caps and budgets are configuration, and offering them as request overrides would be an arbitrary
configuration change, not a bounded option.
