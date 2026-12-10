using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Deals.BusinessLogic.Interfaces;
using Deals.BusinessLogic.Models.Bundles;
using Deals.BusinessLogic.Models.Catalog;
using Deals.BusinessLogic.Models.Diagnostics;
using Deals.BusinessLogic.Models.Discovery;
using Deals.BusinessLogic.Models.GgDeals;
using Deals.BusinessLogic.Models.Itad;
using Deals.BusinessLogic.Models.Steam;
using Deals.BusinessLogic.Models.Stores;
using Deals.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Deals.BusinessLogic.Services;

/// <summary>
/// Offer cache window. Optional in the constructor: if the host does not register it, the
/// default (7 days) applies, so the service never fails to resolve.
/// </summary>
public sealed record SteamOffersSettings(int RefreshAfterDays);

public sealed class SteamGameService(
    IRepository repository,
    ISteamStoreClient steamClient,
    IItadClient itadClient,
    IGgDealsClient ggDealsClient,
    IStorePriceProvider storePriceProvider,
    // Concrete, not the interface: IStorePriceProvider is Epic's, and the Microsoft phase is the only
    // consumer of this store (see the note in ServiceCollectionExtensions).
    MicrosoftStoreClient microsoftStoreClient,
    IFxRateService fxRateService,
    IGameIdentityResolver identityResolver,
    ILogger<SteamGameService> logger,
    SteamOffersSettings? offersSettings = null,
    // Scoped, and optional on purpose: the collector is an observer (spec S2/S3). When the host does not
    // register it — or a check builds the service by hand — every phase still runs exactly as before and no
    // diagnosis is produced. It is never static, so two runs (or a request and a run) can never share events.
    ISyncDiagnosticsCollector? diagnostics = null,
    // The configured freshness window of each provider phase (spec S2/S4). Optional for the same reason as the
    // two settings above: a hand-built service (checks) keeps working with the documented default, and the host
    // registers the real per-provider values. The manual batch never reads it — it gates every phase with the
    // window the requester chose.
    ProviderFreshnessSettings? freshness = null) : ISteamGameService
{
    private const string Region = "mx";
    private const string GameType = "game";
    private const string ItadSource = "itad";
    private const string GgDealsSource = "ggdeals";
    private const string EpicSource = EpicStoreClient.StoreSource;
    private const string MicrosoftSource = MicrosoftStoreClient.StoreSource;

    /// <summary>
    /// The store sells one base offer per game, so a fixed key is the whole offer key: a changed Epic
    /// catalog id updates the row instead of leaving a second one behind. The key is scoped by source, so
    /// every direct store shares it.
    /// </summary>
    private const string StoreOfferKey = "store";

    /// <summary>
    /// ITAD shop ids, as published by the shop list (<c>service/shops/v1</c>) — not configuration, because
    /// the only use is reading one shop's deal link out of an already-fetched prices payload. The ids sit
    /// next to each other and a wrong one fails **silently**: the shop is simply absent from the payload, the
    /// link is never read, and the phase reports a no-match that looks like the store not selling the game.
    /// Verified against the source, not from memory:
    ///
    /// <code>
    /// curl -s "https://api.isthereanydeal.com/service/shops/v1?country=MX"
    ///   16 Epic Game Store | 36 GreenManGaming | 48 Microsoft Store | 61 Steam | 62 Ubisoft Store
    /// </code>
    ///
    /// Re-run that before changing either id. 48 is Microsoft and 62 is Ubisoft: the second was miscopied
    /// here from the first, and the symptom was a Microsoft phase that ran, stamped its timestamp and wrote
    /// no price (see PLAN_MULTISTORE.md §8).
    /// </summary>
    private const string ItadEpicShopId = "16";

    /// <summary>ITAD shop id of the Microsoft Store; see the mapping above.</summary>
    private const string ItadMicrosoftShopId = "48";
    private const string GgDealsRetailOfferKey = "retail";
    private const string GgDealsKeyshopOfferKey = "keyshop";
    private const string GgDealsRetailShopName = "GG.deals";
    private const string GgDealsKeyshopShopName = "GG.deals keyshops";
    private const string OfficialClassification = "official";
    private const string AuthorizedClassification = "authorized";
    private const string KeyshopClassification = "keyshop";
    private const string RegionalPricing = "regional";
    private const string FxEstimatePricing = "fx_estimate";
    private const string UnconvertedPricing = "unconverted";
    private const string MxnCurrency = "MXN";
    private const string FxBaseCurrency = "USD";
    private const string FxQuoteCurrency = "MXN";
    private const string FxSourceFallback = "Banxico";

    // Honest tier comparison. status/reason are machine codes; the UI renders the Spanish copy.
    private const string ComparableStatus = "ok";
    private const string NoSavingStatus = "no_saving";
    private const string NoTierPriceReason = "no_tier_price";
    private const string AddonReason = "addon";
    private const string IncompleteItemsReason = "items_incomplete";
    private const string UnpricedItemReason = "item_unpriced";
    private const string NotComparableReason = "not_comparable";
    private const string CurrencyMismatchReason = "currency_mismatch";
    private const string StaleSnapshotReason = "stale_snapshot";

    // Items that take part in the tier comparison: only a plain game has a comparable standalone price.
    private const string ComparableItemType = "game";

    // Phase names of the sync diagnosis (spec S3). They are the same strings the pipeline already logs with
    // [steam.refresh.phase], so the log line and the job record name one phase the same way.
    private const string SteamPhaseName = "steam";
    private const string ItadPhaseName = "itad";
    private const string ItadIdentityPhaseName = "itad-identity";
    private const string ItadBundlesPhaseName = "itad-bundles";
    private const string GgDealsPhaseName = "ggdeals";
    private const string EpicPhaseName = "epic";
    private const string MicrosoftPhaseName = "microsoft";

    private const int DefaultRefreshAfterDays = 7;
    private const int MinRefreshAfterDays = 1;
    private const int MaxRefreshAfterDays = 90;
    private const int MinSuggestionLength = 2;
    private const int MaxSuggestionLength = 100;
    private const int SuggestionLimit = 10;
    private const int DiscoverDefaultPageSize = 12;
    private const int DiscoverMaxPageSize = 24;

    // Bundle display bounds, mirroring the frontend contract: the persisted tier list is capped so a
    // provider payload cannot inflate the row or the response. The client parses further than this only
    // to attribute the bundle to the queried game.
    private const int MaxBundleTiers = 20;
    private const int MaxBundleTierGames = 50;

    /// <summary>
    /// Options for the sanitized tier payload stored in <c>external_bundles.tiers_json</c>. Web defaults
    /// give camelCase names, so the persisted JSON uses the same field names as the API response.
    /// </summary>
    private static readonly JsonSerializerOptions BundleTierJsonOptions = new(JsonSerializerDefaults.Web);

    // Steam snapshot cache window: a GET reuses the persisted row while its ObservedAt is younger than
    // this, and only a stale/absent row or a POST /refresh reaches the Steam store.
    private static readonly TimeSpan SteamRefreshAfter = TimeSpan.FromHours(1);

    // Per-app gates serialize the same-app DB+HTTP flow. Leases remove idle gates safely, preventing an
    // unbounded dictionary while retaining mutual exclusion for every request holding or waiting on a gate.
    private static readonly ConcurrentDictionary<int, AppGate> AppGates = new();

    /// <summary>
    /// Outcome of an outbound provider phase. <see cref="Failed"/> keeps the persisted snapshot and its
    /// timestamps; only an authoritative answer may purge rows or advance the refresh window.
    /// </summary>
    private enum ProviderRefreshOutcome
    {
        Refreshed,
        NoMatch,
        Failed
    }

    /// <summary>
    /// A finished ITAD phase (lookup + prices + the DB-only FX read), captured while no transaction is
    /// open. <see cref="ApplyItadRefresh"/> is the separate, DB-only step that writes it.
    /// </summary>
    private sealed record ItadRefreshResult(
        ProviderRefreshOutcome Outcome,
        string? ItadGameId,
        IReadOnlyList<ItadDeal> Deals,
        ItadAmount? HistoryLowAll,
        FxRate? Rate)
    {
        public static ItadRefreshResult NoMatch() =>
            new(ProviderRefreshOutcome.NoMatch, null, [], null, null);

        public static ItadRefreshResult Succeeded(string itadGameId, IReadOnlyList<ItadDeal> deals, ItadAmount? historyLowAll, FxRate? rate) =>
            new(ProviderRefreshOutcome.Refreshed, itadGameId, deals, historyLowAll, rate);

        public static ItadRefreshResult Failed(string? itadGameId) =>
            new(ProviderRefreshOutcome.Failed, itadGameId, [], null, null);
    }

    /// <summary>
    /// A finished gg.deals phase, captured while no transaction is open.
    /// <see cref="ApplyGgDealsRefresh"/> is the separate, DB-only step that writes it.
    /// </summary>
    private sealed record GgDealsRefreshResult(ProviderRefreshOutcome Outcome, GgDealsGamePrice? Price, FxRate? Rate)
    {
        public static GgDealsRefreshResult NoMatch() =>
            new(ProviderRefreshOutcome.NoMatch, null, null);

        public static GgDealsRefreshResult Succeeded(GgDealsGamePrice price, FxRate? rate) =>
            new(ProviderRefreshOutcome.Refreshed, price, rate);

        public static GgDealsRefreshResult Failed() =>
            new(ProviderRefreshOutcome.Failed, null, null);
    }

    /// <summary>
    /// A finished direct-store phase (identity resolution + one store call), captured while no transaction
    /// is open. <see cref="ApplyStoreRefresh"/> is the separate, DB-only step that writes it. One record for
    /// every direct store: the phases differ in how the id is found, never in what is written.
    /// </summary>
    private sealed record StoreRefreshResult(ProviderRefreshOutcome Outcome, StoreOffer? Offer)
    {
        public static StoreRefreshResult NoMatch() =>
            new(ProviderRefreshOutcome.NoMatch, null);

        public static StoreRefreshResult Succeeded(StoreOffer offer) =>
            new(ProviderRefreshOutcome.Refreshed, offer);

        public static StoreRefreshResult Failed() =>
            new(ProviderRefreshOutcome.Failed, null);
    }

    /// <summary>
    /// A store identity resolved for one cycle: the id, plus the store URL it was read out of when there was
    /// one. The URL is only ever the address ITAD's link landed on, never a link a provider payload handed
    /// us verbatim, and it is used as the offer's own link instead of a URL rebuilt from the id.
    /// </summary>
    private sealed record StoreLink(string? ExternalId, string? StoreUrl);

    /// <summary>
    /// A finished ITAD bundle phase, captured while no transaction is open.
    /// <see cref="ApplyBundlesRefreshAsync"/> is the separate, DB-only step that writes it. Bundles carry
    /// their own outcome so a bundle failure never degrades the offers and vice versa.
    /// </summary>
    private sealed record ItadBundlesRefreshResult(ProviderRefreshOutcome Outcome, IReadOnlyList<ItadBundle> Bundles)
    {
        public static ItadBundlesRefreshResult NoMatch() =>
            new(ProviderRefreshOutcome.NoMatch, []);

        public static ItadBundlesRefreshResult Succeeded(IReadOnlyList<ItadBundle> bundles) =>
            new(ProviderRefreshOutcome.Refreshed, bundles);

        public static ItadBundlesRefreshResult Failed() =>
            new(ProviderRefreshOutcome.Failed, []);
    }

    private sealed class AppGate
    {
        public object Sync { get; } = new();
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Leases;
    }

    private sealed class AppGateLease : IDisposable
    {
        private readonly int _appId;
        private readonly AppGate _gate;
        private int _disposed;

        public AppGateLease(int appId, AppGate gate)
        {
            _appId = appId;
            _gate = gate;
        }

        public SemaphoreSlim Semaphore => _gate.Semaphore;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_gate.Sync)
            {
                if (--_gate.Leases == 0)
                {
                    AppGates.TryRemove(new KeyValuePair<int, AppGate>(_appId, _gate));
                }
            }
        }
    }

    private static AppGateLease AcquireAppGate(int appId)
    {
        while (true)
        {
            var gate = AppGates.GetOrAdd(appId, static _ => new AppGate());
            lock (gate.Sync)
            {
                if (AppGates.TryGetValue(appId, out var current) && ReferenceEquals(current, gate))
                {
                    gate.Leases++;
                    return new AppGateLease(appId, gate);
                }
            }
        }
    }

    public async Task<IReadOnlyList<SteamSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var normalized = NormalizeQuery(query);
        var results = await steamClient.SearchAsync(normalized, cancellationToken);
        var observedAt = DateTime.UtcNow;
        var mapped = new List<SteamSearchResult>(results.Count);

        foreach (var result in results)
        {
            var game = await repository.GetTrack<SteamGame>()
                .FirstOrDefaultAsync(g => g.AppId == result.AppId && g.Region == Region, cancellationToken);
            if (game == null)
            {
                await repository.Save(new SteamGame
                {
                    AppId = result.AppId,
                    Name = result.Name,
                    Type = result.Type,
                    ImageUrl = result.ImageUrl,
                    Region = Region,
                    ObservedAt = observedAt,
                    GameId = await ResolveCanonicalGameIdAsync(result.Name, result.AppId, null, cancellationToken)
                });
                // A row written by search holds name/type/artwork only: no details, no provider refresh.
                mapped.Add(result);
                continue;
            }

            game.Name = result.Name;
            game.Type = result.Type;
            // Search artwork is the small tiny_image; never overwrite richer detail artwork already stored.
            if (string.IsNullOrWhiteSpace(game.ImageUrl) && !string.IsNullOrWhiteSpace(result.ImageUrl))
            {
                game.ImageUrl = result.ImageUrl;
            }

            game.ObservedAt = observedAt;
            if (game.GameId is null)
            {
                // Progressive backfill: rows created before the canonical catalog acquire identity here.
                game.GameId = await ResolveCanonicalGameIdAsync(result.Name, result.AppId, game.ItadGameId, cancellationToken);
            }

            await repository.SaveChangesAsync();

            // Detail snapshot and provider timestamps come from the persisted row, not from the search hit.
            mapped.Add(result with
            {
                HasDetails = HoldsSteamDetails(game),
                RefreshedAt = LatestRefresh(game.OffersRefreshedAt, game.GgDealsRefreshedAt)
            });
        }

        return mapped;
    }

    public async Task<IReadOnlyList<SteamSearchResult>> GetSuggestionsAsync(string? query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var normalized = query.Trim();
        if (normalized.Length > MaxSuggestionLength)
        {
            normalized = normalized[..MaxSuggestionLength];
        }

        if (normalized.Length < MinSuggestionLength)
        {
            return [];
        }

        // ToLower + Contains translates to lower()/strpos in Npgsql: case-insensitive and literal,
        // so user wildcards like % or _ are matched as text, not as LIKE patterns.
        var needle = normalized.ToLower();
        // Materialized before mapping because HasDetails/LatestRefresh are shared with SearchAsync and
        // cannot be translated to SQL; the query is bounded by SuggestionLimit, so the cost is trivial.
        var games = await repository.Get<SteamGame>()
            .Where(g => g.Region == Region && g.Name.ToLower().Contains(needle))
            .OrderBy(g => g.Name)
            .Take(SuggestionLimit)
            .ToListAsync(cancellationToken);

        return games
            .Select(g => new SteamSearchResult(
                g.AppId,
                g.Name,
                g.Type,
                g.ImageUrl,
                HoldsSteamDetails(g),
                LatestRefresh(g.OffersRefreshedAt, g.GgDealsRefreshedAt)))
            .ToList();
    }

    /// <summary>
    /// Discovery lists over the rows the store snapshots already wrote: region MX with a current
    /// price. No live call, no persistence — the same rows search and the detail page read, only
    /// projected to card fields and ordered per list.
    /// </summary>
    public async Task<IReadOnlyList<SteamDiscoverItem>> GetDiscoverAsync(
        string list,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var normalizedList = (list ?? string.Empty).Trim().ToLowerInvariant();
        var safePage = Math.Max(page, 1);
        var safePageSize = pageSize <= 0 ? DiscoverDefaultPageSize : Math.Min(pageSize, DiscoverMaxPageSize);

        // Offers join through the canonical game_id, not SteamGame.Offers: a direct-store offer can be
        // Steam-less and therefore has no steam_game_id. The same comparable rule as the detail page is
        // persisted MXN plus a pricing type other than `unconverted`; no provider call occurs here.
        var cards =
            from game in repository.Get<SteamGame>()
            where game.Region == Region && game.CurrentPriceMinor != null
            join offer in repository.Get<GameOffer>()
                on game.GameId equals offer.GameId into gameOffers
            let bestOffer = gameOffers
                .Where(offer => offer.GameId != null &&
                    offer.Region == Region &&
                    offer.MxnCurrentPriceMinor != null &&
                    offer.PricingType != UnconvertedPricing)
                .OrderBy(offer => offer.MxnCurrentPriceMinor)
                .ThenBy(offer => offer.ShopName)
                .ThenBy(offer => offer.OfferKey)
                .FirstOrDefault()
            // Steam wins MXN ties; price and source metadata must follow the same winner.
            let usesSteamFallback = bestOffer == null
                || (game.Currency == "MXN" && game.CurrentPriceMinor <= bestOffer.MxnCurrentPriceMinor)
            let bestPrice = usesSteamFallback ? game.CurrentPriceMinor : bestOffer.MxnCurrentPriceMinor
            let bestDiscount = game.Currency == "MXN" &&
                game.InitialPriceMinor != null && game.InitialPriceMinor > 0 &&
                bestPrice != null && bestPrice <= game.InitialPriceMinor
                ? 100 * (game.InitialPriceMinor - bestPrice) / game.InitialPriceMinor
                : (int?)null
            select new
            {
                Game = game,
                BestOffer = bestOffer,
                BestPrice = bestPrice,
                BestDiscount = bestDiscount,
                UsesSteamFallback = usesSteamFallback
            };

        var ordered = normalizedList switch
        {
            // The visible percentage derives from this card's persisted best comparable price, not Steam's
            // older snapshot discount. Null means the currencies/base cannot support an honest percentage.
            "discount" => cards
                .Where(card => card.BestDiscount != null && card.BestDiscount > 0)
                .OrderByDescending(card => card.BestDiscount)
                .ThenByDescending(card => card.Game.ObservedAt),
            // Preserve the established local-Steam-low definition. Cross-store prices never redefine it.
            "historic" => cards
                .Where(card => card.Game.LowestPriceMinor != null &&
                    card.Game.CurrentPriceMinor == card.Game.LowestPriceMinor)
                .OrderByDescending(card => card.Game.ObservedAt),
            // ObservedAt belongs to the Steam snapshot only; provider refreshes do not advance this list.
            "recent" => cards.OrderByDescending(card => card.Game.ObservedAt),
            _ => throw new ArgumentException(
                $"Lista desconocida: '{list}'. Valores válidos: discount, historic, recent.",
                nameof(list))
        };

        return await ordered
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .Select(card => new SteamDiscoverItem(
                card.Game.AppId,
                card.Game.Name,
                card.Game.Type,
                card.Game.ImageUrl,
                card.Game.Currency,
                card.Game.InitialPriceMinor,
                card.Game.CurrentPriceMinor,
                card.Game.LowestPriceMinor,
                card.Game.ObservedAt,
                card.BestPrice,
                card.UsesSteamFallback ? card.Game.Currency : "MXN",
                card.UsesSteamFallback ? "steam" : card.BestOffer!.Source,
                card.UsesSteamFallback ? "Steam" : card.BestOffer!.ShopName,
                card.UsesSteamFallback ? null : card.BestOffer!.Classification,
                card.UsesSteamFallback ? "regional" : card.BestOffer!.PricingType,
                card.BestDiscount,
                card.UsesSteamFallback))
            .ToListAsync(cancellationToken);
    }

    public async Task<SteamGameDetails?> GetByAppIdAsync(
        int appId,
        bool forceRefresh,
        CancellationToken cancellationToken,
        bool interactive = false)
    {
        if (appId <= 0)
        {
            throw new ArgumentException("AppID must be greater than zero.", nameof(appId));
        }

        // The gate is acquired before any DB or HTTP work and released on every path (success, early
        // return, provider failure, caller cancellation) so concurrent same-app requests queue instead
        // of racing each other's inserts.
        using var gateLease = AcquireAppGate(appId);
        var queueStopwatch = Stopwatch.StartNew();
        await gateLease.Semaphore.WaitAsync(cancellationToken);
        logger.LogInformation(
            "[steam.refresh.queue] appId={AppId} forceRefresh={ForceRefresh} elapsedMs={ElapsedMs}",
            appId,
            forceRefresh,
            queueStopwatch.ElapsedMilliseconds);
        try
        {
            return await LoadDetailsAsync(appId, forceRefresh, interactive, cancellationToken);
        }
        finally
        {
            gateLease.Semaphore.Release();
        }
    }

    private async Task<SteamGameDetails?> LoadDetailsAsync(
        int appId,
        bool forceRefresh,
        bool interactive,
        CancellationToken cancellationToken,
        GameRefreshMode? mode = null,
        StalePriceAttemptRecorder? attempt = null,
        ProviderFreshnessSettings? providerWindowsOverride = null)
    {
        var refreshMode = mode ?? (forceRefresh ? GameRefreshMode.Full : GameRefreshMode.SteamOnly);
        var background = refreshMode == GameRefreshMode.BackgroundProviders;
        // ---- Read phase: persisted snapshot, no transaction and no provider traffic. ----
        // PostgreSQL is the cache: a detail snapshot observed less than SteamRefreshAfter ago answers a
        // GET without calling Steam. ObservedAt is also the "última actualización" date the UI shows.
        var snapshot = await repository.Get<SteamGame>()
            .Include(game => game.Offers)
            .Include(game => game.BundleLinks)
                .ThenInclude(link => link.Bundle)
            .FirstOrDefaultAsync(game => game.AppId == appId && game.Region == Region, cancellationToken);

        var now = DateTime.UtcNow;
        var refreshDays = Math.Clamp(
            offersSettings?.RefreshAfterDays ?? DefaultRefreshAfterDays,
            MinRefreshAfterDays,
            MaxRefreshAfterDays);
        var refreshWindowStart = now.AddDays(-refreshDays);

        // The stale-price batch does NOT reuse the configured provider windows: it gates every phase with the window
        // the requester chose (spec S2/S3), passed explicitly by RefreshStalePricesAsync and bounded there. Every
        // other mode reads each provider's own configured hours (ITAD:FreshnessHours, GgDeals:FreshnessHours, …),
        // 24 h by default, so one provider's cadence never drags the others with it.
        var providerWindows = providerWindowsOverride ?? freshness ?? ProviderFreshnessSettings.Default;

        var initialPlan = GameRefreshPolicy.Create(refreshMode, now, providerWindows,
            snapshot is not null, snapshot is not null && HoldsSteamDetails(snapshot),
            snapshot?.ObservedAt ?? default, false, null, null, null, null, false, false);
        if (!initialPlan.CanRun)
        {
            // The batch asked for this game and the plan refused it before any phase existed: a row with no
            // Steam snapshot has no identity to price. Recorded only for the batch, which is the mode whose
            // caller counts this as a declined gate (spec S3: an actual gate, not a guess).
            if (refreshMode == GameRefreshMode.StalePriceBatch && diagnostics is not null)
            {
                diagnostics.Record(
                    appId,
                    snapshot?.GameId,
                    SyncDiagnosticProvider.Steam,
                    SyncDiagnosticOutcome.Skipped,
                    SyncDiagnosticReason.GateDeclined);
            }

            return null;
        }
        if (attempt is not null)
        {
            attempt.Ran = true;
            attempt.RecordSteamDue(initialPlan.NeedsSteam);
        }

        var needsSteam = initialPlan.NeedsSteam;

        // ---- Outbound phase: every provider call happens here, with no transaction open. ----
        var details = needsSteam
            ? await MeasureRefreshPhaseAsync(
                appId,
                snapshot?.GameId,
                SteamPhaseName,
                _ => steamClient.GetAppDetailsAsync(appId, cancellationToken),
                // Steam answering without details is the store's authoritative "nothing for this appid", not a
                // fault to retry; the caller still counts it as a failed refresh, exactly as before.
                answer => answer is null ? ProviderRefreshOutcome.NoMatch : ProviderRefreshOutcome.Refreshed,
                SyncDiagnosticReason.NoIdentity,
                cancellationToken)
            : null;
        if (needsSteam && details is null)
        {
            // Steam is the price source of truth and is never hidden by an ITAD failure. For the batch this is
            // a failed due phase, not a quiet no-op: the snapshot keeps its old date and the caller must retry.
            attempt?.RecordSteamFailed();
            return null;
        }

        if (details is not null)
        {
            attempt?.RecordSteamRefreshed();
        }

        // The cached-Steam answer is a gate, not a provider call: the snapshot was younger than the window this
        // mode uses. It is reported for every mode that owns a Steam window (the batch and the interactive/list
        // read) and never for the background provider pass, which does not request Steam by design.
        if (!needsSteam && refreshMode is GameRefreshMode.SteamOnly or GameRefreshMode.StalePriceBatch)
        {
            RecordGateSkip(appId, snapshot?.GameId, SteamPhaseName, comparable: true);
        }

        // A fresh Steam answer stamps its own ObservedAt; a cached snapshot keeps the stored one, because
        // advancing it would keep the cache fresh forever.
        var observedAt = details?.ObservedAt ?? now;

        // Steam's type/free decide whether ITAD has anything comparable. A cached snapshot carries the
        // values of its last Steam fetch, so the decision does not change when Steam is served from DB.
        var isComparable = string.Equals(details?.Type ?? snapshot?.Type, GameType, StringComparison.OrdinalIgnoreCase) &&
            !(details?.IsFree ?? snapshot?.IsFree ?? false);

        // The detail GET is bounded to the Steam snapshot. Provider work is explicitly requested through
        // POST /refresh: otherwise one page load can serially wait on every external provider.
        var external = refreshMode != GameRefreshMode.SteamOnly;
        var epicExternalId = external
            ? await FindExternalIdAsync(snapshot?.GameId, GameExternalIdNamespaces.Epic, cancellationToken) : null;
        var microsoftExternalId = external
            ? await FindExternalIdAsync(snapshot?.GameId, GameExternalIdNamespaces.Xbox, cancellationToken) : null;
        var plan = GameRefreshPolicy.Create(refreshMode, now, providerWindows,
            snapshot is not null, snapshot is not null && HoldsSteamDetails(snapshot),
            snapshot?.ObservedAt ?? default, isComparable, snapshot?.OffersRefreshedAt,
            snapshot?.GgDealsRefreshedAt, snapshot?.EpicRefreshedAt, snapshot?.MicrosoftRefreshedAt,
            epicExternalId is not null, microsoftExternalId is not null);
        attempt?.RecordProviderPlan(plan);
        var needsOffers = plan.RefreshItadPrices;

        // Every phase the plan did not ask for is a gate, and it is reported as one (spec S3). Only the two
        // non-interactive price modes do this: an interactive read has no provider plan, so claiming its gates
        // would be reporting a decision nobody took. The reason distinguishes "not a comparable item" from
        // "inside the window", because those are different answers for the operator.
        if (refreshMode is GameRefreshMode.BackgroundProviders or GameRefreshMode.StalePriceBatch)
        {
            if (!plan.FetchItad) RecordGateSkip(appId, snapshot?.GameId, ItadPhaseName, isComparable);
            if (!plan.RefreshGg) RecordGateSkip(appId, snapshot?.GameId, GgDealsPhaseName, isComparable);
            if (!plan.RefreshEpic) RecordGateSkip(appId, snapshot?.GameId, EpicPhaseName, isComparable);
            if (!plan.RefreshMicrosoft) RecordGateSkip(appId, snapshot?.GameId, MicrosoftPhaseName, isComparable);
        }

        // ITAD establishes the trusted links used by direct stores. It must complete before Epic and
        // Microsoft begin; no DbContext operation runs while the provider calls below are in flight.
        // ITAD links require the prices endpoint. Identity-only reads do not write fresh snapshots.
        var itadRefresh = plan.FetchItad
            ? (isComparable
                ? await MeasureRefreshPhaseAsync(
                    appId,
                    snapshot?.GameId,
                    needsOffers ? ItadPhaseName : ItadIdentityPhaseName,
                    probe => FetchItadRefreshAsync(appId, interactive, probe, cancellationToken),
                    refresh => refresh.Outcome,
                    SyncDiagnosticReason.NoIdentity,
                    cancellationToken)
                : NotComparableItad(appId, snapshot?.GameId))
            : null;

        // Read stored identities before concurrent outbound work. EF Core does not permit concurrent
        // operations on one DbContext; these fetches are independent once ITAD has answered.
        // Identity-only ITAD reads never write a timestamp (an identity is not a price), so their failure is
        // only visible here: a due phase that did not answer has to be reported by the caller as degraded.
        if (itadRefresh is not null && !needsOffers)
        {
            attempt?.RecordIdentityPhase(itadRefresh.Outcome);
        }

        var needsGgDeals = plan.RefreshGg;
        var needsEpic = plan.RefreshEpic;
        var needsMicrosoft = plan.RefreshMicrosoft;
        var title = details?.Name ?? snapshot?.Name;
        var itadDeals = itadRefresh?.Deals ?? [];
        var allowTitleFallback = ItadIdentityIsTrustworthy(itadRefresh);

        GgDealsRefreshResult? ggDealsRefresh = null;
        StoreRefreshResult? epicRefresh = null;
        StoreRefreshResult? microsoftRefresh = null;
        if (external)
        {
            var ggDealsTask = needsGgDeals ? MeasureRefreshPhaseAsync(
                appId,
                snapshot?.GameId,
                GgDealsPhaseName,
                probe => FetchGgDealsRefreshAsync(appId, probe, cancellationToken),
                refresh => refresh.Outcome,
                SyncDiagnosticReason.NoIdentity,
                cancellationToken) : Task.FromResult<GgDealsRefreshResult>(null!);
            if (background) ggDealsRefresh = await ggDealsTask;
            var epicTask = needsEpic ? MeasureRefreshPhaseAsync(
                appId,
                snapshot?.GameId,
                EpicPhaseName,
                probe => isComparable
                    ? FetchEpicRefreshAsync(title, epicExternalId, itadDeals, allowTitleFallback, interactive, probe, cancellationToken)
                    : NotComparableStore(probe),
                refresh => refresh.Outcome,
                SyncDiagnosticReason.StoreNoOffer,
                cancellationToken) : Task.FromResult<StoreRefreshResult>(null!);
            if (background) epicRefresh = await epicTask;
            var microsoftTask = needsMicrosoft ? MeasureRefreshPhaseAsync(
                appId,
                snapshot?.GameId,
                MicrosoftPhaseName,
                probe => isComparable
                    ? FetchMicrosoftRefreshAsync(title, microsoftExternalId, itadDeals, allowTitleFallback, interactive, probe, cancellationToken)
                    : NotComparableStore(probe),
                refresh => refresh.Outcome,
                SyncDiagnosticReason.StoreNoOffer,
                cancellationToken) : Task.FromResult<StoreRefreshResult>(null!);

            await Task.WhenAll(ggDealsTask, epicTask, microsoftTask);
            ggDealsRefresh = await ggDealsTask;
            epicRefresh = await epicTask;
            microsoftRefresh = await microsoftTask;
        }

        // Bundles use the identity established by this refresh. A degraded ITAD phase cannot authoritatively
        // replace their snapshot, while an authoritative no-match clears it during persistence.
        ItadBundlesRefreshResult? bundlesRefresh = null;
        if (needsOffers && itadRefresh is not null)
        {
            bundlesRefresh = itadRefresh.Outcome switch
            {
                ProviderRefreshOutcome.Refreshed when itadRefresh.ItadGameId is not null =>
                    await MeasureRefreshPhaseAsync(
                        appId,
                        snapshot?.GameId,
                        ItadBundlesPhaseName,
                        probe => FetchItadBundlesAsync(itadRefresh.ItadGameId, probe, cancellationToken),
                        refresh => refresh.Outcome,
                        SyncDiagnosticReason.NoIdentity,
                        cancellationToken),
                ProviderRefreshOutcome.NoMatch => ItadBundlesRefreshResult.NoMatch(),
                _ => ItadBundlesRefreshResult.Failed()
            };
        }

        string region;
        SteamGameDetails baseDetails;
        if (details is not null)
        {
            region = details.Region;
            baseDetails = details;
        }
        else
        {
            // Cached path: the snapshot exists, a missing one would have forced the Steam fetch above.
            var cached = snapshot!;
            region = cached.Region;
            baseDetails = ToPersistedDetails(cached);
        }

        // The interactive Steam cache: a Steam-only GET whose snapshot is inside the Steam window answers
        // from the database, without a transaction, a tracked reload or a SaveChanges, and with no provider
        // traffic — that mode never requests a provider at all. Its freshness and response contract are
        // unchanged.
        //
        // This is deliberately the ONLY mode allowed to answer from the snapshot here, and the reason is a
        // measured production cycle (wishlist.syncprices: 604 Steam successes, 2168 provider failures, zero
        // successes). Both price passes — BackgroundProviders and StalePriceBatch — reach this point with no
        // fresh Steam payload *by design* and with their provider answers already in hand, so the earlier
        // form of this condition (`details is null && !forceRefresh && snapshot is not null` plus an
        // exception only for the batch) threw away every authoritative store answer: the stores were called,
        // nothing was persisted, the provider stamps never advanced and the job's counter — which compares a
        // stamp before and after the pass — could only read "failed". Steam-free is not cacheable: a mode
        // that fetches providers must write what they answered.
        if (refreshMode == GameRefreshMode.SteamOnly && details is null && !forceRefresh && snapshot is not null)
        {
            var bundleFxRate = snapshot.BundleLinks.Count > 0
                ? await fxRateService.GetLatestRateAsync(FxBaseCurrency, FxQuoteCurrency, cancellationToken)
                : null;
            return ToDetails(snapshot, refreshWindowStart, now, bundleFxRate);
        }

        // ---- Persistence phase: one short transaction, DB-only. ----
        // The lambda below performs no provider call: every HTTP request already happened above.
        var persistenceStopwatch = Stopwatch.StartNew();
        var persistedDetails = await repository.ExecuteInTransactionAsync<SteamGameDetails?>(async () =>
        {
            // Successful outbound data is persisted even if the HTTP client disconnects while this short,
            // DB-only phase runs. Caller cancellation never reaches persistence after provider fetches.
            // Reload tracked: writes must never be based on the detached snapshot read before the HTTP.
            var game = await repository.GetTrack<SteamGame>()
                .Include(existing => existing.Offers)
                .Include(existing => existing.BundleLinks)
                    .ThenInclude(link => link.Bundle)
                .FirstOrDefaultAsync(
                    existing => existing.AppId == appId && existing.Region == region,
                    CancellationToken.None);

            var removedOffers = new List<GameOffer>();

            if (details is not null)
            {
                game = await PersistSteamSnapshotAsync(game, details, observedAt, CancellationToken.None);
            }
            else if (game is null)
            {
                // The cached row vanished between the snapshot read and this reload: nothing left to serve.
                return null;
            }

            // Staleness is judged on the snapshot already persisted, before any refresh attempt: no
            // stored offers means there is nothing stale to report.
            var offersStale = game.Offers.Count > 0 &&
                (game.OffersRefreshedAt is null || game.OffersRefreshedAt.Value < refreshWindowStart);

            if (needsOffers && itadRefresh is not null)
            {
                var itadBefore = game.OffersRefreshedAt;
                removedOffers.AddRange(ApplyItadRefresh(game, itadRefresh, observedAt));
                if (itadRefresh.Outcome != ProviderRefreshOutcome.Failed)
                {
                    // An authoritative answer (deals, no-match, or non-comparable) advances the window;
                    // a degraded one leaves the persisted timestamp so the next request retries.
                    game.OffersRefreshedAt = observedAt;
                    offersStale = false;
                }

                attempt?.RecordProviderPhase(
                    SteamStalePricePhases.Itad,
                    itadRefresh.Outcome,
                    itadBefore,
                    game.OffersRefreshedAt);
            }

            var ggDealsStale = game.Offers.Any(offer => string.Equals(offer.Source, GgDealsSource, StringComparison.OrdinalIgnoreCase)) &&
                (game.GgDealsRefreshedAt is null || game.GgDealsRefreshedAt.Value < refreshWindowStart);

            if (ggDealsRefresh is not null)
            {
                var ggDealsBefore = game.GgDealsRefreshedAt;
                removedOffers.AddRange(ApplyGgDealsRefresh(game, ggDealsRefresh, observedAt));
                if (ggDealsRefresh.Outcome != ProviderRefreshOutcome.Failed)
                {
                    game.GgDealsRefreshedAt = observedAt;
                    ggDealsStale = false;
                }

                attempt?.RecordProviderPhase(
                    SteamStalePricePhases.GgDeals,
                    ggDealsRefresh.Outcome,
                    ggDealsBefore,
                    game.GgDealsRefreshedAt);
            }

            if (epicRefresh is not null)
            {
                var epicBefore = game.EpicRefreshedAt;
                removedOffers.AddRange(await ApplyClaimedStoreRefreshAsync(
                    game,
                    EpicSource,
                    GameExternalIdNamespaces.Epic,
                    epicRefresh,
                    observedAt,
                    CancellationToken.None));

                if (epicRefresh.Outcome != ProviderRefreshOutcome.Failed)
                {
                    game.EpicRefreshedAt = observedAt;
                }

                attempt?.RecordProviderPhase(
                    SteamStalePricePhases.Epic,
                    epicRefresh.Outcome,
                    epicBefore,
                    game.EpicRefreshedAt);
            }

            if (microsoftRefresh is not null)
            {
                var microsoftBefore = game.MicrosoftRefreshedAt;
                removedOffers.AddRange(await ApplyClaimedStoreRefreshAsync(
                    game,
                    MicrosoftSource,
                    GameExternalIdNamespaces.Xbox,
                    microsoftRefresh,
                    observedAt,
                    CancellationToken.None));

                if (microsoftRefresh.Outcome != ProviderRefreshOutcome.Failed)
                {
                    game.MicrosoftRefreshedAt = observedAt;
                }

                attempt?.RecordProviderPhase(
                    SteamStalePricePhases.Microsoft,
                    microsoftRefresh.Outcome,
                    microsoftBefore,
                    game.MicrosoftRefreshedAt);
            }

            var bundlesStale = game.BundleLinks.Any(link =>
                    string.Equals(link.Source, ItadSource, StringComparison.OrdinalIgnoreCase)) &&
                (game.BundlesRefreshedAt is null || game.BundlesRefreshedAt.Value < refreshWindowStart);

            var removedLinks = new List<ExternalBundleGame>();
            if (bundlesRefresh is not null)
            {
                removedLinks.AddRange(await ApplyBundlesRefreshAsync(game, bundlesRefresh, observedAt, CancellationToken.None));
                if (bundlesRefresh.Outcome != ProviderRefreshOutcome.Failed)
                {
                    // An authoritative answer (bundles, no-match, or no ITAD identity) advances the window;
                    // a degraded one leaves the timestamp so the next request retries.
                    game.BundlesRefreshedAt = observedAt;
                    bundlesStale = false;
                }
            }

            await repository.SaveChangesAsync();

            if (bundlesRefresh is not null && bundlesRefresh.Outcome != ProviderRefreshOutcome.Failed)
            {
                // Orphan bundles only become visible once the link removals above are flushed, hence the
                // second save inside the same transaction. Offers are never touched by this purge.
                await PurgeOrphanItadBundlesAsync(CancellationToken.None);
            }

            // Read-only lookup of the day rate: needed only when the response is about to carry bundles.
            var bundleFxRate = game.BundleLinks.Count > 0
                ? await fxRateService.GetLatestRateAsync(FxBaseCurrency, FxQuoteCurrency, CancellationToken.None)
                : null;

             return baseDetails with
             {
                 ImageUrl = game.ImageUrl,
                LowestPriceMinor = game.LowestPriceMinor,
                LowestPriceAt = game.LowestPriceAt,
                Offers = game.Offers
                    .Where(offer => !removedOffers.Contains(offer))
                    .OrderBy(offer => offer.ShopName, StringComparer.OrdinalIgnoreCase)
                    .Select(ToOfferModel)
                    .ToList(),
                OffersRefreshedAt = game.OffersRefreshedAt,
                OffersStale = offersStale,
                GgDealsRefreshedAt = game.GgDealsRefreshedAt,
                GgDealsStale = ggDealsStale,
                EpicRefreshedAt = game.EpicRefreshedAt,
                MicrosoftRefreshedAt = game.MicrosoftRefreshedAt,
                // Freshest identity of the tracked row: a background pass may have set it after baseDetails
                // was captured, and the per-game tier comparison needs the current value to be honest.
                ItadGameId = game.ItadGameId,
                 Bundles = game.BundleLinks
                     .Where(link => !removedLinks.Contains(link) &&
                         link.Bundle is not null &&
                         (link.Bundle.ExpiresAt is null || link.Bundle.ExpiresAt.Value > now))
                     .OrderBy(link => link.Bundle!.ExpiresAt ?? DateTime.MaxValue)
                     .ThenBy(link => link.Bundle!.Title, StringComparer.OrdinalIgnoreCase)
                     .Select(link => ToBundleModel(link, bundleFxRate, bundlesStale))
                     .ToList(),
                BundlesRefreshedAt = game.BundlesRefreshedAt,
                BundlesStale = bundlesStale
            };
        });
        logger.LogInformation(
            "[steam.refresh.persistence] appId={AppId} elapsedMs={ElapsedMs}",
            appId,
            persistenceStopwatch.ElapsedMilliseconds);
        return persistedDetails;
    }

    /// <summary>Refresh due external providers sequentially from persisted Steam details; no Steam HTTP.</summary>
    public async Task<SteamGameDetails?> RefreshProvidersAsync(int appId, CancellationToken cancellationToken)
    {
        if (appId <= 0) throw new ArgumentException("El appid de Steam debe ser un entero positivo.");
        using var gateLease = AcquireAppGate(appId);
        await gateLease.Semaphore.WaitAsync(cancellationToken);
        try { return await LoadDetailsAsync(appId, false, false, cancellationToken, GameRefreshMode.BackgroundProviders); }
        finally { gateLease.Semaphore.Release(); }
    }

    /// <summary>
    /// The manual pending-price pass: every due price phase of one game — Steam direct included — gated at the
    /// <paramref name="ageHours"/> the requester chose (spec S2/S3) instead of the configured TTL, through the same
    /// per-app gate as every other load. A game that is already fresh costs no provider request and no write: the
    /// plan simply has no steps, and the pass records a skip.
    ///
    /// The window is an explicit, bounded argument — <see cref="CatalogPriceRefreshLimits"/> — and never a
    /// configuration read: the batch must not inherit any provider's configured hours, and it is no longer pinned to
    /// a hidden 72 h guard either, so a 24 h or a 168 h run means what it says. An out-of-range window is refused
    /// here, before any provider call.
    ///
    /// The typed outcome is the point of this entry point: the pipeline turns a provider fault into a
    /// <c>Failed</c> phase result and still returns a details model, so "which due phase really answered" has to
    /// be observed here or it is lost.
    /// </summary>
    public async Task<SteamStalePriceRefresh> RefreshStalePricesAsync(
        int appId,
        CancellationToken cancellationToken,
        int? ageHours = null)
    {
        if (appId <= 0) throw new ArgumentException("El appid de Steam debe ser un entero positivo.");

        // Omitting the window means "this provider's configured one", not a constant. Steam's direct phase is the
        // only one whose due gate is the caller's window, so without this fallback Steam:FreshnessHours would be a
        // key that is validated, loaded and then read by nobody.
        var hours = ageHours ?? freshness?.SteamHours ?? ProviderFreshnessSettings.DefaultHours;
        CatalogPriceRefreshLimits.ValidateAgeHours(hours, nameof(ageHours));

        var attempt = new StalePriceAttemptRecorder();
        using var gateLease = AcquireAppGate(appId);
        await gateLease.Semaphore.WaitAsync(cancellationToken);
        try
        {
            await LoadDetailsAsync(
                appId,
                false,
                false,
                cancellationToken,
                GameRefreshMode.StalePriceBatch,
                attempt,
                // One chosen number for every phase, Steam included: the batch exists to reprice that window.
                ProviderFreshnessSettings.AllHours(hours));
            return attempt.ToResult();
        }
        finally { gateLease.Semaphore.Release(); }
    }

    /// <summary>
    /// Accumulates what one stale-price attempt was asked to do and what it actually did. Only the batch mode
    /// passes one, so no other caller pays for it. It never decides anything: the classification lives in
    /// <see cref="CatalogPriceRefreshClassification"/>, which the offline checks exercise.
    /// </summary>
    private sealed class StalePriceAttemptRecorder
    {
        private readonly List<string> due = [];
        private readonly List<string> advanced = [];
        private readonly List<string> degraded = [];

        public bool Ran { get; set; }

        public bool SteamDue { get; private set; }

        public void RecordSteamDue(bool steamDue)
        {
            SteamDue = steamDue;
            if (steamDue) due.Add(SteamStalePricePhases.Steam);
        }

        public void RecordProviderPlan(GameRefreshPlan plan)
        {
            foreach (var step in plan.Steps)
            {
                due.Add(step);
            }
        }

        public void RecordSteamRefreshed()
        {
            if (SteamDue) advanced.Add(SteamStalePricePhases.Steam);
        }

        public void RecordSteamFailed()
        {
            if (SteamDue) degraded.Add(SteamStalePricePhases.Steam);
        }

        /// <summary>
        /// One due price phase. A <c>Failed</c> outcome is degradation even when the row already carries a price
        /// from an earlier pass, and so is a phase that claims success without moving its own timestamp: only
        /// <see cref="SteamStalePriceRefresh.PersistedAnswer"/> separates a real answer from a failed call.
        /// </summary>
        public void RecordProviderPhase(string phase, ProviderRefreshOutcome outcome, DateTime? before, DateTime? after)
        {
            if (!SteamStalePriceRefresh.PersistedAnswer(outcome == ProviderRefreshOutcome.Failed, before, after))
            {
                degraded.Add(phase);
                return;
            }

            advanced.Add(phase);
        }

        /// <summary>
        /// The identity-only ITAD read: it never writes a timestamp (an identity is not a price), so a failure
        /// is the only thing it can prove. Success is silent on purpose.
        /// </summary>
        public void RecordIdentityPhase(ProviderRefreshOutcome outcome)
        {
            if (outcome == ProviderRefreshOutcome.Failed)
            {
                degraded.Add(SteamStalePricePhases.Itad);
            }
        }

        public SteamStalePriceRefresh ToResult() =>
            new(Ran, SteamDue, due.ToArray(), advanced.ToArray(), degraded.ToArray());
    }

    /// <summary>
    /// Steam-only load: one store call, one persisted snapshot, nothing else. There is no ITAD, gg.deals,
    /// bundle or governor traffic, no refresh window is consulted and no provider timestamp or
    /// <c>itad_game_id</c> is written, so this never marks a game as priced. It exists to seed a
    /// <c>steam_games</c> row (name + price) for a game that has never been opened; real provider pricing
    /// still goes through <see cref="GetByAppIdAsync"/>.
    /// </summary>
    public async Task<SteamGameDetails?> GetAppDetailsOnlyAsync(int appId, CancellationToken cancellationToken)
    {
        if (appId <= 0)
        {
            throw new ArgumentException("AppID must be greater than zero.", nameof(appId));
        }

        var details = await steamClient.GetAppDetailsAsync(appId, cancellationToken);
        if (details is null || !HoldsSteamDetails(details))
        {
            // A payload with no price, currency or free flag is not a detail snapshot: persisting it would
            // create a row that HoldsSteamDetails rejects forever.
            return null;
        }

        // Same per-app gate as the full load: concurrent callers for one app must not race the
        // (app_id, region) unique index. Acquired after the HTTP call, so the network wait is not held.
        using var gateLease = AcquireAppGate(appId);
        await gateLease.Semaphore.WaitAsync(cancellationToken);
        try
        {
            // Tracked reload under the gate, so the insert/update is based on the current row.
            var game = await repository.GetTrack<SteamGame>()
                .FirstOrDefaultAsync(
                    existing => existing.AppId == appId && existing.Region == details.Region,
                    cancellationToken);

            return await repository.ExecuteInTransactionAsync<SteamGameDetails?>(async () =>
            {
                await PersistSteamSnapshotAsync(game, details, details.ObservedAt, cancellationToken);
                await repository.SaveChangesAsync();
                return details;
            });
        }
        finally
        {
            gateLease.Semaphore.Release();
        }
    }

    /// <summary>
    /// DB-only: writes one Steam detail snapshot onto the tracked row (creating it when absent) and appends
    /// the price observation when the price changed. No provider call happens here, and nothing but the
    /// Steam scalar snapshot and the local lowest price is written.
    /// </summary>
    private async Task<SteamGame> PersistSteamSnapshotAsync(
        SteamGame? game,
        SteamGameDetails details,
        DateTime observedAt,
        CancellationToken ct)
    {
        // Judged before a brand-new row exists, so an unseen game never has a comparable low.
        // Lowest price is only comparable inside the same currency; a switch restarts the local low.
        var currencyChanged = game is not null &&
            !string.Equals(game.Currency, details.Currency, StringComparison.OrdinalIgnoreCase);
        var priceChanged = game is null || game.Currency != details.Currency ||
            game.InitialPriceMinor != details.InitialPriceMinor ||
            game.CurrentPriceMinor != details.CurrentPriceMinor ||
            game.DiscountPercent != details.DiscountPercent;

        if (game is null)
        {
            game = new SteamGame
            {
                AppId = details.AppId,
                Region = details.Region,
                Name = details.Name,
                GameId = await ResolveCanonicalGameIdAsync(details.Name, details.AppId, null, ct)
            };
            await repository.Save(game);
        }
        else if (game.GameId is null)
        {
            // Progressive backfill: an old snapshot gets its canonical row on the next detail write.
            game.GameId = await ResolveCanonicalGameIdAsync(details.Name, details.AppId, game.ItadGameId, ct);
        }

        game.Name = details.Name;
        game.Type = details.Type;
        game.Publishers = (details.Publishers ?? []).ToArray();
        game.IsFree = details.IsFree;
        game.Currency = details.Currency;
        game.InitialPriceMinor = details.InitialPriceMinor;
        game.CurrentPriceMinor = details.CurrentPriceMinor;
        game.DiscountPercent = details.DiscountPercent;
        game.ObservedAt = observedAt;

        // Detail artwork (header_image) is richer than search tiny_image; prefer it when Steam returns one.
        if (!string.IsNullOrWhiteSpace(details.ImageUrl))
        {
            game.ImageUrl = details.ImageUrl;
        }

        if (details.CurrentPriceMinor.HasValue && !string.IsNullOrWhiteSpace(details.Currency))
        {
            var hasComparableLow = game.LowestPriceMinor.HasValue && !currencyChanged;
            if (!hasComparableLow || details.CurrentPriceMinor.Value < game.LowestPriceMinor!.Value)
            {
                game.LowestPriceMinor = details.CurrentPriceMinor.Value;
                game.LowestPriceAt = observedAt;
            }
        }

        if (priceChanged)
        {
            await repository.Save(new SteamPriceObservation
            {
                SteamGameId = game.SteamGameId,
                Currency = details.Currency,
                InitialPriceMinor = details.InitialPriceMinor,
                CurrentPriceMinor = details.CurrentPriceMinor,
                DiscountPercent = details.DiscountPercent,
                ObservedAt = observedAt
            });
        }

        return game;
    }

    /// <summary>
    /// Canonical identity for one Steam snapshot: always seeds <c>('steam', appid)</c> and, when the
    /// snapshot already knows one, <c>('itad', uuid)</c>. DB-only: it never triggers an ITAD lookup and
    /// never inspects provider data. Runs inside the caller's transaction when there is one.
    /// </summary>
    private async Task<long> ResolveCanonicalGameIdAsync(
        string title,
        int appId,
        string? itadGameId,
        CancellationToken cancellationToken)
    {
        var ids = new List<GameExternalIdRef>(2)
        {
            new(GameExternalIdNamespaces.Steam, appId.ToString(CultureInfo.InvariantCulture))
        };

        if (!string.IsNullOrWhiteSpace(itadGameId))
        {
            ids.Add(new GameExternalIdRef(GameExternalIdNamespaces.Itad, itadGameId));
        }

        var game = await identityResolver.ResolveOrCreateGameAsync(
            new GameIdentityRequest(title, ids),
            cancellationToken);

        return game.GameId;
    }

    /// <summary>
    /// True for provider failures that must degrade to the persisted snapshot instead of failing the
    /// request: transport errors, unparseable payloads, and timeouts. A cancellation requested by the
    /// caller is never degraded, so the request aborts instead of returning a partial result.
    /// </summary>
    private static bool IsDegradableProviderFailure(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        exception is HttpRequestException or JsonException or OperationCanceledException;

    /// <summary>
    /// Reads the persisted snapshot and schedules every offer of one provider for deletion. Returns the
    /// entities removed so the response can exclude them even before the change tracker reports the delete.
    /// </summary>
    private IReadOnlyList<GameOffer> RemoveOffersBySource(SteamGame game, string source)
    {
        var obsolete = game.Offers
            .Where(offer => string.Equals(offer.Source, source, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return RemoveTracked(obsolete);
    }

    /// <summary>
    /// Schedules the offers of one provider that the provider itself no longer returned. Every provider
    /// shares <c>game_offers</c>, so the delete is scoped to <paramref name="source"/>: without that
    /// filter, a refresh of one provider would wipe the rows belonging to the other.
    /// </summary>
    private IReadOnlyList<GameOffer> RemoveObsoleteOffers(SteamGame game, string source, IReadOnlySet<string> returnedKeys)
    {
        var obsolete = game.Offers
            .Where(offer =>
                string.Equals(offer.Source, source, StringComparison.OrdinalIgnoreCase) &&
                !returnedKeys.Contains(offer.OfferKey))
            .ToList();
        return RemoveTracked(obsolete);
    }

    private IReadOnlyList<GameOffer> RemoveTracked(IReadOnlyList<GameOffer> obsolete)
    {
        if (obsolete.Count == 0)
        {
            return [];
        }

        var tracked = repository.GetTrack<GameOffer>();
        foreach (var offer in obsolete)
        {
            tracked.Remove(offer);
        }

        return obsolete;
    }

    /// <summary>
    /// Finds the persisted row for (source, offer key) or creates it, so a refresh replaces the snapshot
    /// instead of inserting a duplicate against the unique constraint. The canonical anchor
    /// (<c>game_id</c>, <c>region</c>) is stamped from the owning Steam snapshot, which is the only
    /// writer of this table today; the game may still have no canonical identity, and NULL is valid.
    /// </summary>
    private GameOffer GetOrCreateOffer(SteamGame game, DbSet<GameOffer> tracked, string source, string offerKey)
    {
        var offer = game.Offers.FirstOrDefault(existing =>
            string.Equals(existing.Source, source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.OfferKey, offerKey, StringComparison.OrdinalIgnoreCase));
        if (offer is not null)
        {
            return offer;
        }

        offer = new GameOffer
        {
            SteamGameId = game.SteamGameId,
            GameId = game.GameId,
            Region = game.Region,
            Source = source,
            OfferKey = offerKey
        };
        tracked.Add(offer);
        // EF fixup attaches the tracked entity to game.Offers.
        return offer;
    }

    /// <summary>
    /// Measures one provider phase without logging provider payloads, URLs, or credentials. Client-level
    /// logs retain queue/rate-limit/retry detail; this span identifies the phase consuming request time.
    ///
    /// <para>
    /// It is also the single place a phase becomes a diagnostics event (spec S3), for three reasons: the phase
    /// name, the elapsed time and the typed outcome are all known here; the fetchers that absorb a provider
    /// fault into a <c>Failed</c> result write the fault into the <see cref="SyncPhaseProbe"/> they receive, so
    /// the reason survives even though the exception never leaves them; and nothing else in the pipeline sees
    /// every phase exactly once — recording anywhere else would double-count or miss.
    /// </para>
    ///
    /// <para>
    /// The recording never changes the outcome: it observes the result and, on the throwing path, records before
    /// rethrowing the same exception. Provider ordering, gates, timestamps and persistence are untouched.
    /// </para>
    /// </summary>
    private async Task<T> MeasureRefreshPhaseAsync<T>(
        int appId,
        long? gameId,
        string phase,
        Func<SyncPhaseProbe, Task<T>> operation,
        Func<T, ProviderRefreshOutcome> outcome,
        SyncDiagnosticReason noMatchReason,
        CancellationToken cancellationToken)
    {
        var probe = new SyncPhaseProbe();
        try
        {
            var result = await operation(probe);
            var phaseOutcome = outcome(result);
            RecordPhaseEvent(appId, gameId, phase, phaseOutcome, probe, noMatchReason, cancellationToken);
            logger.LogInformation(
                "[steam.refresh.phase] appId={AppId} phase={Phase} outcome={Outcome} elapsedMs={ElapsedMs}",
                appId,
                phase,
                phaseOutcome,
                probe.ElapsedMilliseconds);
            return result;
        }
        catch (Exception exception)
        {
            // The exception ends the phase here: a caller cancellation is an outcome of its own, everything
            // else is the failure the caller will see.
            probe.Capture(exception);
            RecordPhaseEvent(appId, gameId, phase, ProviderRefreshOutcome.Failed, probe, noMatchReason, cancellationToken);
            logger.LogWarning(
                exception,
                "[steam.refresh.phase] appId={AppId} phase={Phase} outcome=exception elapsedMs={ElapsedMs}",
                appId,
                phase,
                probe.ElapsedMilliseconds);
            throw;
        }
    }

    /// <summary>
    /// Turns one finished phase into its diagnostics event. The reason is the phase's own note when it has one
    /// (it is the only thing that knows whether a no-match was "no identity" or "the store does not sell it")
    /// and the classified exception when the phase failed. Both are closed tokens, so nothing free-form — no
    /// message, URL or body — can reach the job record.
    /// </summary>
    private void RecordPhaseEvent(
        int appId,
        long? gameId,
        string phase,
        ProviderRefreshOutcome outcome,
        SyncPhaseProbe probe,
        SyncDiagnosticReason noMatchReason,
        CancellationToken cancellationToken)
    {
        if (diagnostics is null || SyncDiagnosticsContract.ProviderForPhase(phase) is not { } provider)
        {
            return;
        }

        SyncDiagnosticOutcome diagnosticOutcome;
        SyncDiagnosticReason reason;
        int? httpStatus = null;
        string? errorType = null;

        switch (outcome)
        {
            case ProviderRefreshOutcome.Refreshed:
                diagnosticOutcome = SyncDiagnosticOutcome.Refreshed;
                reason = probe.Note ?? SyncDiagnosticReason.Refreshed;
                break;

            case ProviderRefreshOutcome.NoMatch:
                // A no-match the phase reports as a skip (a non-comparable item, an unasked provider) is not the
                // store saying "I do not sell it": the store was never asked.
                diagnosticOutcome = probe.Outcome ?? SyncDiagnosticOutcome.NoMatch;
                reason = probe.Note ?? noMatchReason;
                break;

            default:
                var failure = SyncDiagnosticFailure.Classify(probe.Cause, cancellationToken);
                diagnosticOutcome = failure.Outcome;
                reason = failure.Reason;
                httpStatus = failure.HttpStatus;
                errorType = failure.ErrorType;
                break;
        }

        diagnostics.Record(
            appId,
            gameId,
            provider,
            diagnosticOutcome,
            reason,
            httpStatus,
            errorType,
            probe.ElapsedMilliseconds);
    }

    /// <summary>
    /// Records why a phase did not run at all (spec S3: a gate is only reported when it is actual evidence). It is
    /// called from the two non-interactive price modes only, where "no provider was asked" is a decision of the
    /// plan and the game is known; an interactive GET never reports provider gates, because it never consults them.
    /// </summary>
    private void RecordGateSkip(int appId, long? gameId, string phase, bool comparable)
    {
        if (diagnostics is null || SyncDiagnosticsContract.ProviderForPhase(phase) is not { } provider)
        {
            return;
        }

        diagnostics.Record(
            appId,
            gameId,
            provider,
            SyncDiagnosticOutcome.Skipped,
            comparable ? SyncDiagnosticReason.GateSkipped : SyncDiagnosticReason.NotComparable);
    }

    /// <summary>
    /// The ITAD phase of a game whose Steam type/free flag makes it non-comparable: the provider is never asked,
    /// because there is nothing to compare. Reported as its own reason so it is never read as an outage.
    /// </summary>
    private ItadRefreshResult NotComparableItad(int appId, long? gameId)
    {
        RecordGateSkip(appId, gameId, ItadPhaseName, comparable: false);
        return ItadRefreshResult.NoMatch();
    }

    /// <summary>
    /// The in-phase version of the same decision, for a store phase the plan did ask for: the probe carries the
    /// reason back to <see cref="MeasureRefreshPhaseAsync"/>, which records the single event of the phase.
    /// </summary>
    private static Task<StoreRefreshResult> NotComparableStore(SyncPhaseProbe probe)
    {
        probe.Skip(SyncDiagnosticReason.NotComparable);
        return Task.FromResult(StoreRefreshResult.NoMatch());
    }

    /// <summary>
    /// Outbound ITAD phase: lookup + prices + the DB-only FX read. No transaction is open and nothing is
    /// written here, so provider latency never extends a transaction. Applying the result is
    /// <see cref="ApplyItadRefresh"/>, a separate DB-only step.
    /// </summary>
    private async Task<ItadRefreshResult> FetchItadRefreshAsync(
        int appId,
        bool interactive,
        SyncPhaseProbe probe,
        CancellationToken cancellationToken)
    {
        var priority = interactive ? ItadRequestPriority.Interactive : ItadRequestPriority.Background;
        string? itadId = null;
        try
        {
            itadId = await itadClient.LookupSteamAppIdAsync(appId, cancellationToken, priority);
            if (itadId is null)
            {
                // Delisted / unknown / not a comparable item: ITAD returned an authoritative no-match. The
                // diagnosis names it "no identity" because that is what it is: nothing to attribute prices to.
                probe.Explain(SyncDiagnosticReason.NoIdentity);
                return ItadRefreshResult.NoMatch();
            }

            var prices = await itadClient.GetPricesAsync([itadId], cancellationToken, priority);
            var match = prices.FirstOrDefault(pricesEntry =>
                string.Equals(pricesEntry.ItadId, itadId, StringComparison.OrdinalIgnoreCase));
            var deals = match?.Deals ?? [];
            var historyLowAll = match?.HistoryLowes?.All;

            // Read-only lookup of the persisted daily rate; this path performs no provider fetch.
            var rate = await fxRateService.GetLatestRateAsync(FxBaseCurrency, FxQuoteCurrency, cancellationToken);

            return ItadRefreshResult.Succeeded(itadId, deals, historyLowAll, rate);
        }
        catch (Exception exception) when (IsDegradableProviderFailure(exception, cancellationToken))
        {
            // Provider down, unparseable, or timed out: keep the persisted snapshot and let the caller
            // leave offersStale standing. The lookup may have succeeded before the price call failed, so
            // its id is still carried for persistence. A caller-request cancellation fails the filter.
            probe.Capture(exception);
            return ItadRefreshResult.Failed(itadId);
        }
    }

    /// <summary>
    /// Outbound bundle phase. No transaction is open and nothing is written here; applying the result is
    /// <see cref="ApplyBundlesRefreshAsync"/>. The overview response is a flat <c>bundles[]</c> list, so a
    /// bundle is attributed to this game only when one of its tier items is the queried id; an empty list
    /// is the provider's authoritative "this game is in no active bundle".
    /// </summary>
    private async Task<ItadBundlesRefreshResult> FetchItadBundlesAsync(
        string itadId,
        SyncPhaseProbe probe,
        CancellationToken cancellationToken)
    {
        try
        {
            var bundles = await itadClient.GetBundlesAsync([itadId], cancellationToken);
            var contained = bundles
                .Where(bundle => bundle.AttributionComplete && bundle.MatchedItadIds.Contains(itadId, StringComparer.OrdinalIgnoreCase))
                .ToList();

            return ItadBundlesRefreshResult.Succeeded(contained);
        }
        catch (Exception exception) when (IsDegradableProviderFailure(exception, cancellationToken))
        {
            // Provider down, unparseable, timed out, or out of the shared budget: keep the persisted bundle
            // snapshot and leave BundlesRefreshedAt untouched so the next request retries.
            probe.Capture(exception);
            return ItadBundlesRefreshResult.Failed();
        }
    }

    /// <summary>
    /// Attributes using the full parser membership result, never the capped render tiers. An incomplete
    /// scan is deliberately not attributable: caller preserves its previous snapshot.
    /// </summary>
    /// <summary>
    /// DB-only phase: writes an outbound ITAD result onto the tracked entity. No provider call happens
    /// here. Returns the offers whose deletion this call scheduled (an authoritative no-match clears the
    /// ITAD snapshot); a degraded result schedules nothing.
    /// </summary>
    private IReadOnlyList<GameOffer> ApplyItadRefresh(SteamGame game, ItadRefreshResult refresh, DateTime observedAt)
    {
        // The lookup id is worth keeping even when the price call that followed it failed.
        if (refresh.ItadGameId is not null)
        {
            game.ItadGameId = refresh.ItadGameId;
        }

        if (refresh.Outcome == ProviderRefreshOutcome.Failed)
        {
            return [];
        }

        if (refresh.Outcome == ProviderRefreshOutcome.NoMatch)
        {
            // The previous snapshot is dropped rather than reported as fresh.
            return RemoveOffersBySource(game, ItadSource);
        }

        var offers = repository.GetTrack<GameOffer>();
        var returnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var deal in refresh.Deals)
        {
            if (!returnedKeys.Add(deal.ShopId))
            {
                continue;
            }

            ApplyDeal(GetOrCreateOffer(game, offers, ItadSource, deal.ShopId), deal, refresh.HistoryLowAll, refresh.Rate, observedAt);
        }

        // A successful response (even empty) is authoritative: drop ITAD offers no longer returned.
        return RemoveObsoleteOffers(game, ItadSource, returnedKeys);
    }

    /// <summary>
    /// DB-only phase: writes an outbound ITAD bundle result onto the tracked entity. No provider call
    /// happens here. The canonical bundle is keyed by (source, bundle_key) and shared between games,
    /// while the relation is per game. Returns the relations whose deletion this call scheduled, so the
    /// response can exclude them even before the change tracker reports the delete.
    /// </summary>
    private async Task<IReadOnlyList<ExternalBundleGame>> ApplyBundlesRefreshAsync(
        SteamGame game,
        ItadBundlesRefreshResult refresh,
        DateTime observedAt,
        CancellationToken cancellationToken)
    {
        var links = game.BundleLinks
            .Where(link => string.Equals(link.Source, ItadSource, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (refresh.Outcome == ProviderRefreshOutcome.NoMatch)
        {
            // No ITAD identity or no active bundles: the previous snapshot is dropped rather than kept as
            // if it were fresh. Only this game's ITAD relations are touched.
            RemoveBundleLinks(links);
            return links;
        }

        var linkByKey = new Dictionary<string, ExternalBundleGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            if (link.Bundle is { } related)
            {
                linkByKey.TryAdd(related.BundleKey, link);
            }
        }

        var canonical = new Dictionary<string, ExternalBundle>(StringComparer.OrdinalIgnoreCase);
        var returnedKeys = refresh.Bundles
            .Select(bundle => bundle.BundleKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (returnedKeys.Count > 0)
        {
            // Bundles already persisted for this source, whether or not they are related to this game.
            var persisted = await repository.GetTrack<ExternalBundle>()
                .Where(bundle => bundle.Source == ItadSource && returnedKeys.Contains(bundle.BundleKey))
                .ToListAsync(cancellationToken);
            foreach (var bundle in persisted)
            {
                canonical[bundle.BundleKey] = bundle;
            }
        }

        var returned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in refresh.Bundles)
        {
            if (!returned.Add(item.BundleKey))
            {
                continue;
            }

            if (!canonical.TryGetValue(item.BundleKey, out var bundle))
            {
                // Atomic claim closes the cross-game race in multi-instance deployments. ON CONFLICT
                // does not swallow a loser: reload below obtains the canonical tracked row.
                await repository.ExecuteSqlRawAsync(
                    "INSERT INTO external_bundles (source, bundle_key, title, observed_at) VALUES ({0}, {1}, {2}, {3}) ON CONFLICT (source, bundle_key) DO NOTHING",
                    ItadSource, item.BundleKey, item.Title, observedAt);
                bundle = await repository.GetTrack<ExternalBundle>()
                    .SingleAsync(existing => existing.Source == ItadSource && existing.BundleKey == item.BundleKey, cancellationToken);
                canonical[item.BundleKey] = bundle;
            }

            ApplyBundle(bundle, item, observedAt);

            if (linkByKey.TryGetValue(item.BundleKey, out var link))
            {
                link.ObservedAt = observedAt;
                continue;
            }

            // Atomic upsert closes the cross-instance race on the relation unique key. Never call Add:
            // the row may have been inserted by another instance between our snapshot read and now.
            await repository.ExecuteSqlRawAsync(
                "INSERT INTO external_bundle_games (external_bundle_id, steam_game_id, source, observed_at) VALUES ({0}, {1}, {2}, {3}) ON CONFLICT (external_bundle_id, steam_game_id) DO UPDATE SET source = EXCLUDED.source, observed_at = EXCLUDED.observed_at",
                bundle.ExternalBundleId, game.SteamGameId, ItadSource, observedAt);

            // Reload the canonical row into this DbContext. Querying the tracked set after the atomic
            // upsert avoids duplicate tracking and EF fixup attaches Bundle and the link to game.BundleLinks.
            var insertedLink = await repository.GetTrack<ExternalBundleGame>()
                .Include(existing => existing.Bundle)
                .SingleAsync(existing =>
                    existing.ExternalBundleId == bundle.ExternalBundleId &&
                    existing.SteamGameId == game.SteamGameId,
                    cancellationToken);
            linkByKey[item.BundleKey] = insertedLink;
            if (!game.BundleLinks.Contains(insertedLink))
            {
                game.BundleLinks.Add(insertedLink);
            }
        }

        // A successful response is authoritative: drop this game's ITAD relations no longer returned.
        var obsolete = links
            .Where(link => link.Bundle is null || !returned.Contains(link.Bundle.BundleKey))
            .ToList();
        RemoveBundleLinks(obsolete);
        return obsolete;
    }

    private static void ApplyBundle(ExternalBundle bundle, ItadBundle source, DateTime observedAt)
    {
        // Snapshot fields are replaced, never merged, so a provider change is reflected instead of leaving
        // a stale title or link behind. Both URLs are stored exactly as the provider sent them and the tier
        // list is sanitized into its display shape; no raw payload is kept.
        bundle.Title = source.Title;
        bundle.ShopId = source.ShopId;
        bundle.ShopName = source.ShopName;
        bundle.PageUrl = ExternalUrlForSource(ItadSource, source.PageUrl);
        bundle.DealUrl = ExternalUrlForSource(ItadSource, source.Url);
        bundle.Details = source.Details;
        bundle.PublishedAt = source.PublishedAt;
        bundle.ExpiresAt = source.ExpiresAt;
        bundle.ObservedAt = observedAt;
        bundle.TiersJson = SerializeTiers(MapTiers(source.Tiers));
    }

    /// <summary>
    /// Maps provider tiers to the sanitized persisted shape through <see cref="BundleTierMapper"/>: the
    /// item ITAD UUID and price are kept, both lists are capped, and no saving is stored as truth.
    /// </summary>
    private static IReadOnlyList<SteamGameBundleTier> MapTiers(IReadOnlyList<ItadBundleTier> tiers) =>
        BundleTierMapper.Map(tiers, MaxBundleTiers, MaxBundleTierGames);

    private static string? SerializeTiers(IReadOnlyList<SteamGameBundleTier> tiers) =>
        tiers.Count == 0 ? null : JsonSerializer.Serialize(tiers, BundleTierJsonOptions);

    /// <summary>
    /// Reads the persisted tier payload. It was written by <see cref="SerializeTiers"/>, so anything that
    /// does not parse (hand-edited row, foreign writer) degrades to "no tiers" instead of failing a read.
    /// </summary>
    private static IReadOnlyList<SteamGameBundleTier> DeserializeTiers(string? tiersJson)
    {
        if (string.IsNullOrWhiteSpace(tiersJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<SteamGameBundleTier>>(tiersJson, BundleTierJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void RemoveBundleLinks(IReadOnlyList<ExternalBundleGame> links)
    {
        if (links.Count == 0)
        {
            return;
        }

        var tracked = repository.GetTrack<ExternalBundleGame>();
        foreach (var link in links)
        {
            tracked.Remove(link);
        }
    }

    /// <summary>
    /// Deletes ITAD bundles left with no relation after the refresh. Scoped to <c>source = itad</c> and to
    /// bundles with no links at all: offers, other games' bundles and other sources are never touched.
    /// </summary>
    private async Task PurgeOrphanItadBundlesAsync(CancellationToken cancellationToken)
    {
        var orphans = await repository.GetTrack<ExternalBundle>()
            .Where(bundle => bundle.Source == ItadSource && !bundle.Links.Any())
            .ToListAsync(cancellationToken);
        if (orphans.Count == 0)
        {
            return;
        }

        var tracked = repository.GetTrack<ExternalBundle>();
        foreach (var orphan in orphans)
        {
            tracked.Remove(orphan);
        }

        await repository.SaveChangesAsync();
    }

    /// <summary>
    /// Outbound gg.deals phase. No transaction is open and nothing is written here; applying the result
    /// is <see cref="ApplyGgDealsRefresh"/>, a separate DB-only step.
    /// </summary>
    private async Task<GgDealsRefreshResult> FetchGgDealsRefreshAsync(
        int appId,
        SyncPhaseProbe probe,
        CancellationToken cancellationToken)
    {
        try
        {
            var prices = await ggDealsClient.GetPricesAsync([appId], cancellationToken);

            // No entry for this app id means gg.deals does not track the game; a payload without a
            // currency cannot be stored because the column is not nullable. Both are authoritative
            // answers, not failures. Otherwise a game gg.deals never matches would be asked for on every
            // single request, forever.
            if (!prices.TryGetValue(appId, out var price) || string.IsNullOrWhiteSpace(price.Currency))
            {
                // gg.deals does not track this app id: there is no entry to attribute a price to.
                probe.Explain(SyncDiagnosticReason.NoIdentity);
                return GgDealsRefreshResult.NoMatch();
            }

            // Read-only lookup of the persisted daily rate; this path performs no provider fetch.
            var rate = await fxRateService.GetLatestRateAsync(FxBaseCurrency, FxQuoteCurrency, cancellationToken);

            return GgDealsRefreshResult.Succeeded(price, rate);
        }
        catch (Exception exception) when (IsDegradableProviderFailure(exception, cancellationToken))
        {
            // Provider down, unparseable, timed out, or out of the shared budget: keep the persisted
            // snapshot and leave GgDealsRefreshedAt untouched so the next request retries.
            probe.Capture(exception);
            return GgDealsRefreshResult.Failed();
        }
    }

    /// <summary>
    /// DB-only phase: writes an outbound gg.deals result onto the tracked entity. The provider reports
    /// one current price per bucket (retail and keyshops) instead of a list of shops, so each bucket
    /// becomes one persisted row under a fixed offer key. Returns the offers whose deletion this call
    /// scheduled: an authoritative "not tracked by gg.deals" answer clears the previous snapshot.
    /// </summary>
    private IReadOnlyList<GameOffer> ApplyGgDealsRefresh(SteamGame game, GgDealsRefreshResult refresh, DateTime observedAt)
    {
        if (refresh.Outcome == ProviderRefreshOutcome.Failed)
        {
            return [];
        }

        if (refresh.Outcome == ProviderRefreshOutcome.NoMatch)
        {
            return RemoveOffersBySource(game, GgDealsSource);
        }

        var price = refresh.Price!;
        var offers = repository.GetTrack<GameOffer>();
        var returnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (offerKey, keyshop) in new[] { (GgDealsRetailOfferKey, false), (GgDealsKeyshopOfferKey, true) })
        {
            var currentPriceMinor = keyshop ? price.CurrentKeyshopsMinor : price.CurrentRetailMinor;
            if (currentPriceMinor is null)
            {
                // No price in this bucket: no row is created and any stale one is purged below.
                continue;
            }

            returnedKeys.Add(offerKey);
            ApplyGgDealsBucket(GetOrCreateOffer(game, offers, GgDealsSource, offerKey), price, keyshop, refresh.Rate, observedAt);
        }

        return RemoveObsoleteOffers(game, GgDealsSource, returnedKeys);
    }

    private static void ApplyDeal(
        GameOffer offer,
        ItadDeal deal,
        ItadAmount? historyLowAll,
        FxRate? rate,
        DateTime observedAt)
    {
        offer.ShopId = deal.ShopId;
        offer.ShopName = deal.ShopName;
        // Sin ternario: la consulta pide `shops=<allowlist oficial>`, así que **toda** oferta que llega por
        // aquí es de una tienda oficial — la lista de tiendas pedidas y la de tiendas oficiales son la
        // misma. Clasificar una oferta de ITAD no es una decisión de esta función.
        //
        // Consecuencia para quien vaya a tocar `ITAD__OfficialShopIds`: meter ahí una tienda no oficial la
        // etiqueta como oficial. El otro valor, `authorized`, sigue donde sí es cierto —el agregado de
        // gg.deals (`ApplyGgDealsPrice`), que suma tiendas oficiales y autorizadas sin decir cuál—; si algún
        // día se le piden a ITAD tiendas no oficiales, hay que volver a decidirlo aquí.
        offer.Classification = OfficialClassification;
        offer.DiscountPercent = deal.DiscountPercent;
        offer.DealUrl = ExternalUrlForSource(ItadSource, deal.DealUrl);
        offer.ObservedAt = observedAt;

        // historyLow.all is the provider-neutral lowest price ever seen. ItadAmount carries its own
        // currency; the deal's currency is only a fallback for a provider payload that omits it.
        if (historyLowAll?.AmountMinor is null)
        {
            offer.HistoryLowAllMinor = null;
            offer.HistoryLowCurrency = null;
        }
        else
        {
            offer.HistoryLowAllMinor = historyLowAll.AmountMinor;
            offer.HistoryLowCurrency = string.IsNullOrWhiteSpace(historyLowAll.Currency)
                ? deal.Currency.Trim().ToUpperInvariant()
                : historyLowAll.Currency.Trim().ToUpperInvariant();
        }

        // Snapshot fields are replaced, never merged, so a provider dropping a DRM or platform is
        // reflected instead of leaving a stale name behind.
        offer.DrmNames = [.. deal.DrmNames];
        offer.PlatformNames = [.. deal.PlatformNames];

        ApplyPricing(offer, deal.Currency, deal.RegularPriceMinor, deal.CurrentPriceMinor, rate);
    }

    /// <summary>
    /// ¿Se puede intentar el respaldo por título este ciclo? Solo si el proveedor de identidad respondió.
    ///
    /// ITAD es el que dice qué tiendas venden el juego y en qué enlace; el respaldo por título existe para el
    /// caso en que ITAD respondió y **no** anunció esa tienda. Con ITAD degradado ese silencio no significa
    /// nada, y buscar por nombre ahí sería inventar una identidad a partir de una avería ajena. Un ciclo sin
    /// refresco de ITAD (null) no es una avería: la identidad ya se habría reclamado en el ciclo anterior, así
    /// que reintentar es correcto.
    /// </summary>
    private static bool ItadIdentityIsTrustworthy(ItadRefreshResult? itadRefresh) =>
        itadRefresh?.Outcome != ProviderRefreshOutcome.Failed;

    /// <summary>
    /// Outbound Epic phase: identity resolution plus one store call. No transaction is open and nothing is
    /// written here. The store is looked up by the id already known for it; when there is none, the id is
    /// read out of the Epic deal link ITAD returned in this same cycle, and only as a last resort is the
    /// store's own search asked by title (<paramref name="allowTitleFallback"/>).
    /// </summary>
    private async Task<StoreRefreshResult> FetchEpicRefreshAsync(
        string? title,
        string? knownExternalId,
        IReadOnlyList<ItadDeal> itadDeals,
        bool allowTitleFallback,
        bool interactive,
        SyncPhaseProbe probe,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            // The store is searched by title: without one there is nothing to resolve, and that is an
            // authoritative no-match for this cycle rather than a failure to retry.
            probe.Explain(SyncDiagnosticReason.NoIdentity);
            return StoreRefreshResult.NoMatch();
        }

        try
        {
            var resolved = knownExternalId is not null
                ? new StoreLink(knownExternalId, null)
                : await ResolveStoreLinkFromItadAsync(
                    itadDeals,
                    ItadEpicShopId,
                    EpicStoreClient.ExtractSlug,
                    buildDealUrl: null,
                    interactive,
                    cancellationToken);

            if (resolved.ExternalId is null)
            {
                // No Epic identity from a link this cycle. El buscador por título es el único respaldo, y solo
                // si ITAD respondió: un slug adivinado es el precio de otro juego.
                if (!allowTitleFallback)
                {
                    probe.Explain(SyncDiagnosticReason.TitleFallbackDisabled);
                    return StoreRefreshResult.NoMatch();
                }

                var searched = await storePriceProvider.FindOfferByTitleAsync(title, cancellationToken);
                if (searched is null)
                {
                    probe.Explain(SyncDiagnosticReason.StoreNoOffer);
                    return StoreRefreshResult.NoMatch();
                }

                return StoreRefreshResult.Succeeded(searched);
            }

            var offer = await storePriceProvider.FindOfferAsync(title, resolved.ExternalId, cancellationToken);
            if (offer is null)
            {
                probe.Explain(SyncDiagnosticReason.StoreNoOffer);
                return StoreRefreshResult.NoMatch();
            }

            return StoreRefreshResult.Succeeded(offer);
        }
        catch (Exception exception) when (IsDegradableProviderFailure(exception, cancellationToken))
        {
            // Store down, bot challenge, unparseable, timed out, or out of the shared budget: keep the
            // persisted snapshot and leave EpicRefreshedAt untouched so the next request retries.
            probe.Capture(exception);
            return StoreRefreshResult.Failed();
        }
    }

    /// <summary>
    /// Outbound Microsoft phase: identity resolution plus one store call, on the same shape as the Epic one.
    /// The StoreId is already known when the library pass claimed one for this game; when it is not, it is
    /// read out of the Microsoft deal link ITAD returned in this same cycle. That second path is the whole
    /// reason this phase exists next to the library pass: the store sells the game in this market whether or
    /// not the user owns it on Xbox, and a library-driven pass can never price those.
    ///
    /// El tercer camino, el buscador por título, cubre lo que los dos anteriores no pueden: un juego que ITAD
    /// conoce pero del que **no** anunció la shop de Microsoft, o sea un juego que la tienda sí vende y que
    /// hasta ahora quedaba sin precio. Medido con <c>Floppy Knights</c> (appid 1057800): ITAD devolvía deals MX
    /// de 16 tiendas y ninguno era Microsoft, mientras el buscador lo encontraba a MXN 141.
    /// </summary>
    private async Task<StoreRefreshResult> FetchMicrosoftRefreshAsync(
        string? title,
        string? knownExternalId,
        IReadOnlyList<ItadDeal> itadDeals,
        bool allowTitleFallback,
        bool interactive,
        SyncPhaseProbe probe,
        CancellationToken cancellationToken)
    {
        try
        {
            // A stored id whose shape the catalog does not accept is not an identity: it is discarded and the
            // id is derived again. Never guessed, and never sent as a query that would answer nothing.
            var resolved = knownExternalId is not null && MicrosoftStoreClient.IsUsableId(knownExternalId)
                ? new StoreLink(knownExternalId, null)
                : await ResolveStoreLinkFromItadAsync(
                    itadDeals,
                    ItadMicrosoftShopId,
                    MicrosoftStoreClient.ExtractStoreId,
                    MicrosoftStoreClient.StorePageUrl,
                    interactive,
                    cancellationToken);

            if (resolved.ExternalId is null)
            {
                // No StoreId from a link this cycle. El buscador por título es el único respaldo, y solo si
                // ITAD respondió: un id adivinado es el precio de otro juego.
                if (!allowTitleFallback || string.IsNullOrWhiteSpace(title))
                {
                    probe.Explain(allowTitleFallback
                        ? SyncDiagnosticReason.NoIdentity
                        : SyncDiagnosticReason.TitleFallbackDisabled);
                    return StoreRefreshResult.NoMatch();
                }

                var searched = await microsoftStoreClient.FindOfferByTitleAsync(title, cancellationToken);
                if (searched is null)
                {
                    probe.Explain(SyncDiagnosticReason.StoreNoOffer);
                    return StoreRefreshResult.NoMatch();
                }

                return StoreRefreshResult.Succeeded(searched);
            }

            // The id is mandatory here, so the title is not part of the identity: the client never searches
            // by name and only uses it to describe the offer it already found.
            var offer = await microsoftStoreClient.FindOfferAsync(
                title ?? string.Empty,
                resolved.ExternalId,
                cancellationToken,
                resolved.StoreUrl);

            if (offer is null)
            {
                probe.Explain(SyncDiagnosticReason.StoreNoOffer);
                return StoreRefreshResult.NoMatch();
            }

            return StoreRefreshResult.Succeeded(offer);
        }
        catch (Exception exception) when (IsDegradableProviderFailure(exception, cancellationToken))
        {
            // Same contract as Epic: keep the persisted snapshot and leave MicrosoftRefreshedAt untouched
            // so the next request retries.
            probe.Capture(exception);
            return StoreRefreshResult.Failed();
        }
    }

    /// <summary>
    /// The store id ITAD's deal link resolves to, for one shop. The link is ITAD's affiliate redirector and
    /// never the store URL itself, so it is followed once and the id is read out of where it lands. The
    /// extractor decides the accepted shapes and returns null for anything else: an id that cannot be read
    /// is a missing identity, not a guess.
    /// </summary>
    private async Task<StoreLink> ResolveStoreLinkFromItadAsync(
        IReadOnlyList<ItadDeal> itadDeals,
        string itadShopId,
        Func<Uri, string?> extractId,
        Func<Uri, string>? buildDealUrl,
        bool interactive,
        CancellationToken cancellationToken)
    {
        var dealUrl = itadDeals
            .FirstOrDefault(deal => string.Equals(deal.ShopId, itadShopId, StringComparison.OrdinalIgnoreCase))
            ?.DealUrl;

        if (dealUrl is null)
        {
            return new StoreLink(null, null);
        }

        var finalUrl = await itadClient.ResolveDealUrlAsync(
            dealUrl,
            cancellationToken,
            interactive ? ItadRequestPriority.Interactive : ItadRequestPriority.Background);
        if (!Uri.TryCreate(finalUrl, UriKind.Absolute, out var storeUrl))
        {
            return new StoreLink(null, null);
        }

        var externalId = extractId(storeUrl);
        if (externalId is null)
        {
            // The extractor refused the URL, which means the store changed the shape of its links. Logged
            // because the only way to fix it is to see the URL, and without this line a missing id costs the
            // price silently. No id is guessed: a wrong store id is a price for another game.
            logger.LogWarning(
                "[store.refresh] Could not read a store id out of {Host} for ITAD shop {ShopId}.",
                storeUrl.Host,
                itadShopId);

            return new StoreLink(null, null);
        }

        return new StoreLink(externalId, buildDealUrl?.Invoke(storeUrl));
    }

    /// <summary>The external id a store already claimed for this canonical game, if any.</summary>
    private async Task<string?> FindExternalIdAsync(
        long? gameId,
        string namespaceName,
        CancellationToken cancellationToken) =>
        gameId is long canonicalGameId
            ? await repository.Get<GameExternalId>()
                .Where(id => id.GameId == canonicalGameId && id.NamespaceName == namespaceName)
                .Select(id => id.ExternalId)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

    /// <summary>
    /// Claims a direct store's id, then writes its price. The id is claimed first because an id that already
    /// belongs to another canonical game means the two disagree, and writing the price would describe a
    /// different game: the row is cleared instead of written.
    /// </summary>
    private async Task<IReadOnlyList<GameOffer>> ApplyClaimedStoreRefreshAsync(
        SteamGame game,
        string source,
        string namespaceName,
        StoreRefreshResult refresh,
        DateTime observedAt,
        CancellationToken cancellationToken)
    {
        var accepted = refresh.Offer is null ||
            await GameIdentityClaimer.TryClaimAsync(
                repository,
                game.GameId,
                namespaceName,
                refresh.Offer.ExternalId,
                cancellationToken);

        return ApplyStoreRefresh(
            game,
            source,
            accepted ? refresh : StoreRefreshResult.NoMatch(),
            observedAt);
    }

    /// <summary>
    /// DB-only phase: writes an outbound direct-store result onto the tracked entity. Every store sells one
    /// base offer per game, so the row is written under a fixed offer key and an authoritative no-match
    /// clears the previous snapshot of that store.
    /// </summary>
    private IReadOnlyList<GameOffer> ApplyStoreRefresh(
        SteamGame game,
        string source,
        StoreRefreshResult refresh,
        DateTime observedAt)
    {
        if (refresh.Outcome == ProviderRefreshOutcome.Failed)
        {
            return [];
        }

        if (refresh.Outcome == ProviderRefreshOutcome.NoMatch || refresh.Offer is null)
        {
            return RemoveOffersBySource(game, source);
        }

        var offers = repository.GetTrack<GameOffer>();
        // The canonical key is tried before inserting. A store price can already exist anchored only to the
        // game (source='microsoft' written by the library pass for a game that had no Steam row at the time)
        // and inserting a second row for the same (game_id, region, source, offer_key) would raise 23505.
        // Adopting that row instead both prevents the collision and gives this page the price it lacked.
        var row = FindCanonicalStoreOffer(offers, game, source) ??
            GetOrCreateOffer(game, offers, source, StoreOfferKey);

        if (row.SteamGameId is null)
        {
            row.SteamGameId = game.SteamGameId;
            game.Offers.Add(row);
        }

        ApplyStoreOffer(row, refresh.Offer, observedAt);

        // Only one key can be returned, so every other row of this store is dropped instead of lingering as
        // a second price for the same store.
        return RemoveObsoleteOffers(
            game,
            source,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StoreOfferKey });
    }

    /// <summary>
    /// The direct-store row of this game under its canonical key, tracked and ready to write. Null when the
    /// game has no canonical identity yet, in which case the Steam anchor is the only key there is.
    /// </summary>
    private GameOffer? FindCanonicalStoreOffer(DbSet<GameOffer> tracked, SteamGame game, string source) =>
        game.GameId is long gameId
            ? tracked.FirstOrDefault(existing =>
                existing.GameId == gameId &&
                existing.Region == Region &&
                existing.Source == source &&
                existing.OfferKey == StoreOfferKey)
            : null;

    /// <summary>
    /// Writes one direct store offer. Every field is replaced, never merged, so a store dropping its
    /// discount is reflected. Store prices are answered in the region's own currency and in minor units, so
    /// <see cref="ApplyPricing"/> classifies the row as regional and no FX rate is involved.
    /// </summary>
    private static void ApplyStoreOffer(GameOffer offer, StoreOffer store, DateTime observedAt)
    {
        offer.ShopId = store.ShopId;
        offer.ShopName = store.ShopName;
        offer.Classification = OfficialClassification;
        offer.DiscountPercent = store.DiscountPercent;
        offer.DealUrl = ExternalUrlForSource(store.Source, store.DealUrl);
        offer.ObservedAt = observedAt;

        // A direct store answer carries no provider-level historical low and no DRM/platform list, so the
        // previous values are cleared rather than left behind as if this call had reported them.
        offer.HistoryLowAllMinor = null;
        offer.HistoryLowCurrency = null;
        offer.DrmNames = [];
        offer.PlatformNames = [];

        ApplyPricing(offer, store.Currency, store.RegularPriceMinor, store.CurrentPriceMinor, null);
    }

    /// <summary>
    /// DB-only phase: writes one gg.deals bucket (retail or keyshops) onto its row. gg.deals reports a single current
    /// price per bucket and no base price or discount, so <see cref="GameOffer.OriginalRegularPriceMinor"/>
    /// and <see cref="GameOffer.DiscountPercent"/> stay null by design; its historical low maps to the
    /// provider-neutral history columns.
    /// </summary>
    private static void ApplyGgDealsBucket(
        GameOffer offer,
        GgDealsGamePrice price,
        bool keyshop,
        FxRate? rate,
        DateTime observedAt)
    {
        var currency = price.Currency.Trim().ToUpperInvariant();
        var historyLowMinor = keyshop ? price.HistoricalKeyshopsMinor : price.HistoricalRetailMinor;

        offer.ShopId = null;
        offer.ShopName = keyshop ? GgDealsKeyshopShopName : GgDealsRetailShopName;
        // The retail bucket is an aggregate over official and authorized stores and never identifies
        // which one, so it must not claim officiality; "authorized" is the closest truthful label and
        // the UI renders it without a badge.
        offer.Classification = keyshop ? KeyshopClassification : AuthorizedClassification;
        offer.DiscountPercent = null;
        offer.DealUrl = ExternalUrlForSource(GgDealsSource, price.Url);
        offer.ObservedAt = observedAt;

        // Snapshot fields are replaced, never merged; the provider reports neither DRM nor platforms.
        offer.DrmNames = [];
        offer.PlatformNames = [];

        if (historyLowMinor is null)
        {
            offer.HistoryLowAllMinor = null;
            offer.HistoryLowCurrency = null;
        }
        else
        {
            offer.HistoryLowAllMinor = historyLowMinor;
            offer.HistoryLowCurrency = currency;
        }

        ApplyPricing(
            offer,
            currency,
            regularPriceMinor: null,
            currentPriceMinor: keyshop ? price.CurrentKeyshopsMinor : price.CurrentRetailMinor,
            rate);
    }

    /// <summary>
    /// Pricing columns shared by every provider: the original currency, the pricing type and the derived
    /// MXN value with its FX metadata. Amounts stay in integer minor units; only the rate is decimal.
    /// </summary>
    private static void ApplyPricing(
        GameOffer offer,
        string currency,
        int? regularPriceMinor,
        int? currentPriceMinor,
        FxRate? rate)
    {
        var normalized = currency.Trim().ToUpperInvariant();

        offer.OriginalCurrency = normalized;
        // Written here rather than by each caller: applying pricing without persisting the original
        // amount is precisely how a provider ends up silently losing its price.
        offer.OriginalRegularPriceMinor = regularPriceMinor;
        offer.OriginalCurrentPriceMinor = currentPriceMinor;
        // Derived values are recomputed on every refresh; a stale conversion is never carried forward.
        offer.MxnRegularPriceMinor = null;
        offer.MxnCurrentPriceMinor = null;
        offer.FxRate = null;
        offer.FxRateDate = null;
        offer.FxSource = null;

        if (string.Equals(normalized, MxnCurrency, StringComparison.Ordinal))
        {
            offer.MxnRegularPriceMinor = regularPriceMinor;
            offer.MxnCurrentPriceMinor = currentPriceMinor;
            offer.PricingType = RegionalPricing;
            return;
        }

        if (string.Equals(normalized, FxBaseCurrency, StringComparison.Ordinal) && rate is not null)
        {
            offer.MxnRegularPriceMinor = ConvertMinor(regularPriceMinor, rate.Rate);
            offer.MxnCurrentPriceMinor = ConvertMinor(currentPriceMinor, rate.Rate);
            offer.FxRate = rate.Rate;
            offer.FxRateDate = rate.RateDate;
            offer.FxSource = rate.Source;
            offer.PricingType = FxEstimatePricing;
            return;
        }

        offer.PricingType = UnconvertedPricing;
    }

    private static int? ConvertMinor(int? minor, decimal rate)
    {
        if (minor is null)
        {
            return null;
        }

        // Result stays decimal until the range check, so an outsized rate/product cannot overflow int.
        var converted = Math.Round(minor.Value * rate, MidpointRounding.AwayFromZero);
        return converted < int.MinValue || converted > int.MaxValue
            ? null
            : (int)converted;
    }

    private static string? ExternalUrlForSource(string source, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var host = uri.Host;
        var allowed = source switch
        {
            // ITAD hands out its own affiliate redirector (`itad.link`) for the offers it does not have a
            // store URL for. Keeping only isthereanydeal.com drops that link while the price still renders,
            // so the row shows a price the user cannot follow. Only the exact redirector host accepted by
            // ItadClient.TryReadRedirectorUrl is added here (no subdomains, no look-alikes): the
            // isthereanydeal.com page URLs keep working and HTTPS is still enforced above, so the policy
            // stays in sync with the one that decides what ITAD links may be followed.
            ItadSource => IsAllowedHost(host, "isthereanydeal.com") ||
                string.Equals(host, "itad.link", StringComparison.OrdinalIgnoreCase),
            GgDealsSource => IsAllowedHost(host, "gg.deals"),
            EpicSource => IsAllowedHost(host, "epicgames.com"),
            MicrosoftSource => IsAllowedHost(host, "microsoft.com") || IsAllowedHost(host, "xbox.com"),
            _ => false
        };

        return allowed ? value : null;
    }

    private static bool IsAllowedHost(string host, string domain) =>
        string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);

    private static SteamGameOffer ToOfferModel(GameOffer offer) =>
        new(
            offer.Source,
            offer.OfferKey,
            offer.ShopId,
            offer.ShopName,
            offer.Classification,
            offer.OriginalCurrency,
            offer.OriginalRegularPriceMinor,
            offer.OriginalCurrentPriceMinor,
            offer.MxnRegularPriceMinor,
            offer.MxnCurrentPriceMinor,
            offer.FxRate,
            offer.FxRateDate,
            offer.FxSource,
            offer.PricingType,
            offer.DiscountPercent,
            ExternalUrlForSource(offer.Source, offer.DealUrl),
            offer.ObservedAt,
            offer.DrmNames ?? [],
            offer.PlatformNames ?? [],
            offer.HistoryLowAllMinor,
            offer.HistoryLowCurrency);

    private static SteamGameBundle ToBundleModel(ExternalBundleGame link, FxRate? fxRate, bool bundlesStale)
    {
        var bundle = link.Bundle!;
        return new(
            link.Source,
            bundle.BundleKey,
            bundle.Title,
            bundle.ShopId,
            bundle.ShopName,
            ExternalUrlForSource(link.Source, bundle.PageUrl),
            ExternalUrlForSource(link.Source, bundle.DealUrl),
            bundle.Details,
            bundle.PublishedAt,
            bundle.ExpiresAt,
            bundle.ObservedAt,
            DeserializeTiers(bundle.TiersJson)
                .Select(tier => DeriveTierComparison(tier, fxRate, bundlesStale))
                .ToList());
    }

    /// <summary>
    /// Honest comparison of one tier against the current ITAD prices of its own items. Comparability rules:
    /// every eligible item has a current ITAD price and all of them (tier included) share one currency, so
    /// the total and the savings are never a mixed-currency fabrication. The result is derived here, from
    /// persisted data, and never stored: it is not truth, it is a reading.
    /// </summary>
    private static SteamGameBundleTier DeriveTierComparison(SteamGameBundleTier tier, FxRate? fxRate, bool bundlesStale)
    {
        // A stale snapshot cannot publish a savings figure at all, whatever the tier's own data says: the
        // numbers underneath may no longer be in force. The bundle is still shown.
        if (bundlesStale)
        {
            return TierWithoutSavings(tier, StaleSnapshotReason);
        }

        if (!tier.ItemsComplete)
        {
            return TierWithoutSavings(tier, IncompleteItemsReason);
        }

        if (tier.Addon)
        {
            return TierWithoutSavings(tier, AddonReason);
        }

        if (tier.PriceMinor is null || tier.Currency is null)
        {
            return TierWithoutSavings(tier, NoTierPriceReason);
        }

        // Only comparable items take part: a bundle can legitimately contain DLC or packages, they are
        // displayed anyway but they are not games with a comparable standalone price.
        var eligible = tier.Games
            .Where(game => string.Equals(game.Type, ComparableItemType, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (eligible.Count == 0)
        {
            return TierWithoutSavings(tier, NotComparableReason);
        }

        if (eligible.Any(game => game.PriceMinor is null || game.PriceCurrency is null))
        {
            return TierWithoutSavings(tier, UnpricedItemReason);
        }

        var currencies = eligible
            .Select(game => game.PriceCurrency!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (currencies.Count != 1 || !string.Equals(currencies[0], tier.Currency, StringComparison.Ordinal))
        {
            return TierWithoutSavings(tier, CurrencyMismatchReason);
        }

        var individualTotalMinor = eligible.Sum(game => game.PriceMinor!.Value);
        var savingsMinor = individualTotalMinor - tier.PriceMinor.Value;
        var savingsPercent = individualTotalMinor > 0
            ? (int?)Math.Round(savingsMinor * 100m / individualTotalMinor, MidpointRounding.AwayFromZero)
            : null;

        var comparable = tier with
        {
            Status = ComparableStatus,
            Reason = null,
            IndividualTotalMinor = individualTotalMinor,
            SavingsMinor = savingsMinor,
            SavingsPercent = savingsPercent
        };

        // FX estimate is optional and exactly one: a USD tier may be converted with the day's rate. Any
        // other currency is shown unconverted and labelled, never implied.
        if (string.Equals(tier.Currency, FxBaseCurrency, StringComparison.Ordinal) && fxRate is not null)
        {
            return comparable with
            {
                FxRate = fxRate.Rate,
                FxRateDate = fxRate.RateDate,
                FxSource = fxRate.Source,
                PricingType = FxEstimatePricing,
                MxnIndividualTotalMinor = ConvertMinor(individualTotalMinor, fxRate.Rate),
                MxnSavingsMinor = ConvertMinor(savingsMinor, fxRate.Rate)
            };
        }

        return comparable;
    }

    /// <summary>
    /// A tier without a complete, comparable comparison is shown with its published price and the short
    /// reason, and carries no savings figure at all.
    /// </summary>
    private static SteamGameBundleTier TierWithoutSavings(SteamGameBundleTier tier, string reason) =>
        tier with { Status = NoSavingStatus, Reason = reason };

    /// <summary>
    /// True when the persisted row actually holds a Steam detail snapshot. <see cref="SearchAsync"/> also
    /// writes steam_games rows (name/type/artwork only), so age alone is not enough: serving one of those
    /// from the cache would return a detail page without a price. Such a row always re-fetches Steam.
    /// </summary>
    private static bool HoldsSteamDetails(SteamGame game) =>
        game.IsFree ||
        game.Currency is not null ||
        game.CurrentPriceMinor is not null ||
        game.InitialPriceMinor is not null ||
        game.OffersRefreshedAt is not null;

    /// <summary>
    /// The <see cref="HoldsSteamDetails(SteamGame)"/> criteria applied to a fresh Steam payload (the row
    /// carries no provider timestamp yet): a snapshot with no price, currency or free flag is not a detail
    /// snapshot and is not worth persisting.
    /// </summary>
    private static bool HoldsSteamDetails(SteamGameDetails details) =>
        details.IsFree ||
        details.Currency is not null ||
        details.CurrentPriceMinor is not null ||
        details.InitialPriceMinor is not null;

    /// <summary>
    /// Newest provider refresh timestamp, used by the search/suggestion results. Null only when neither
    /// ITAD nor gg.deals has ever answered for the row.
    /// </summary>
    private static DateTime? LatestRefresh(DateTime? offersRefreshedAt, DateTime? ggDealsRefreshedAt)
    {
        if (offersRefreshedAt is null)
        {
            return ggDealsRefreshedAt;
        }

        return ggDealsRefreshedAt is null || offersRefreshedAt > ggDealsRefreshedAt
            ? offersRefreshedAt
            : ggDealsRefreshedAt;
    }

    /// <summary>
    /// Maps the cached row to the response base for a GET served from PostgreSQL. Offer prices, image,
    /// lowest price and provider timestamps are supplied by the caller's <c>with</c> expression from the
    /// tracked entity; only the Steam scalar snapshot is taken from here.
    /// </summary>
    private static SteamGameDetails ToPersistedDetails(SteamGame game) =>
        new(
            game.AppId,
            game.Name,
            game.Type,
            game.IsFree,
            game.Currency,
            game.InitialPriceMinor,
            game.CurrentPriceMinor,
            game.DiscountPercent,
            game.Region,
            game.ObservedAt,
            Publishers: game.Publishers ?? [],
            ItadGameId: game.ItadGameId);

    private static SteamGameDetails ToDetails(
        SteamGame game,
        DateTime refreshWindowStart,
        DateTime now,
        FxRate? bundleFxRate)
    {
        var offersStale = game.Offers.Count > 0 &&
            (game.OffersRefreshedAt is null || game.OffersRefreshedAt.Value < refreshWindowStart);
        var ggDealsStale = game.Offers.Any(offer =>
                string.Equals(offer.Source, GgDealsSource, StringComparison.OrdinalIgnoreCase)) &&
            (game.GgDealsRefreshedAt is null || game.GgDealsRefreshedAt.Value < refreshWindowStart);
        var bundlesStale = game.BundleLinks.Any(link =>
                string.Equals(link.Source, ItadSource, StringComparison.OrdinalIgnoreCase)) &&
            (game.BundlesRefreshedAt is null || game.BundlesRefreshedAt.Value < refreshWindowStart);

        return ToPersistedDetails(game) with
        {
            ImageUrl = game.ImageUrl,
            LowestPriceMinor = game.LowestPriceMinor,
            LowestPriceAt = game.LowestPriceAt,
            Offers = game.Offers
                .OrderBy(offer => offer.ShopName, StringComparer.OrdinalIgnoreCase)
                .Select(ToOfferModel)
                .ToList(),
            OffersRefreshedAt = game.OffersRefreshedAt,
            OffersStale = offersStale,
            GgDealsRefreshedAt = game.GgDealsRefreshedAt,
            GgDealsStale = ggDealsStale,
            EpicRefreshedAt = game.EpicRefreshedAt,
            MicrosoftRefreshedAt = game.MicrosoftRefreshedAt,
            Bundles = game.BundleLinks
                .Where(link => link.Bundle is not null &&
                    (link.Bundle.ExpiresAt is null || link.Bundle.ExpiresAt.Value > now))
                .OrderBy(link => link.Bundle!.ExpiresAt ?? DateTime.MaxValue)
                .ThenBy(link => link.Bundle!.Title, StringComparer.OrdinalIgnoreCase)
                .Select(link => ToBundleModel(link, bundleFxRate, bundlesStale))
                .ToList(),
            BundlesRefreshedAt = game.BundlesRefreshedAt,
            BundlesStale = bundlesStale
        };
    }

    private static string NormalizeQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Search query is required.", nameof(query));
        }

        var normalized = query.Trim();
        if (normalized.Length > 100)
        {
            throw new ArgumentException("Search query cannot exceed 100 characters.", nameof(query));
        }

        return normalized;
    }
}
