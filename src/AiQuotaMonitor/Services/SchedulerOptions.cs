using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Scheduling policy. The default refresh interval is five minutes for every mode;
/// there is intentionally no separate hidden-mode interval in this phase.
/// </summary>
public sealed class SchedulerOptions
{
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>Time between automatic refresh cycles for one account.</summary>
    public TimeSpan RefreshInterval { get; init; } = DefaultRefreshInterval;

    /// <summary>Delay after the first consecutive failure.</summary>
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Upper bound for exponential backoff.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Phase offset between accounts so a cold start does not read every account at once.
    /// Zero disables staggering.
    /// </summary>
    public TimeSpan StaggerBetweenAccounts { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Maximum number of accounts read in parallel. Defaults to 1 so callers must opt in
    /// explicitly; production settings use 3 as authorized by the owner.
    /// </summary>
    public int MaxConcurrentReads { get; init; } = 1;

    public void Validate()
    {
        ValidateRange(RefreshInterval, TimeSpan.FromSeconds(1), TimeSpan.FromHours(24), nameof(RefreshInterval));
        ValidateRange(InitialBackoff, TimeSpan.FromMilliseconds(100), TimeSpan.FromHours(1), nameof(InitialBackoff));
        ValidateRange(MaxBackoff, InitialBackoff, TimeSpan.FromHours(24), nameof(MaxBackoff));

        if (StaggerBetweenAccounts < TimeSpan.Zero || StaggerBetweenAccounts > RefreshInterval)
        {
            throw new ArgumentOutOfRangeException(
                nameof(StaggerBetweenAccounts),
                "Stagger must be between zero and the refresh interval.");
        }

        if (MaxConcurrentReads < 1 || MaxConcurrentReads > 8)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxConcurrentReads),
                "MaxConcurrentReads must be between 1 and 8.");
        }
    }

    // OWNER AUTHORIZATION 2026-12-16: run up to 3 isolated per-account CLI reads concurrently
    // so multi-account refreshes finish in ~8s instead of ~20s. Each account keeps its own
    // isolated profile and scratch directory.
    public static SchedulerOptions FromAppSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();

        return new SchedulerOptions
        {
            RefreshInterval = TimeSpan.FromMinutes(settings.RefreshIntervalMinutes),
            StaggerBetweenAccounts = TimeSpan.Zero,
            MaxConcurrentReads = 3
        };
    }

    private static void ValidateRange(TimeSpan value, TimeSpan minimum, TimeSpan maximum, string name)
    {
        if (value < minimum || value > maximum)
        {
            throw new ArgumentOutOfRangeException(
                name,
                $"Value must be between {minimum} and {maximum}.");
        }
    }
}
