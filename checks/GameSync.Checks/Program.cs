using Deals.BusinessLogic.Services;

ExternalUrlChecks.Run();
await GovernorChecks.RunAsync();

var now = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
var fresh = now;
var stale = now.AddDays(-8);
void Check(bool value, string name)
{
    if (!value) throw new Exception(name);
}
// The configured windows the host builds from each provider section. The policy takes them as one value per
// provider instead of one shared number, so a provider's cadence can never be inherited from another one.
var configured = ProviderFreshnessSettings.Default;
GameRefreshPlan Plan(GameRefreshMode mode, DateTime? itad, DateTime? gg, DateTime? epic,
    DateTime? ms, bool epicIdentity = true, bool msIdentity = true, bool snapshot = true) =>
    GameRefreshPolicy.Create(mode, now, configured, snapshot, true, fresh,
        true, itad, gg, epic, ms, epicIdentity, msIdentity);

Check(Plan(GameRefreshMode.BackgroundProviders, fresh, fresh, fresh, fresh).Steps.Count == 0, "fresh skips all");
var all = Plan(GameRefreshMode.BackgroundProviders, stale, stale, stale, stale);
Check(!all.NeedsSteam && all.Steps.SequenceEqual(new[] { "itad", "ggdeals", "epic", "microsoft" }), "Steam-free ordered providers");
Check(Plan(GameRefreshMode.SteamOnly, stale, stale, stale, stale).Steps.Count == 0, "GET Steam only");
Check(Plan(GameRefreshMode.Full, fresh, fresh, fresh, fresh).NeedsSteam, "force refresh Steam");
Check(Plan(GameRefreshMode.Full, fresh, fresh, fresh, fresh).Steps.SequenceEqual(all.Steps), "Full forces every fresh provider");
Check(!Plan(GameRefreshMode.BackgroundProviders, stale, stale, stale, stale, snapshot: false).CanRun, "absent snapshot rejected");
var identity = Plan(GameRefreshMode.BackgroundProviders, fresh, fresh, stale, fresh, epicIdentity: false);
Check(identity.FetchItad && !identity.RefreshItadPrices && identity.RefreshEpic && !identity.RefreshMicrosoft,
    "identity prerequisite must not refresh fresh prices");
Check(!Plan(GameRefreshMode.BackgroundProviders, fresh, fresh, fresh, fresh, false, false).FetchItad,
    "missing identity alone does not trigger ITAD");
Check(Plan(GameRefreshMode.BackgroundProviders, fresh, stale, fresh, fresh).Steps.SequenceEqual(new[] { "ggdeals" }), "independent gg gate");
Check(Plan(GameRefreshMode.BackgroundProviders, stale, fresh, fresh, fresh).Steps.SequenceEqual(new[] { "itad" }), "independent ITAD gate");
Check(Plan(GameRefreshMode.BackgroundProviders, fresh, fresh, fresh, stale).Steps.SequenceEqual(new[] { "microsoft" }), "independent MS gate");
var expiredSteam = GameRefreshPolicy.Create(GameRefreshMode.SteamOnly, now, configured,
    true, true, now.AddHours(-2), true, fresh, fresh, fresh, fresh, true, true);
Check(expiredSteam.NeedsSteam, "Steam 1h TTL");
Check(!Plan(GameRefreshMode.SteamOnly, fresh, fresh, fresh, fresh).NeedsSteam, "fresh Steam cache");
var noncomparableFull = GameRefreshPolicy.Create(GameRefreshMode.Full, now, configured,
    true, true, fresh, false, fresh, fresh, fresh, fresh, true, true);
Check(noncomparableFull.Steps.SequenceEqual(all.Steps), "Full noncomparable clears snapshots via no-match");

// --- The freshness window (spec S2: per provider, in hours; S4: 24 h everywhere) ---------------------------
// One window per provider, default 24 h, and the batch's documented default is the same number the monitor
// buckets with. 24 is a default, not a ceiling: the batch accepts any chosen window inside 1..720 h.
Check(ProviderFreshnessSettings.DefaultHours == 24, "the documented provider window is 24 h");
Check(configured.SteamHours == 24 && configured.ItadHours == 24 && configured.GgDealsHours == 24 &&
    configured.EpicHours == 24 && configured.MicrosoftHours == 24,
    "every provider section starts at the same 24 h");
const int batchHours = GameRefreshPolicy.StalePriceBatchHours;
Check(batchHours == 24, "24 h is the documented default window of the batch");
Check(GameRefreshPolicy.MinimumStalePriceBatchTtl == TimeSpan.FromHours(1),
    "the batch accepts a chosen window from 1 h");
Check(GameRefreshPolicy.MaximumStalePriceBatchTtl == TimeSpan.FromHours(720),
    "the batch accepts a chosen window up to 720 h");

