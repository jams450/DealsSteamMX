namespace Deals.API;

public sealed class ItadOptions
{
    public const string SectionName = "ITAD";
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.isthereanydeal.com/";
    public string Country { get; set; } = "MX";
    public int RefreshAfterDays { get; set; } = 7;
    public int TimeoutSeconds { get; set; } = 10;
    public string OfficialShopIds { get; set; } = "61,35,16,62,48,6,36,20,50,64";

    /// <summary>
    /// ITAD publishes 1000 requests per 300 seconds. This local budget keeps the 10% margin and reads it per
    /// minute: 180 per minute sustains exactly the same 900 in five minutes. The shorter window is stricter
    /// about bursts, never more permissive, and it lets every provider share one shape.
    /// A local safety policy, not a verified external quota.
    /// </summary>
    public int RateLimit { get; set; } = 180;

    /// <summary>Request ceiling over an hour. 10800 is the same sustained rate as <see cref="RateLimit"/>, so this window never binds on its own.</summary>
    public int RateLimitPerHour { get; set; } = 10800;

    /// <summary>Requests admitted back to back before the minute window starts pacing them.</summary>
    public int RateLimitBurst { get; set; } = 25;

    /// <summary>Minimum delay between two admitted requests.</summary>
    public int MinDelayMilliseconds { get; set; } = 200;

    /// <summary>
    /// Hours a price from this provider still counts as fresh. Out-of-range values are refused at startup
    /// instead of being coerced, so a typo cannot silently price a window nobody asked for.
    /// </summary>
    public int FreshnessHours { get; set; } = 24;
}
