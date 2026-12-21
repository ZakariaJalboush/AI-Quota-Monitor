namespace AiQuotaMonitor.Services;

/// <summary>
/// Thin automatic-refresh host. It ticks frequently and lets the scheduler decide what is due;
/// the scheduler performs at most one read per tick, which paces a resume-from-sleep cycle
/// without a backlog burst. UI state changes are the responsibility of later phases.
/// </summary>
public sealed class RefreshLoop
{
    public static readonly TimeSpan DefaultTickInterval = TimeSpan.FromSeconds(2);

    private readonly QuotaRefreshScheduler _scheduler;
    private readonly TimeSpan _tickInterval;
    private readonly TimeProvider _timeProvider;

    public RefreshLoop(
        QuotaRefreshScheduler scheduler,
        TimeSpan? tickInterval = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);

        _tickInterval = tickInterval ?? DefaultTickInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_tickInterval < TimeSpan.FromMilliseconds(50) || _tickInterval > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(tickInterval), "Tick interval is out of range.");
        }

        _scheduler = scheduler;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_tickInterval, _timeProvider);

        try
        {
            // Run the first due wave immediately on startup instead of waiting a full tick interval.
            do
            {
                try
                {
                    await _scheduler.RunDueBatchAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // An account was removed or relinked while its read was running.
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