var fiveDaysAgo = now.AddDays(-5);
GameRefreshPlan Batch(DateTime? itad, DateTime? gg, DateTime? epic, DateTime? ms,
        bool epicIdentity = true, bool msIdentity = true, bool snapshot = true) =>
    GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(batchHours),
        snapshot, true, fresh, true, itad, gg, epic, ms, epicIdentity, msIdentity);

var batchStale = Batch(fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo);
Check(batchStale.CanRun, "the batch runs on a stored snapshot");
Check(!batchStale.NeedsSteam, "the batch never requests Steam details");
Check(batchStale.Steps.SequenceEqual(new[] { "itad", "ggdeals", "epic", "microsoft" }),
    "a five-day-old provider is due for the 24h batch");

// The same five-day-old stamp under the CONFIGURED window: 120 h is older than the 24 h every provider starts
// at, so the background pass now asks too. The monitors' day is the gates' day.
Check(Plan(GameRefreshMode.BackgroundProviders, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo).Steps.Count == 4,
    "a five-day-old provider is due under the configured 24 h window");
Check(!Batch(now.AddHours(-2), now.AddHours(-2), now.AddHours(-2), now.AddHours(-2)).Steps.Any(),
    "a provider consulted two hours ago stays skipped by the batch");
Check(Batch(null, null, null, null).Steps.Count == 4, "missing stamps are due in the batch");
Check(Batch(now.AddDays(-1), null, now.AddDays(-1), now.AddDays(-1)).Steps.SequenceEqual(new[] { "ggdeals" }),
    "the batch gates every provider independently");
Check(!Batch(fiveDaysAgo, fresh, fiveDaysAgo, fresh).NeedsSteam, "the batch never forces a Steam refresh");
Check(!Batch(fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo).RefreshItadPrices == false,
    "a stale ITAD snapshot is repriced by the batch");
Check(!Batch(fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, snapshot: false).CanRun,
    "the batch refuses a game with no snapshot");
var batchIdentity = Batch(fresh, fresh, fresh, fiveDaysAgo, msIdentity: false);
Check(batchIdentity.FetchItad && !batchIdentity.RefreshItadPrices && batchIdentity.RefreshMicrosoft,
    "the batch keeps the identity-before-direct-store rule");

// The window is a bounded CHOICE (spec S2/S3: 1..720 h). 7 days = 168 h is a legitimate choice now, not an
// inherited TTL; what the guard refuses is anything outside the documented bounds. The batch still never reads
// any provider's configured hours itself — it only ever receives the explicit window.
GameRefreshPlan Windowed(int hours) =>
    GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(hours),
        true, true, fresh, true, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, true, true);

Check(Windowed(24).Steps.Count == 4, "a 24 h chosen window makes a five-day-old provider due");
Check(Windowed(72).Steps.Count == 4, "a 72 h chosen window makes a five-day-old provider due");
Check(Windowed(168).Steps.Count == 0, "a 168 h chosen window keeps the same provider fresh");
Check(Windowed(720).Steps.Count == 0, "720 h is the widest window and it is accepted");
Check(Windowed(1).Steps.Count == 4, "1 h is the narrowest window and it is accepted");

// --- One window per provider (spec S2: «ventana por proveedor en horas para que igual quede configurable») -----
// The same stamp age is stale for a provider configured at 24 h and fresh for one configured at 168 h. Nothing
// is shared: each phase reads its own hours, so raising one provider's window never widens another's.
var twoDaysAgo = now.AddHours(-48);
GameRefreshPlan Mixed(ProviderFreshnessSettings windows) =>
    GameRefreshPolicy.Create(GameRefreshMode.BackgroundProviders, now, windows,
        true, true, fresh, true, twoDaysAgo, twoDaysAgo, twoDaysAgo, twoDaysAgo, true, true);

Check(string.Join(",", Mixed(ProviderFreshnessSettings.AllHours(24)).Steps) == "itad,ggdeals,epic,microsoft",
    "48 h is stale when every provider is configured at 24 h");
Check(Mixed(ProviderFreshnessSettings.AllHours(168)).Steps.Count == 0,
    "the same 48 h is fresh when every provider is configured at 168 h");
Check(Mixed(new ProviderFreshnessSettings(24, 24, 168, 168, 168)).Steps.SequenceEqual(new[] { "itad" }),
    "ITAD at 24 h is due while gg.deals, Epic and Microsoft at 168 h are fresh");
Check(Mixed(new ProviderFreshnessSettings(24, 168, 24, 168, 168)).Steps.SequenceEqual(new[] { "ggdeals" }),
    "gg.deals at 24 h is due while ITAD at 168 h is fresh: no window is inherited from a neighbour");
Check(Mixed(new ProviderFreshnessSettings(24, 168, 168, 24, 168)).Steps.SequenceEqual(new[] { "epic" }),
    "Epic reads its own hours");
Check(Mixed(new ProviderFreshnessSettings(24, 168, 168, 168, 24)).Steps.SequenceEqual(new[] { "microsoft" }),
    "Microsoft reads its own hours");
