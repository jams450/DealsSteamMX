namespace Deals.API;

/// <summary>
/// Retention and purge budgets for the job log. Provider rate limits are deliberately **not** here: each
/// provider carries its own budget in its own section — <c>ITAD:RateLimit</c>, <c>GgDeals:RateLimit</c>,
/// <c>Epic:RateLimit</c>, <c>Microsoft:RateLimit</c>, <c>Steam:RateLimit</c> — so a provider, its credentials,
/// its base URL and its pace are read from one place instead of two that can disagree.
/// </summary>
public sealed class JobBudgetOptions
{
    public const string SectionName = "JobBudgets";

    public int RetentionDays { get; set; } = 1;
    public int PurgeBatchSize { get; set; } = 500;
}
