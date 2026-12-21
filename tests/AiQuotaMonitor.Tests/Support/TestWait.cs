namespace AiQuotaMonitor.Tests.Support;

internal static class TestWait
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The expected condition was not reached.");
            }

            await Task.Delay(20).ConfigureAwait(false);
        }
    }
}