var mixedIdentity = GameRefreshPolicy.Create(GameRefreshMode.BackgroundProviders, now,
    new ProviderFreshnessSettings(24, 168, 168, 24, 168), true, true, fresh, true,
    twoDaysAgo, twoDaysAgo, twoDaysAgo, twoDaysAgo, hasEpicIdentity: false, hasMicrosoftIdentity: true);
Check(mixedIdentity.FetchItad && !mixedIdentity.RefreshItadPrices && mixedIdentity.RefreshEpic,
    "the identity prerequisite follows ITAD's own window, not the store's");

// A window outside 1..720 h is refused where it is built, so no phase can be gated by a number nobody chose.
foreach (var hours in new[] { 0, -1, 721 })
{
    var rejected = false;
    try
    {
        ProviderFreshnessSettings.AllHours(hours);
    }
    catch (ArgumentOutOfRangeException)
    {
        rejected = true;
    }

    Check(rejected, $"a provider window of {hours} h is refused instead of being coerced");
}

foreach (var hours in new[] { 1, 24, 720 })
{
    Check(ProviderFreshnessSettings.AllHours(hours).EpicHours == hours,
        $"{hours} h is a valid provider window");
}

// The same Steam snapshot is inside or outside the window depending on the chosen hours, which is the whole point
// of propagating the choice instead of keeping a hidden 72 h guard per game.
GameRefreshPlan SteamWindow(int hours) =>
    GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(hours),
        true, true, now.AddHours(-100), true, fresh, fresh, fresh, fresh, true, true);
Check(SteamWindow(24).NeedsSteam, "a 100 h old Steam price is due for a 24 h window");
Check(SteamWindow(72).NeedsSteam, "a 100 h old Steam price is due for a 72 h window");
Check(!SteamWindow(168).NeedsSteam, "the same Steam price is already inside a 168 h window");

// The Steam direct snapshot is a price too: a game whose Steam price is five days old and whose provider
// stamps are all fresh must still be repriced by the batch, or "pending prices" would silently mean "external
// prices only" and the wishlist day could never be cleared.
var freshStamps = (DateTime?)now.AddHours(-1);
var steamOnly = GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(24),
    true, true, now.AddDays(-5), true, freshStamps, freshStamps, freshStamps, freshStamps, true, true);
Check(steamOnly.NeedsSteam, "the batch reprices a Steam direct price older than 24 h");
Check(steamOnly.Steps.Count == 0, "and does not force the providers that are still fresh");

var steamFresh = GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(24),
    true, true, now.AddHours(-2), true, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, fiveDaysAgo, true, true);
Check(!steamFresh.NeedsSteam, "a Steam price inside the window is not re-requested");
Check(steamFresh.Steps.Count == 4, "while the stale providers still are");

// The Steam phase is a window, not a force: Full still forces it, SteamOnly keeps its 1 h cache, and the
// background mode never requests Steam at all.
Check(GameRefreshPolicy.Create(GameRefreshMode.Full, now, configured,
    true, true, now.AddMinutes(-5), true, fresh, fresh, fresh, fresh, true, true).NeedsSteam,
    "Full still forces Steam");
Check(!GameRefreshPolicy.Create(GameRefreshMode.BackgroundProviders, now, configured,
    true, true, now.AddDays(-30), true, stale, stale, stale, stale, true, true).NeedsSteam,
    "the background mode still never requests Steam");
Check(!GameRefreshPolicy.Create(GameRefreshMode.SteamOnly, now, configured,
    true, true, now.AddMinutes(-30), true, fresh, fresh, fresh, fresh, true, true).NeedsSteam,
    "SteamOnly keeps its 1 h cache window");

// An incomplete (legacy) snapshot can still be repaired by the Steam phase, and a game with no snapshot at
// all is refused rather than attempted.
var incomplete = GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(24),
    true, false, now.AddDays(-10), true, freshStamps, freshStamps, freshStamps, freshStamps, true, true);
Check(incomplete.CanRun, "an incomplete snapshot is still repairable");
Check(incomplete.NeedsSteam, "because Steam details are what it is missing");
Check(!GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(24),
    false, false, default, true, freshStamps, freshStamps, freshStamps, freshStamps, true, true).CanRun,
    "a game with no snapshot is refused");

// A future consultation stamp is corrupt evidence. The batch treats it as due (otherwise the game would be
// selected by the SQL gate and then do nothing, forever, because the policy would never consider it due).
Check(GameRefreshPolicy.Create(GameRefreshMode.StalePriceBatch, now, ProviderFreshnessSettings.AllHours(24),
    true, true, now.AddHours(-1), true, now.AddHours(3), fresh, fresh, fresh, true, true).FetchItad,
    "the batch treats a future stamp as due");
Check(!Plan(GameRefreshMode.BackgroundProviders, now.AddHours(3), fresh, fresh, fresh).FetchItad,
    "the background mode keeps ignoring a future stamp exactly as before");

Console.WriteLine("PASS: staged refresh policy checks");
