namespace Deals.BusinessLogic.Services;

/// <summary>
/// How old a consultation stamp of each pricing provider may be before that provider's phase is due again, in
/// hours (spec S2/S4).
///
/// The window is per provider and configurable, not one shared constant: ITAD, gg.deals, Epic, Microsoft and Steam
/// each keep their own <c>FreshnessHours</c> in the section that already owns that provider's budget
/// (<c>ITAD:FreshnessHours</c>, <c>GgDeals:FreshnessHours</c>, …), and the host hands the five numbers to the gates
/// through this record. It lives in the business layer because the gates do: the API layer only reads configuration
/// and builds it.
///
/// Values outside 1..720 are refused instead of being coerced. A silent fallback would gate a provider with a window
/// nobody configured and then report the configured one, which is the same class of lie the rate limits avoid.
///
/// <see cref="DefaultHours"/> is 24 (spec S4, «Ventana diaria: 24 h en todo») and is also the window the monitor
/// buckets with — <see cref="Models.Discovery.CatalogFreshness.Hours"/> — so the panel and the gates start from the
/// same day. The manual pending-price pass does not read these values: it gates every phase with the window the
/// requester chose (spec S2/S3), which is a bounded argument, not configuration.
/// </summary>
public sealed record ProviderFreshnessSettings
{
    /// <summary>The default every provider section starts from, and the monitor's own window.</summary>
    public const int DefaultHours = 24;

    /// <summary>The narrowest window a provider may be configured with; below it, that is the interactive refresh.</summary>
    public const int MinHours = 1;

    /// <summary>Thirty days. Wide enough to be a real cache window, still bounded.</summary>
    public const int MaxHours = 720;

    public ProviderFreshnessSettings(
        int steamHours,
        int itadHours,
        int ggDealsHours,
        int epicHours,
        int microsoftHours)
    {
        SteamHours = Validate(steamHours, nameof(steamHours), "Steam");
        ItadHours = Validate(itadHours, nameof(itadHours), "ITAD");
        GgDealsHours = Validate(ggDealsHours, nameof(ggDealsHours), "GgDeals");
        EpicHours = Validate(epicHours, nameof(epicHours), "Epic");
        MicrosoftHours = Validate(microsoftHours, nameof(microsoftHours), "Microsoft");
    }

    /// <summary>Freshness of the Steam direct snapshot.</summary>
    public int SteamHours { get; }

    public int ItadHours { get; }

    public int GgDealsHours { get; }

    public int EpicHours { get; }

    public int MicrosoftHours { get; }

    public TimeSpan Steam => TimeSpan.FromHours(SteamHours);

    public TimeSpan Itad => TimeSpan.FromHours(ItadHours);

    public TimeSpan GgDeals => TimeSpan.FromHours(GgDealsHours);

    public TimeSpan Epic => TimeSpan.FromHours(EpicHours);

    public TimeSpan Microsoft => TimeSpan.FromHours(MicrosoftHours);

    /// <summary>
    /// Every provider configured with the same window — 24 h when the caller passes
    /// <see cref="DefaultHours"/>. It is what the manual pending-price pass builds from the
    /// <c>ageHours</c> the requester chose, whose bounds (1..720) are the bounds of this type, so the batch cannot
    /// carry a window the batch's own validation would refuse.
    /// </summary>
    public static ProviderFreshnessSettings AllHours(int hours) => new(hours, hours, hours, hours, hours);

    /// <summary>The documented default: every provider at <see cref="DefaultHours"/>.</summary>
    public static ProviderFreshnessSettings Default { get; } = AllHours(DefaultHours);

    private static int Validate(int hours, string paramName, string provider) =>
        hours is >= MinHours and <= MaxHours
            ? hours
            : throw new ArgumentOutOfRangeException(
                paramName,
                hours,
                $"La ventana de {provider} debe estar entre {MinHours} y {MaxHours} horas.");
}
