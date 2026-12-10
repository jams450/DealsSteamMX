namespace Deals.API;

public sealed class SteamOptions
{
    public const string SectionName = "Steam";
    public string StoreBaseUrl { get; set; } = "https://store.steampowered.com/api/";
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Requests per minute across the store front and the Web API. Valve publishes no quota for either endpoint,
    /// so this is deliberately cautious: it is a local safety policy, not a verified external quota.
    /// </summary>
    public int RateLimit { get; set; } = 60;

    /// <summary>Request ceiling over an hour, same sustained rate as <see cref="RateLimit"/>.</summary>
    public int RateLimitPerHour { get; set; } = 600;

    /// <summary>Minimum delay between two admitted requests.</summary>
    public int MinDelayMilliseconds { get; set; } = 500;

    /// <summary>Hours a Steam direct price still counts as fresh. Out-of-range values are refused at startup.</summary>
    public int FreshnessHours { get; set; } = 24;
}
