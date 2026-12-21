using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests;

public class SingleInstanceActivationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DeniedOrFailedRecoveryKeepsTaskbarAccess()
    {
        var log = new LocalDiagnostics();
        foreach (var request in new Func<Task<bool>>[]
        {
            () => Task.FromException<bool>(new UnauthorizedAccessException()),
            () => Task.FromException<bool>(new TimeoutException()),
            () => Task.FromResult(false)
        })
        {
            bool verified = await SingleInstanceActivation.VerifyAsync(request, log);
            Assert.Equal(CloseAction.Minimize, ShellPolicy.Close(true, true, verified));
        }
        Assert.Equal(new[] { Failure.Denied, Failure.Timeout, Failure.Unexpected },
            log.Snapshot().Select(item => item.Outcome));
    }

    [Fact]
    public async Task EachConnectionNeedsItsOwnActualRestore()
    {
        var name = Guid.NewGuid().ToString("N");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var listener = new SingleInstanceActivation(name, () =>
        {
            entered.TrySetResult();
            return ++calls == 1 ? restored.Task : Task.FromResult(false);
        }, new LocalDiagnostics());
        try
        {
            var first = SingleInstanceActivation.RequestAsync(name, Limit);
            if (await Task.WhenAny(entered.Task, first, listener.Completion).WaitAsync(Limit) == first)
                Assert.Fail($"Premature reply: {await first}");
            Assert.True(entered.Task.IsCompleted);
            Assert.False(first.IsCompleted);
            restored.SetResult(true);
            Assert.True(await first);
            Assert.False(await SingleInstanceActivation.RequestAsync(name, Limit));
            Assert.Equal(2, calls);
        }
        finally
        {
            restored.TrySetResult(false);
            listener.Stop();
            await listener.Completion.WaitAsync(Limit);
        }
        Assert.False(listener.Ready);
    }

    [Fact]
    public async Task StopDrainsPendingCallbackAndRefusesDuplicateListener()
    {
        var name = Guid.NewGuid().ToString("N");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new LocalDiagnostics();
        using var listener = new SingleInstanceActivation(name, () =>
        {
            entered.SetResult();
            return finish.Task;
        }, log);
        try
        {
            var error = Record.Exception(() =>
            {
                using var duplicate = new SingleInstanceActivation(name, () => Task.FromResult(true), log);
            });
            Assert.True(error is IOException or UnauthorizedAccessException);
            var request = SingleInstanceActivation.RequestAsync(name, Limit);
            if (await Task.WhenAny(entered.Task, request, listener.Completion).WaitAsync(Limit) == request)
                Assert.Fail($"Premature reply: {await request}");
            Assert.True(entered.Task.IsCompleted, string.Join(", ", log.Snapshot()));
            listener.Stop();
            Assert.False(listener.Completion.IsCompleted);
            finish.SetResult(false);
            try { Assert.False(await request); }
            catch (IOException) { /* Peer closed during shutdown. */ }
        }
        finally
        {
            finish.TrySetResult(false);
            listener.Stop();
            await listener.Completion.WaitAsync(Limit);
        }
    }
}
