namespace Deals.API;

public sealed class GgDealsOptions
{
    public const string SectionName = "GgDeals";
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.gg.deals/v1/";
    public string Region { get; set; } = "us";
    public int TimeoutSeconds { get; set; } = 10;

    // No RefreshAfterDays here on purpose: the offer cache window is shared with ITAD and comes from SteamOffersSettings.

    /// <summary>
    /// Records per minute. The unit is a requested Steam app id, not an HTTP request: one call carries up to 100
    /// ids, so the limit that matters is the ids. GG.deals publishes 100 records/minute and 1000 records/hour;
    /// this keeps the 10% margin. A local safety policy, not a verified external quota.
    /// </summary>
    public int RateLimit { get; set; } = 90;

    /// <summary>The ceiling that actually binds GG.deals: 1000 records/hour, with the same 10% margin.</summary>
    public int RateLimitPerHour { get; set; } = 900;

    /// <summary>Records admitted back to back. Never above the client's 100-id call limit.</summary>
    public int RateLimitBurst { get; set; } = 90;

    /// <summary>Minimum delay between two admitted calls.</summary>
    public int MinDelayMilliseconds { get; set; } = 200;

    /// <summary>Hours a price from this provider still counts as fresh. Out-of-range values are refused at startup.</summary>
    public int FreshnessHours { get; set; } = 24;
}
