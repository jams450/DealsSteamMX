# AGENTS.md

Operational map for this repo. Read this before changing code.

## What this is
Reusable full-stack template. Backend: .NET 10 API (`Deals.API`, `Deals.BusinessLogic`, `Deals.Models`). Frontend: Next.js 15 App Router app that acts as a BFF (`Deals.Web`). Database: PostgreSQL via Npgsql EF Core. The expense domain was deleted on purpose; the admin **Users** feature is the reference vertical slice (backend, BFF, and UI).

## Current phase
The current phase is the **price comparator**: direct Steam price + ITAD official/authorized offers + gg.deals retail/keyshops aggregate + FX conversion to MXN (`docs/PLAN_BASE_MVP.md`, `docs/PLAN_ITAD.md`, `docs/PLAN_GGDEALS.md`). Multi-store direct pricing (Epic and Microsoft/Xbox; no IGDB, ITAD demoted to identity resolver + fallback and always `pricing_type='fx_estimate'`) lives in `docs/PLAN_MULTISTORE.md`: Fases 0, 1 and 2 are implemented, including `IStorePriceProvider`/`EpicStoreClient`, `MicrosoftStoreClient`, the `itad.link` redirect resolver, `steam_games.epic_refreshed_at` and `POST /api/library/prices/sync` (the bounded pass that prices the Xbox library rows Steam cannot price, one provider call per game). Fase 1's two migrations (`2026-10-02_game_offers_canonical_anchor.sql`, `2026-10-03_epic_store_offers.sql`) **are applied on the server** and `SQL/checks/game_offers_anchor.sql` returns 0 rows; Fase 1 is verified in production (the game detail shows the Epic row at native MXN 161.99, not an FX estimate). Committed in `865ec95`. Fase 2's migration (`2026-10-04_game_offers_steam_less.sql`, plus `2026-10-05_steam_games_microsoft_refreshed_at.sql`) is **not** applied yet: the first makes `game_offers.steam_game_id` nullable so an offer can hang off `game_id` alone, the second adds the Microsoft refresh gate. Microsoft has **three identity paths** (`docs/PLAN_MULTISTORE.md` §4.2): the PackageFamilyName of an Xbox library row (`products/lookup`), a StoreId taken from the Microsoft deal link ITAD returns (`products/{StoreId}`) — the second is what prices a game the user does not own on Xbox, and it is written during the game detail refresh exactly like Epic's — and, since ITAD lists no Microsoft shop for every game it knows, the store's own search as a last resort (`FindOfferByTitleAsync`, allowed only when the ITAD phase answered and is not degraded). Epic has the same three: a stored slug, the slug read out of ITAD's Epic link, and the same title search. Two measured traps live in that title path: `steam_games.name` is stored **localized** (`cc=mx&l=spanish`), so Epic's search does not know `Caballeros Floppy` while Microsoft's catalog does; and Epic does not put the readable slug in `urlSlug` for every game (`Floppy Knights` returns a hash there and `floppy-knights-6a735a` only in `offerMappings[].pageSlug`), so a slug match has to check all four slug-bearing fields. Both are `StoreTitleMatcher`/`EpicStoreClient` doc comments with the measured case attached. `IStorePriceProvider` stays mapped to Epic only — a second unkeyed registration would make the last one win for every consumer, so both the Xbox library pass and `SteamGameService`'s Microsoft phase take `MicrosoftStoreClient` by type. Epic's GraphQL endpoint answers **403 without a User-Agent** (`Epic:UserAgent`) — necessary but not sufficient: that endpoint's Cloudflare WAF also classifies clients by TLS fingerprint, and OpenSSL 3.0.x used to get a challenge while ≥3.3 passed — that is why the runtime stage of `Dockerfile.api` is `aspnet:10.0-azurelinux3.0`. Re-measured on .NET 10 (2026-12): the default `aspnet:10.0` is now Ubuntu 24.04 (OpenSSL 3.0.13) and answers 200 too, so the correlation no longer holds; the image stays by measurement, not by elimination. Do **not** measure this from the host with `curl` (`docs/PLAN_MULTISTORE.md` §2.1); measure inside the runtime image. Microsoft needs no such workaround: its catalog answers the server, the container and any client. External bundles have their own V1 **display-only** implementation on the same game detail (`docs/PLAN_BUNDLES.md`): ITAD `games/overview/v2` discovery + `external_bundles`/`external_bundle_games`. Bundles never enter `game_offers` or any savings math, and the summary's bundle card (`pickPricedBundleTier`) only reports the bundle's own price. The game detail's "best comparable price" section paints **one card per provider that has comparable offers**, showing **that provider's** cheapest price — never Steam's — with the **lowest price of all cards in green** (an `fx_estimate` competes for it), labelled `Más barato que Steam` when it beats Steam's direct price and `El más barato de las tiendas` when it does not; the `≈` on the price and the row's classification badge already say where the figure comes from, and Steam's own price is the page headline and the referee, not a card. That rule exists because the same mislabelled card happened twice by two different doors: first a group with **no** offers inheriting Steam's price, then a group where **Steam won the comparison**, both painting a store's name over Steam's price and link. Price and its label must always come from the same source. A third, milder version: while green meant "beats Steam", a page where Steam was cheaper (the common case — ITAD quotes USD and Steam's Mexican regional price is usually lower) showed no green card at all and read as broken. A fourth: restricting green to **regional** prices so a conversion would not outrank a store price put the green on Epic at 71.99 MXN while gg.deals showed 16.56 and ITAD 20.69 for Floppy Knights (1057800) — both estimates, both lower. Green over a card that is more expensive than another on the same screen reads as broken arithmetic. Savings calculation is still not implemented, and no live MX fixture has certified the parser yet — treat the ITAD bundle contract as pending runtime validation. The Playnite library is implemented with per-game favorites (`user_game_favorites`), cover art filled into `games.image_url` by a provider chain (`POST /api/library/covers/sync`: Steam by known appid, Steam by title, IGDB, then SteamGridDB, ordered by the game's stores, bounded pass, URL only; `PUT /api/games/{gameId}/cover` for a manual pick from a Steam appid, an IGDB id or a SteamGridDB id, with the read-only candidate search at `GET /api/library/covers/steamgriddb/search` — never identity or prices) and multiple reviews per `(game, platform)` carrying a mandatory `status` (`finished | completed | dropped`; "por jugar" is the absence of a review). Future plans live in `docs/`: canonical games (`PLAN_CATALOG.md`), Playnite library/reviews (`PLAN_LIBRARY.md`), wishlist (`PLAN_WISHLIST.md`), wishlist package totals (`PLAN_WISHLIST_PAQUETE.md`, implemented), and the verified export procedure (`PLAYNITE_EXPORT.md`). `docs/dealext-library.json` is a personal import fixture and must remain ignored.

## Reality check
- `Deals.sln` contains only the 3 backend projects. `Deals.Web` is a separate pnpm project, not in the solution.
- No EF migrations workflow. `SQL/schema.sql` is the schema source of truth, `SQL/migrations/` holds dated manual migrations.
- `SQL/checks/*.sql` holds read-only invariants (every query must return 0 rows). Run them after any change that creates or reassigns canonical identity (library import, game merge).
- No test projects exist in this repo.
- Everything targets `net10.0` (LTS). .NET 9 was STS and went out of support on 2026-05-12; do not go back.
- The old expense/Gastos naming is gone. Do not reintroduce it.

## Entrypoints
- API composition root: `Deals.API/Program.cs`, fluent setup in `Deals.API/Extensions/*.cs`.
- Controllers: `Deals.API/Controllers/` (`AuthController`, `MeController`, `UsersController`).
- Business services: `Deals.BusinessLogic/Services/` (`Repository`, `UserService`, `PasswordService`).
- Entities: `Deals.Models/Entities/` (base audit fields in `Deals.Models/Models/BaseModel.cs`).
- DbContext and mappings: `Deals.BusinessLogic/Context/AppDbContext.cs`.
- Schema: `SQL/schema.sql`; auth migration: `SQL/migrations/2026-05-07_auth_refresh_sessions_and_lockout.sql`.
- Frontend session/BFF/security: `Deals.Web/lib/auth/*`, `Deals.Web/lib/bff/*`, `Deals.Web/lib/security/*`, `Deals.Web/middleware.ts`.
- Reference slice: `Deals.Web/app/users/*`, `Deals.Web/app/api/bff/users/*`, `Deals.Web/lib/contracts/users-admin.ts`.
- UI contract: `Deals.Web/DESIGN.md`, `Deals.Web/THEME_COLORS.md`.

## Stack
- .NET 10: `Deals.API` (Web SDK), `Deals.BusinessLogic`, `Deals.Models`. Npgsql EF Core 10, Mapster 7.4, JwtBearer 10.
- Next.js 15.5 App Router, React 19, TypeScript, Tailwind v4 (CSS-first, no `tailwind.config.*`), `jose`, `@tanstack/react-table`.
- PostgreSQL.

## Verify commands
Backend:
```bash
dotnet build Deals.sln
dotnet run --project Deals.API/Deals.API.csproj   # dev URLs: http://localhost:5181 , https://localhost:7052
```
Frontend (`node` and `pnpm` exist here; `npm`/`npx` do NOT):
```bash
cd Deals.Web
pnpm install --no-frozen-lockfile
pnpm build
pnpm dev   # http://localhost:3000
node .next/standalone/server.js   # la build de producción como la corre la imagen (pnpm start avisa: output standalone)
```
Both from the repo root (reads `.env`):
```bash
pnpm dev
```
`Deals.Web/Dockerfile` mirrors the local toolchain: `node:24-alpine` with pnpm pinned to the same version this machine uses (`pnpm@11.26.0`), installed globally with `npm i -g` (npm exists inside the image even though it is not on this machine). It uses `pnpm install --frozen-lockfile`, so a lockfile out of sync fails the build instead of resolving new versions. The runtime stage has no pnpm and no `node_modules`: `next.config.ts` sets `output: "standalone"` and the container runs `node server.js` as the unprivileged `node` user. `Deals.Web/.dockerignore` keeps the host's `node_modules`, `.next` and `.env` out of the context.

## Auth and security model
Backend:
- Access token from `JwtOptions` (`Jwt` section, `ExpirationHours` default 2). Claims: `sub` and `NameIdentifier`, `Name`, `sessionVersion`, `sid`, `jti`, plus `Role=Admin` when the user is admin.
- `AuthenticationExtensions` validates the token, then hits the DB on every request: user must be active, not locked, `SessionVersion` must match the token, and `sid` must be a live unexpired, non-revoked session. `ClockSkew` is zero.
- `AuthService` does refresh-token rotation: SHA-256 hashed tokens in `user_sessions`, atomic revoke-and-replace with `ReplacedBySessionId`, TTL from `Auth:RefreshDays`. Login lockout: `Auth:MaxFailedAttempts` then `Auth:LockMinutes`.
- `PasswordService` hashes with PBKDF2-SHA256, 120k iterations, format `pbkdf2$v1$iterations$salt$hash`.
- Policies in `AuthorizationExtensions`: `UserWithId` (authenticated + valid id claim), `AdminWithId` (+ `Role=Admin`).
- `UsersController` uses `AdminWithId`. `MeController` uses `UserWithId` and reads claims itself, throwing `UnauthorizedAccessException` when the id is missing. `CurrentUserService` (`ICurrentUserService`) exposes nullable `GetUserId()`; `GetRequiredUserId()` throws `InvalidOperationException`.
- `ExceptionHandler` maps `ArgumentException` to 400, `UnauthorizedAccessException` to 401, everything else to 500 (ProblemDetails, Spanish titles).
- Public endpoints: `POST /api/auth/login` and `/refresh`; `POST /api/auth/logout` requires `UserWithId`. Login and refresh have **separate** budgets (`auth-login`, `auth-refresh`): fixed window 10/min per partition key (`RateLimitingExtensions`). A single shared bucket let a login flood consume the refresh budget and log every user out. The partition key is the immediate peer address, so every request arriving through the BFF shares one bucket until the proxy chain is declared (`Proxy__TrustForwardedHeaders` + `Proxy__KnownProxies`, which accepts a comma string or a list); trusting that chain without naming it is a startup failure, because `X-Forwarded-For` would then let any caller pick its own partition. User creation is admin-only through `POST /api/users`.
- Gotcha: login's `username` field is matched against the stored **email**.

Frontend BFF (the template's main value):
- Session cookie is httpOnly and encrypted with `jose` (`dir`/`A256GCM`), name `__Host-app_session` in prod, `app_session_dev` in dev. It stores access token, refresh token, expiries and user. `SESSION_SECRET` must be at least 32 chars. See `lib/auth/session.ts`.
- BFF handlers call the API with `Bearer`; on 401 they refresh via `POST /api/auth/refresh` and rotate the cookie. See `lib/auth/api-session.ts` and `lib/bff/proxy.ts`.
- Double-submit CSRF: non-httpOnly cookie + `x-csrf-token` header, enforced in `middleware.ts` for mutating `/api/bff/*` and `/api/auth/logout` when `CSRF_ENFORCE` is on (defaults to production). Origin allowlist from `CSRF_TRUSTED_ORIGINS`. See `lib/security/csrf.ts`.
- Typed errors `{ code, message, traceId }` with codes `UNAUTHORIZED | SESSION_EXPIRED | FORBIDDEN | BAD_REQUEST | UPSTREAM_ERROR | CSRF_REJECTED`. Trace id comes from `x-request-id`/`x-correlation-id`, else a UUID. See `lib/bff/http.ts`. Request logs use `[bff.request]` via `lib/bff/observability.ts`.
- Route handlers live under `app/api/auth/{login,refresh,logout,session}` and `app/api/bff/users/*`.
- Client helpers: `csrfFetch` adds the CSRF header; `parseApiError` redirects to `/login?reason=session_expired` on 401. See `lib/security/csrf-client.ts`, `lib/bff/client-session.ts`.

## How to add a vertical slice
Concrete example: the Users feature. Follow the same shape.

1. Entity: `Deals.Models/Entities/<Entity>.cs`, `[Table("<snake_case>")]`, inherit `BaseModel` (Created/Updated/CreatedBy/UpdatedBy are audited in `AppDbContext.SaveChanges`). Map every column with `[Column]`.
2. DbContext: add `DbSet` and `OnModelCreating` mapping in `Deals.BusinessLogic/Context/AppDbContext.cs`. Add DDL to `SQL/schema.sql` (source of truth); for existing DBs add a dated `SQL/migrations/*.sql`.
3. Repository: no per-entity repository. Use the generic `IRepository` methods (`Get<T>`, `GetTrack<T>`, `GetByIdAsync`, `Save`, `SaveUpdate`, `RemoveAsync`, `ExecuteInTransactionAsync`, ...) in `Deals.BusinessLogic/Services/Repository.cs`. Only extend `IRepository` for a genuinely new generic operation.
4. Service: interface in `Deals.BusinessLogic/Interfaces/I<Feature>Service.cs`, implementation in `Deals.BusinessLogic/Services/<Feature>Service.cs`. Inject `IRepository` (and `IPasswordService` for auth). Put validation here and throw `ArgumentException`.
5. DI: register scoped in `Deals.API/Extensions/ServiceCollectionExtensions.cs`.
6. Controller: `Deals.API/Controllers/<Feature>Controller.cs` with `[ApiController]`, `[Route("api/[controller]")]`, `[Authorize(Policy = "UserWithId")]` (use `AdminWithId` for admin-only, as `UsersController` does). Map with `.Adapt<T>()`.
7. DTOs: `Deals.API/Models/<Feature>/*.cs` (request and response types with validation attributes). Business-only DTOs go in `Deals.BusinessLogic/Models/<Feature>/`.
8. Frontend:
   - Contract plus normalize/validate helpers: `Deals.Web/lib/contracts/<feature>.ts`.
   - BFF route: `Deals.Web/app/api/bff/<feature>/route.ts` (add `[id]/route.ts` as needed). Use `getServerSession()`, `fetchApiWithAutoRefresh`, `attachSessionCookie`, and `forbidden()` for admin-only.
   - Client API: `Deals.Web/app/<feature>/_lib/<feature>-api.ts` using `csrfFetch` + `parseApiError`.
   - Page: `Deals.Web/app/<feature>/page.tsx` (server component: `getServerSession` or `requireAdminSession`) plus client components beside it.
9. Wire navigation: add the route to `Deals.Web/components/navigation/nav-config.ts`. Route protection is opt-out: the global `config.matcher` in `Deals.Web/middleware.ts` already covers every app route, and `middleware.ts` calls `isPublicRoute` (`lib/security/route-policy.ts`) — a route is public only if it is listed there. There is no `privateRoutes` list to update.
10. Verify: `dotnet build Deals.sln` and `pnpm build` in `Deals.Web`.

## Rename the template for a new project
Technical project names are `Deals.*`; visible product branding is `Deals Steam MX`. Do not add price-provider routes or integrations until their contracts are defined.

## Diagnóstico de un proveedor externo

Cuatro reglas, cada una pagada con una ronda de depuración en producción (`docs/PLAN_MULTISTORE.md` §8).

1. **Antes de proponer un rebuild, agota lo que la BD puede probar.** Cada fase directa sella su propio
   timestamp (`epic_refreshed_at`, `microsoft_refreshed_at`) y el pase de biblioteca usa
   `game_offers.observed_at`. Un timestamp **nuevo** con **0 filas** de esa tienda no significa "el binario
   es viejo": significa "la fase corrió y no encontró identidad". Son dos causas distintas con el mismo
   síntoma, y una consulta las separa. Pedir esa consulta es el primer paso, no el último.
2. **Verifica toda constante contra su fuente antes de escribirla, y deja el comando al lado.** Los ids de
   proveedor se copian de un sitio donde están en fila, y un id equivocado **no falla**: el proveedor
   simplemente no aparece en el payload, el enlace nunca se lee, y la fase reporta "no lo vende" con el
   mismo aspecto que un juego que de verdad no está. Si el valor se puede comprobar con una llamada de
   lectura, se comprueba (p. ej. los shop ids de ITAD: `service/shops/v1?country=MX`).
3. **Cuando la causa sea un dato equivocado tuyo, escribe la corrección donde el siguiente la lea.** En el
   comentario de la constante o en la tabla de riesgos del plan, con el síntoma exacto y el comando que lo
   comprueba. Un "ya quedó" no evita la cuarta ronda.
4. **Toda sonda necesita un control positivo: el mismo comando sobre un caso que se sabe que funciona, y
   el resultado esperado escrito al lado.** Una sonda mal escrita no falla: devuelve el vacío con el que se
   confunde un "no existe". Tres formas de escribirla mal se cobraron una ronda cada una, y las tres
   devolvían un resultado plausible: el **título localizado** (`steam_games.name` está en español, así que
   buscar en la tienda con él no encuentra nada), la **clave del proveedor** sin su forma correcta (ITAD
   quiere `app/<appid>` para Steam, no el id pelado: contesta `null` sobre un juego que sí tiene) y el
   **identificador equivocado** (`StorePageMapping.productId` no es el offer id de `catalogOffer`: 404 sobre
   un juego existente). Con el control, las tres se leen como "la sonda está mal" en el primer intento, no
   en el tercero. Ejemplos con su salida esperada en §10 del plan.

Corolario para lo medible: una verificación que corre en el cliente equivocado no es una verificación
(§2.1 del plan: `curl` desde el host no dice lo que hará el contenedor).

## Config
Backend (env vars or `appsettings.json`):
```
Jwt__Key                       # >= 32 UTF-8 bytes and not a placeholder; short or placeholder values throw at startup
Jwt__Issuer                    # default Deals
Jwt__Audience                  # default DealExtUsers
Jwt__ExpirationHours           # optional, default 2
Auth__MaxFailedAttempts        # default 5
Auth__LockMinutes              # default 15
Auth__RefreshDays              # default 30
ConnectionStrings__DefaultConnection
Database__CommandTimeoutSeconds  # optional, default 60; 0 means no timeout (the old behaviour)
Cors__AllowedOrigins           # array or comma string; fallback http://localhost:3000
Proxy__TrustForwardedHeaders   # optional, default false: trust X-Forwarded-* only from a declared chain
Proxy__KnownProxies            # comma string of exact proxy IPs; required when TrustForwardedHeaders is true
ITAD__RateLimit                # HTTP requests/minute; default 180
ITAD__RateLimitPerHour         # default 10800 (same sustained rate as RateLimit)
ITAD__RateLimitBurst           # default 25; positive and never larger than RateLimit
ITAD__MinDelayMilliseconds     # default 200
ITAD__FreshnessHours           # default 24; accepted 1..720, anything else throws at startup
GgDeals__RateLimit             # requested Steam app ids/minute — the unit is an app id, not an HTTP request; default 90
GgDeals__RateLimitPerHour      # default 900
GgDeals__RateLimitBurst        # default 90; never larger than RateLimit nor than the client's 100-id call
GgDeals__MinDelayMilliseconds  # default 200
GgDeals__FreshnessHours        # default 24; accepted 1..720
Epic__RateLimit                # default 30
Epic__RateLimitPerHour         # default 600
Epic__MinDelayMilliseconds     # default 1000
Epic__FreshnessHours           # default 24; accepted 1..720
Microsoft__RateLimit           # default 30
Microsoft__RateLimitPerHour    # default 600
Microsoft__MinDelayMilliseconds # default 1000
Microsoft__FreshnessHours      # default 24; accepted 1..720
Steam__RateLimit               # default 60
Steam__RateLimitPerHour        # default 600
Steam__MinDelayMilliseconds    # default 500
Steam__FreshnessHours          # default 24; accepted 1..720
JobBudgets__RetentionDays      # default 1; completed-run retention days
JobBudgets__PurgeBatchSize     # default 500; rows per purge batch
GlobalBundles__Enabled         # default true; ITAD bundle sweep (bundles/v1)
GlobalBundles__RefreshHours    # default 12; hours between scheduled sweeps
GgDealsBundles__Enabled        # default false; gg.deals active-bundle sweep (bundles/active/)
GgDealsBundles__RefreshHours   # default 24
GlobalDeals__Enabled           # default false; ITAD global deals feed (deals/v2)
GlobalDeals__RefreshHours      # default 24
```
Each provider carries its own budget in its own section (`ITAD`, `GgDeals`, `Epic`, `Microsoft`, `Steam`), so a provider's pace, credentials and base URL are read from one place and cannot disagree: `ITAD__RateLimit` belongs next to `ITAD__ApiKey`. These are **local safety policies, not verified external quotas** — the pace this deployment chooses to keep, not a limit the provider publishes or promises. The unit of `RateLimit` and `RateLimitPerHour` is one HTTP request per minute/hour, except in `GgDeals` where it is one requested Steam app id (one call carries up to 100 ids). `FreshnessHours` is the per-provider window in hours (default 24, accepted 1..720, refused at startup outside that range): it is how long a stored price from that provider still counts as fresh. `JobBudgets` now holds only `RetentionDays` and `PurgeBatchSize`; the old `JobBudgets__Itad__*` and `JobBudgets__GgDeals__*` keys are no longer read. The notifier's `Ntfy__MaxSnapshotAgeHours` is a different knob with the same 24 h default: it decides which snapshots may become alerts, and changing one window never changes the other.

Bundles are configured separately from prices. `GlobalBundles` (`Enabled`, `RefreshHours`), `GgDealsBundles` (`Enabled`, `RefreshHours`) and `GlobalDeals` (`Enabled`, `RefreshHours`) each keep their own section and their own schedule, next to their own page, jitter and startup switches (`PageSize`/`MaxPages`, `JitterMinutes`, `StartupDelaySeconds`, `MinHoursBetweenRuns`, plus `CursorValidityMinutes` in `GgDealsBundles` and `MinDiscountPercent` in `GlobalDeals`). `RefreshHours` is a schedule, not a provider rate limit and not a freshness window: changing `ITAD__RateLimit` or `ITAD__FreshnessHours` does not move a bundle sweep, and changing a bundle section does not change how a price is paced or how long it counts as fresh. A bundle pass only spends the ITAD/gg.deals calls it makes under those two governors — it never touches the Epic, Microsoft or Steam budgets — and it never writes into `game_offers`, so bundle data enters neither the per-provider freshness gate nor any savings math. The bundle-expiry alert window of 72 hours (`BundleAlertPolicy`, `docs/2026-10-22_BUNDLE_ALERTS.md`) is a separate rule and is not the price freshness window, which is now 24 hours.
Frontend:
```
API_BASE_URL                   # default http://localhost:5181
SESSION_SECRET                 # >= 32 chars and not a placeholder
CSRF_ENFORCE                   # true|false; default is production-only
CSRF_TRUSTED_ORIGINS           # comma-separated origins
```
Copies: `.env.example` (root) and `Deals.Web/.env.example`. Never commit real secrets. The checkout's `appsettings.json` only holds `SET_*` placeholders; `.env` and `Deals.API/appsettings.json` are listed in `.gitignore`.

## Docker
- `docker compose up -d --build`.
- `frontend` builds `Deals.Web` (`node:24-alpine`, `pnpm install --frozen-lockfile`), container `dealext-frontend`, host port 3010 -> container 3000.
- `api` builds `Dockerfile.api` (.NET 10), container `dealext-api`, host port 5010 -> container 8080.
- `api` joins `dealext-network` plus the external network `server-data`. Postgres is expected to already exist outside this compose file, so create the network first if needed:
```bash
docker network create server-data
```
- `docker compose up` is therefore not standalone. It needs a reachable Postgres matching `ConnectionStrings__DefaultConnection`.

## Gotchas
- No EF migrations tooling. Apply `SQL/schema.sql` (or the dated migration) by hand.
- No test projects. Minimum verification is a build plus a live smoke of bootstrap-admin/login.
- Keep the solution on .NET 10 (LTS). .NET 9 is out of support.
- New registrations are created with `Active=true, Admin=false`. Set `admin=true` in the DB (or via a seeded admin) before `/users` is reachable.
- There is no `privateRoutes` list. A new page is protected by default: the global `config.matcher` in `Deals.Web/middleware.ts` covers every app route and `isPublicRoute` (`Deals.Web/lib/security/route-policy.ts`) is the only public allow-list. Add a page to that file only when it must be public.
- The `ExceptionHandler` titles are Spanish; that is existing behavior, not a bug.
- The CSRF cookie is JS-readable by design (double-submit). The session cookie stays httpOnly.
- CORS only matters for direct browser-to-API calls. The normal path is server-side BFF proxying.
