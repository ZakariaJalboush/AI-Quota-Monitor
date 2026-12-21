using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests;

public class ShutdownLifecycleTests
{
    [Fact]
    public async Task TimeoutKeepsWorkForRetryWithoutRestart()
    {
        var exit = new ShutdownCoordinator();
        var log = new LocalDiagnostics();
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task Begin() { calls++; return Task.WhenAll(save.Task, callback.Task); }
        Assert.False(await exit.TryExitAsync(Begin, TimeSpan.Zero, log));
        Assert.Equal(ExitState.Retry, exit.State);
        save.SetResult();
        Assert.False(await exit.TryExitAsync(Begin, TimeSpan.Zero, log));
        callback.SetResult();
        Assert.True(await exit.TryExitAsync(Begin, TimeSpan.FromSeconds(3), log));
        Assert.False(await exit.TryExitAsync(Begin, TimeSpan.Zero, log));
        Assert.Equal(1, calls);
        Assert.Equal(ExitState.Finished, exit.State);
        Assert.Equal(Failure.Timeout, log.Snapshot()[0].Outcome);
    }

    [Fact]
    public async Task RepeatedExitCannotRaceTheFirstDrain()
    {
        var exit = new ShutdownCoordinator();
        var log = new LocalDiagnostics();
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = exit.TryExitAsync(() => refresh.Task, TimeSpan.FromSeconds(5), log);
        Assert.Equal(ExitState.Draining, exit.State);
        Assert.False(await exit.TryExitAsync(() => throw new Exception(), TimeSpan.Zero, log));
        refresh.SetCanceled();
        Assert.True(await first);
        Assert.Equal(Failure.Cancelled, Assert.Single(log.Snapshot()).Outcome);
    }

    [Fact]
    public async Task FaultedWorkDoesNotAbandonAnotherTask()
    {
        var exit = new ShutdownCoordinator();
        var pending = new TaskCompletionSource();
        var log = new LocalDiagnostics();
        var all = Task.WhenAll(Task.FromException(new InvalidOperationException()), pending.Task);
        Assert.False(await exit.TryExitAsync(() => all, TimeSpan.Zero, log));
        pending.SetResult();
        Assert.True(await exit.TryExitAsync(() => throw new Exception(), TimeSpan.FromSeconds(2), log));
        Assert.Equal(Failure.Unexpected, log.Snapshot().Last().Outcome);
    }
}
