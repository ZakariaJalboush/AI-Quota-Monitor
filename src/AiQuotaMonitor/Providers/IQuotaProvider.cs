using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Read-only quota source for one provider. Implementations must never start an interactive
/// login, switch the active account, issue a model request, or touch another account's profile.
/// Cancellation must be observed and surfaced as <see cref="OperationCanceledException"/>.
/// </summary>
public interface IQuotaProvider
{
    string ProviderId { get; }

    Task<QuotaSnapshot> ReadQuotaAsync(Account account, CancellationToken cancellationToken);
}
