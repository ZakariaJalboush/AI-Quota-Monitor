namespace AiQuotaMonitor.Models;

/// <summary>
/// One quota reading for one account. A successful snapshot always contains at least one group;
/// a failed snapshot may be empty and then represents a state, not data.
/// </summary>
public sealed class QuotaSnapshot
{
    public QuotaSnapshot(
        Guid accountId,
        DateTimeOffset fetchedUtc,
        QuotaStatus status,
        IReadOnlyList<QuotaGroup> groups,
        string? diagnosticCode = null)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("Account id is required.", nameof(accountId));
        }

        if (fetchedUtc == default)
        {
            throw new ArgumentException("Fetch time is required.", nameof(fetchedUtc));
        }

        ArgumentNullException.ThrowIfNull(groups);

        if (status == QuotaStatus.Success && groups.Count == 0)
        {
            throw new ArgumentException("A successful snapshot must contain at least one group.", nameof(groups));
        }

        if (diagnosticCode is { Length: > 64 } || diagnosticCode?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("Diagnostic code must be short and printable.", nameof(diagnosticCode));
        }

        AccountId = accountId;
        FetchedUtc = fetchedUtc.ToUniversalTime();
        Status = status;
        Groups = Array.AsReadOnly(groups.ToArray());
        DiagnosticCode = diagnosticCode;
    }

    public Guid AccountId { get; }

    public DateTimeOffset FetchedUtc { get; }

    public QuotaStatus Status { get; }

    public IReadOnlyList<QuotaGroup> Groups { get; }

    /// <summary>Short, non-sensitive machine-readable code such as "cli-timeout". Never a raw error dump.</summary>
    public string? DiagnosticCode { get; }

    public static QuotaSnapshot Empty(
        Guid accountId,
        DateTimeOffset fetchedUtc,
        QuotaStatus status,
        string? diagnosticCode = null)
    {
        return new QuotaSnapshot(accountId, fetchedUtc, status, Array.Empty<QuotaGroup>(), diagnosticCode);
    }
}
