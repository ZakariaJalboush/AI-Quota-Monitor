using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class RefreshLoopTests
{
    [Fact]
    public async Task Loop_RefreshesRepeatedlyWithoutOverlap()
    {
        var provider = new TestQuotaProvider();
        var scheduler = new QuotaRefreshScheduler(
            provider,
            new SnapshotCache(),
            new SchedulerOptions
            {
                RefreshInterval = TimeSpan.FromSeconds(1),
                StaggerBetweenAccounts = TimeSpan.Zero,
                InitialBackoff = TimeSpan.FromSeconds(1),
                MaxBackoff = TimeSpan.FromSeconds(5)
            });

        scheduler.SyncAccounts(new[] { TestAccounts.Create() });

        var loop = new RefreshLoop(scheduler, TimeSpan.FromMilliseconds(100));
        using var cts = new CancellationTokenSource();
        var run = loop.RunAsync(cts.Token);

        try
        {
            await TestWait.UntilAsync(
                () => provider.CallCount >= 2,
                TimeSpan.FromSeconds(8));
        }
        finally
        {
            cts.Cancel();
        }

        await run;

        Assert.True(provider.CallCount >= 2);
        Assert.Equal(1, provider.MaxConcurrentCalls);
    }

    [Fact]
    public async Task Loop_HonorsConfiguredMaxConcurrentReads()
    {
        var started = 0;
        var threeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new TestQuotaProvider
        {
            Handler = async (account, ct) =>
            {
                if (Interlocked.Increment(ref started) >= 3)
                {
                    threeEntered.TrySetResult();
                }

                await release.Task.WaitAsync(ct);
                return TestSnapshots.Success(account.Id);
            }
        };

        var scheduler = new QuotaRefreshScheduler(
            provider,
            new SnapshotCache(),
            new SchedulerOptions
            {
                RefreshInterval = TimeSpan.FromMinutes(5),
                StaggerBetweenAccounts = TimeSpan.Zero,
                MaxConcurrentReads = 3
            });

        var accounts = Enumerable.Range(1, 5).Select(_ => TestAccounts.Create(id: Guid.NewGuid())).ToArray();
        scheduler.SyncAccounts(accounts);

        var batchTask = scheduler.RunDueBatchAsync(CancellationToken.None);
        await threeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Never exceeds 3 concurrent reads even though 5 accounts are due.
        Assert.Equal(3, provider.MaxConcurrentCalls);
        release.SetResult();

        var firstWave = await batchTask;
        var secondWave = await scheduler.RunDueBatchAsync(CancellationToken.None);

        Assert.Equal(3, firstWave);
        Assert.Equal(2, secondWave);
        Assert.Equal(5, provider.CallCount);
        Assert.Equal(3, provider.MaxConcurrentCalls);
    }
}
