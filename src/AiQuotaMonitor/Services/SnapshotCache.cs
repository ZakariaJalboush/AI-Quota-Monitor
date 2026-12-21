using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Services;

/// <summary>
/// One account as seen by the UI: the last known data (if any), the last attempt status,
/// its age, and whether a reported reset deadline has passed since the data was fetched.
/// </summary>
public sealed record CachedQuota(
    Guid AccountId,
    QuotaSnapshot? Snapshot,
    QuotaStatus Status,
    DateTimeOffset? LastSuccessUtc,
    DateTimeOffset? LastAttemptUtc,
    int ConsecutiveFailures,
    string? DiagnosticCode,
    bool IsStale,
    bool ResetDeadlinePassed)
{
    /// <summary>
    /// A successful reading whose reset deadline has passed is no longer verified:
    /// the countdown reaching zero is never proof that quota returned to 100%.
    /// </summary>
    public QuotaStatus EffectiveStatus =>
        Status == QuotaStatus.Success && ResetDeadlinePassed
            ? QuotaStatus.UnverifiedAfterReset
            : Status;
}

/// <summary>
/// In-memory last-known quota per account. Failed refreshes keep the previous reading and
/// mark it stale; they never erase it. Thread-safe and bounded by the number of accounts.
/// </summary>
public sealed class SnapshotCache
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _staleAfter;

    public SnapshotCache(TimeProvider? timeProvider = null, TimeSpan? staleAfter = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _staleAfter = staleAfter ?? TimeSpan.FromMinutes(10);

        if (_staleAfter <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(staleAfter), "Stale threshold must be positive.");
        }
    }

    public void RecordSuccess(QuotaSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.Status != QuotaStatus.Success)
        {
            throw new ArgumentException("Only successful snapshots can be cached as data.", nameof(snapshot));
        }

        lock (_sync)
        {
            _entries[snapshot.AccountId] = new Entry
            {
                Snapshot = snapshot,
                Status = QuotaStatus.Success,
                LastSuccessUtc = snapshot.FetchedUtc,
                LastAttemptUtc = snapshot.FetchedUtc,
                ConsecutiveFailures = 0,
                DiagnosticCode = null
            };
        }
    }

    public void RecordFailure(
        Guid accountId,
        QuotaStatus status,
        DateTimeOffset attemptedUtc,
        string? diagnosticCode = null)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("Account id is required.", nameof(accountId));
        }

        if (status == QuotaStatus.Success)
        {
            throw new ArgumentException("A failure cannot carry the success status.", nameof(status));
        }

        if (attemptedUtc == default)
        {
            throw new ArgumentException("Attempt time is required.", nameof(attemptedUtc));
        }

        if (diagnosticCode is { Length: > 64 } || diagnosticCode?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("Diagnostic code must be short and printable.", nameof(diagnosticCode));
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(accountId, out var entry))
            {
                entry = new Entry();
                _entries[accountId] = entry;
            }

            entry.Status = status;
            entry.LastAttemptUtc = attemptedUtc.ToUniversalTime();
            entry.ConsecutiveFailures = Math.Min(entry.ConsecutiveFailures + 1, 1000);
            entry.DiagnosticCode = diagnosticCode;
        }
    }

    public CachedQuota? Get(Guid accountId)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(accountId, out var entry) ? Build(entry, accountId) : null;
        }
    }

    public IReadOnlyList<CachedQuota> GetAll()
    {
        lock (_sync)
        {
            return _entries
                .Select(pair => Build(pair.Value, pair.Key))
                .OrderBy(item => item.AccountId)
                .ToArray();
        }
    }

    public bool Remove(Guid accountId)
    {
        lock (_sync)
        {
            return _entries.Remove(accountId);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
    }

    private CachedQuota Build(Entry entry, Guid accountId)
    {
        var now = _timeProvider.GetUtcNow();
        var snapshot = entry.Snapshot;

        var isStale = snapshot is not null
            && (entry.Status != QuotaStatus.Success
                || now - snapshot.FetchedUtc > _staleAfter);

        var resetPassed = snapshot is not null
            && snapshot.Groups
                .SelectMany(group => group.Buckets)
                .Any(bucket => bucket.ResetUtc is DateTimeOffset reset
                    && now >= reset
                    && snapshot.FetchedUtc < reset);

        return new CachedQuota(
            accountId,
            snapshot,
            entry.Status,
            entry.LastSuccessUtc,
            entry.LastAttemptUtc,
            entry.ConsecutiveFailures,
            entry.DiagnosticCode,
            isStale,
            resetPassed);
    }

    private sealed class Entry
    {
        public QuotaSnapshot? Snapshot { get; set; }

        public QuotaStatus Status { get; set; } = QuotaStatus.Failed;

        public DateTimeOffset? LastSuccessUtc { get; set; }

        public DateTimeOffset? LastAttemptUtc { get; set; }

        public int ConsecutiveFailures { get; set; }

        public string? DiagnosticCode { get; set; }
    }
}
