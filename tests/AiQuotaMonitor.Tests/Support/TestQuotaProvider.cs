using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Tests.Support;

internal sealed class TestQuotaProvider : IQuotaProvider
{
    private int _activeCalls;
    private int _maxConcurrentCalls;
    private int _callCount;

    public string ProviderId => ProviderIds.Antigravity;

    public Func<Account, CancellationToken, Task<QuotaSnapshot>> Handler { get; set; } =
        (account, _) => Task.FromResult(TestSnapshots.Success(account.Id));

    public int CallCount => Volatile.Read(ref _callCount);

    public int MaxConcurrentCalls => Volatile.Read(ref _maxConcurrentCalls);

    public async Task<QuotaSnapshot> ReadQuotaAsync(Account account, CancellationToken cancellationToken)
    {
        var active = Interlocked.Increment(ref _activeCalls);
        UpdateMax(active);
        Interlocked.Increment(ref _callCount);

        try
        {
            return await Handler(account, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCalls);
        }
    }

    private void UpdateMax(int value)
    {
        int current;

        while ((current = Volatile.Read(ref _maxConcurrentCalls)) < value)
        {
            if (Interlocked.CompareExchange(ref _maxConcurrentCalls, value, current) == current)
            {
                return;
            }
        }
    }
}
