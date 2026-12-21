namespace AiQuotaMonitor.Models;

/// <summary>
/// Outcome of a quota read, independent of how old the data is.
/// Freshness (fresh versus stale) is derived from <see cref="QuotaSnapshot.FetchedUtc"/> by the scheduler.
/// </summary>
public enum QuotaStatus
{
    Success,
    Stale,
    UnverifiedAfterReset,
    AuthRequired,
    RateLimited,
    Unsupported,
    IdentityUnverified,
    Failed
}
