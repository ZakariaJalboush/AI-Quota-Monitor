using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Deterministic synthetic provider for tests only. It never starts a process,
/// reads a file, or touches the network. Values are derived from the account id so the same
/// account always shows the same quota at the same instant.
/// </summary>
public sealed class FakeQuotaProvider : IQuotaProvider
{
    private readonly TimeProvider _timeProvider;

    public FakeQuotaProvider(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string ProviderId => ProviderIds.Antigravity;

    public Task<QuotaSnapshot> ReadQuotaAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        account.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Account does not belong to this provider.", nameof(account));
        }

        var fetchedUtc = _timeProvider.GetUtcNow();
        var seed = account.Id.ToByteArray();

        var groups = new List<QuotaGroup>
        {
            new(
                "Gemini Models",
                new[]
                {
                    new QuotaBucket(
                        "gemini-weekly",
                        "Weekly Limit Remaining",
                        "weekly",
                        Fraction(seed, 0, 10, 89),
                        QuotaValueState.Valid,
                        fetchedUtc.AddDays(1).AddHours(4),
                        disabled: false),
                    new QuotaBucket(
                        "gemini-5h",
                        "Five Hour Limit Remaining",
                        "5h",
                        Fraction(seed, 1, 20, 95),
                        QuotaValueState.Valid,
                        fetchedUtc.AddHours(4),
                        disabled: false)
                }),
            new(
                "Claude and GPT models",
                new[]
                {
                    // Mirrors the observed shape: this group can report 100% with no reset time.
                    new QuotaBucket(
                        "3p-weekly",
                        "Weekly Limit Remaining",
                        "weekly",
                        1.0,
                        QuotaValueState.Valid,
                        resetUtc: null,
                        disabled: false),
                    new QuotaBucket(
                        "3p-5h",
                        "Five Hour Limit Remaining",
                        "5h",
                        1.0,
                        QuotaValueState.Valid,
                        resetUtc: null,
                        disabled: false)
                })
        };

        return Task.FromResult(new QuotaSnapshot(account.Id, fetchedUtc, QuotaStatus.Success, groups));
    }

    private static double Fraction(byte[] seed, int index, int minPercent, int maxPercent)
    {
        var span = maxPercent - minPercent + 1;
        var percent = minPercent + (seed[index % seed.Length] % span);
        return percent / 100.0;
    }
}
