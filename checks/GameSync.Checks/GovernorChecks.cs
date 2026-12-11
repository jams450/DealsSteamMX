using System.Net;
using System.Net.Http.Headers;
using Deals.API;
using Deals.BusinessLogic.Interfaces;
using Deals.BusinessLogic.Services;

internal static class GovernorChecks
{
    public static async Task RunAsync()
    {
        static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
        static async Task Cancelled(Task task)
        {
            try { await task; throw new Exception("expected cancellation"); }
            catch (OperationCanceledException) { }
        }
        // Provider-section defaults (spec S1: one budget per provider, in that provider's own section). These
        // numbers are the ones this work moved out of JobBudgets, so a future edit that changes a default has to
        // change the check on purpose instead of silently re-pacing a provider.
        Check(new ItadOptions().RateLimit == 180, "ITAD section default is 180/min");
        Check(new GgDealsOptions().RateLimit == 90, "GgDeals section default is 90/min");
        Check(new EpicOptions().RateLimit == 30, "Epic section default is 30/min");
        Check(new MicrosoftOptions().RateLimit == 30, "Microsoft section default is 30/min");
        Check(new SteamOptions().RateLimit == 60, "Steam section default is 60/min");
        Check(new ItadOptions().FreshnessHours == 24 && new GgDealsOptions().FreshnessHours == 24 &&
              new EpicOptions().FreshnessHours == 24 && new MicrosoftOptions().FreshnessHours == 24 &&
              new SteamOptions().FreshnessHours == 24,
            "every provider freshness window defaults to 24 h");
        Check(new ItadOptions().RateLimitBurst <= new ItadOptions().RateLimit &&
              new GgDealsOptions().RateLimitBurst <= new GgDealsOptions().RateLimit,
            "ITAD and GgDeals bursts stay within their own rate limit");
        // ITAD's hour window has to be a real budget, not a documented one (the defect this pins): with the minute
        // window wide open (1000/min) and only two admissions per hour, the third attempt must wait. Before
        // ITAD:RateLimitPerHour reached the governor the hour window did not exist, so that third attempt was
        // admitted immediately.
        using var hourlyItad = new ItadRequestGovernor(
            requestsPerMinute: 1000, requestsPerHour: 2, maxBurst: 1000, minDelayMilliseconds: 0);
        using (await hourlyItad.AcquireAsync(ItadRequestPriority.Interactive, default)) { }
        using (await hourlyItad.AcquireAsync(ItadRequestPriority.Background, default)) { }
        using var hourCancel = new CancellationTokenSource(40);
        var hourBlocked = hourlyItad.AcquireAsync(ItadRequestPriority.Interactive, hourCancel.Token).AsTask();
        Check(!hourBlocked.IsCompleted,
            "ITAD hour window binds: the third admission waits although the minute window allows 1000");
        await Cancelled(hourBlocked);

        using var epic = new EpicRequestGovernor(30, 600, 0);
        using var ms = new MicrosoftRequestGovernor(30, 600, 0);
        using (var lease = await epic.AcquireAsync(default))
        {
            using var cancel = new CancellationTokenSource(40);
            var waiting = epic.AcquireAsync(cancel.Token).AsTask();
            using var independent = await ms.AcquireAsync(default);
            Check(!waiting.IsCompleted, "same provider serialized, other provider independent");
            await Cancelled(waiting);
        }
        // Steam is a provider of its own: its budget serializes Steam attempts and never Epic's or Microsoft's,
        // which is the whole reason a pass that prices Steam and then reads the wishlist shares one governor
        // instead of borrowing another provider's pace.
        using var steam = new SteamRequestGovernor(60, 600, 0);
        using (var steamLease = await steam.AcquireAsync(default))
        {
            using var steamCancel = new CancellationTokenSource(40);
            var steamWaiting = steam.AcquireAsync(steamCancel.Token).AsTask();
            using var epicLease = await epic.AcquireAsync(default);
            using var msLease = await ms.AcquireAsync(default);
            Check(!steamWaiting.IsCompleted, "Steam serialized, Epic and Microsoft independent");
            await Cancelled(steamWaiting);
        }
        // One lease per HTTP attempt, in both Steam clients, over one shared budget: with a single admission
        // left, the store search spends it and the wishlist attempt waits instead of reaching the handler.
        static HttpResponseMessage SteamRespond(HttpRequestMessage request)
        {
            var body = request.RequestUri!.AbsolutePath.Contains("storesearch", StringComparison.Ordinal)
                ? "{\"items\":[]}"
                : "{\"response\":{}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
        using var steamHandler = new CountingHandler(SteamRespond);
        using var spentSteam = new SteamRequestGovernor(1, 1, 0);
        using (var steamHttp = new HttpClient(steamHandler) { BaseAddress = new Uri("https://store.steampowered.com/api/") })
        {
            var store = new SteamStoreClient(steamHttp, spentSteam);
            var wishlist = new SteamWishlistClient(steamHttp, spentSteam);
            var searched = await store.SearchAsync("floppy knights", default);
            Check(searched.Count == 0 && steamHandler.Calls == 1, "the first Steam attempt spends the only admission");
            using var spentCancel = new CancellationTokenSource(60);
            await Cancelled(wishlist.GetWishlistAsync("76561198000000000", spentCancel.Token));
            Check(steamHandler.Calls == 1, "the second Steam attempt waited on the shared budget and never reached the handler");
        }
        var released = await epic.AcquireAsync(default);
        released.Dispose();
        released.Dispose();
        using (await epic.AcquireAsync(default)) { }
        // Each lease represents one HTTP attempt, including lookup/search/pricing.
        foreach (var limits in new[] { (1, 100, 80, 200), (100, 1, 40, 80), (100, 100, 200, 200) })
        {
            var minDelay = limits.Item1 == 100 && limits.Item2 == 100 ? 80 : 0;
            var windowClock = new Clock();
            using var governor = new EpicRequestGovernor(limits.Item1, limits.Item2, minDelay, windowClock,
                minuteWindow: TimeSpan.FromMilliseconds(limits.Item3), hourWindow: TimeSpan.FromMilliseconds(limits.Item4));
            using (await governor.AcquireAsync(default)) { }
            windowClock.Advance(TimeSpan.FromMilliseconds(79));
            using var cancel = new CancellationTokenSource();
            var blocked = governor.AcquireAsync(cancel.Token).AsTask();
            Check(!blocked.IsCompleted, "minute/hour/min-delay admission blocked before deadline");
            cancel.Cancel();
            await Cancelled(blocked);
            windowClock.Advance(TimeSpan.FromMilliseconds(1));
            using var timeout = new CancellationTokenSource(1000);
            using (await governor.AcquireAsync(timeout.Token)) { } // boundary admitted; cancelled wait released gate
        }
        var clock = new Clock();
        using var cooldown = new MicrosoftRequestGovernor(100, 100, 0, clock);
        foreach (var kind in new[] { "delta", "date", "malformed", "absent", "negative" })
        {
            using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var seconds = kind is "delta" or "date" ? 120 : 60;
            if (kind == "delta") response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            if (kind == "date") response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(seconds));
            if (kind == "malformed") response.Headers.TryAddWithoutValidation("Retry-After", "not-a-delay");
            if (kind == "negative") response.Headers.TryAddWithoutValidation("Retry-After", "-1");
            cooldown.ObserveResponse(response);
            using var shorter = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            shorter.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            cooldown.ObserveResponse(shorter); // must not shorten an existing cooldown
            clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            using var cancel = new CancellationTokenSource(10);
            await Cancelled(cooldown.AcquireAsync(cancel.Token).AsTask());
            clock.Advance(TimeSpan.FromSeconds(1));
            using var timeout = new CancellationTokenSource(1000);
            using (await cooldown.AcquireAsync(timeout.Token)) { }
        }
        using var ok = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        ok.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
        cooldown.ObserveResponse(ok);
        using var finalTimeout = new CancellationTokenSource(1000);
        using (await cooldown.AcquireAsync(finalTimeout.Token)) { }
        Console.WriteLine("Governor checks passed: serialization/isolation, ITAD hour window, windows/delay, cancellation, 429 delta/date/fallback, non429.");
    }
    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now += amount;
    }
}
