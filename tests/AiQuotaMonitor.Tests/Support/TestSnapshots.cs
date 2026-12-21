using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Tests.Support;

internal static class TestSnapshots
{
    public static readonly DateTimeOffset Now = new(2026, 12, 13, 16, 0, 0, TimeSpan.Zero);

    public static QuotaSnapshot Success(
        Guid accountId,
        DateTimeOffset? fetchedUtc = null,
        DateTimeOffset? resetUtc = null,
        double fraction = 0.5)
    {
        var bucket = new QuotaBucket(
            "gemini-weekly",
            "Weekly Limit Remaining",
            "weekly",
            fraction,
            QuotaValueState.Valid,
            resetUtc,
            disabled: false);

        var group = new QuotaGroup("Gemini Models", new[] { bucket });

        return new QuotaSnapshot(
            accountId,
            fetchedUtc ?? Now,
            QuotaStatus.Success,
            new[] { group });
    }
}
