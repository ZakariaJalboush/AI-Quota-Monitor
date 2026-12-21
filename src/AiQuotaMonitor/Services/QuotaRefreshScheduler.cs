using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Sequential refresh coordinator. At most one provider read runs at a time across manual and
/// automatic requests; duplicate requests for the same account join the in-flight read instead
/// of starting another. Failures are isolated per account and never stop the other accounts.
/// </summary>
public sealed class QuotaRefreshScheduler : IAccountRefreshDrain
{
    private readonly IQuotaProvider _provider;
    private readonly SnapshotCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly SchedulerOptions _options;
    private TimeSpan _refreshInterval;

    private readonly object _sync = new();
    private readonly Dictionary<Guid, AccountState> _states = new();
    private readonly Dictionary<Guid, InFlightRefresh> _inFlight = new();
    private readonly Dictionary<Guid, HashSet<InFlightRefresh>> _activeReads = new();
    private readonly HashSet<Guid> _removalReserved = new();
    private readonly SemaphoreSlim _readGate;

    public QuotaRefreshScheduler(
        IQuotaProvider provider,
        SnapshotCache cache,
        SchedulerOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _provider = provider;
        _cache = cache;
        _options = options;
        _refreshInterval = options.RefreshInterval;
        _readGate = new SemaphoreSlim(options.MaxConcurrentReads, options.MaxConcurrentReads);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Updates the interval used for subsequent refresh cycles without dropping active state.</summary>
    public void SetRefreshInterval(TimeSpan interval)
    {
        if (interval < TimeSpan.FromSeconds(1) || interval > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Refresh interval must be between 1 second and 24 hours.");
        }

        lock (_sync)
        {
            _refreshInterval = interval;
        }
    }

    /// <summary>Registers the current account set, preserving state for unchanged accounts.</summary>
    public void SyncAccounts(IReadOnlyList<Account> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);

        var now = _timeProvider.GetUtcNow();
        var toCancel = new List<InFlightRefresh>();
        var removedIds = new List<Guid>();

        lock (_sync)
        {
            var seen = new HashSet<Guid>();

            for (var index = 0; index < accounts.Count; index++)
            {
                var account = accounts[index];
                if (account is null)
                {
                    throw new ArgumentException("Account list contains an empty entry.", nameof(accounts));
                }

                account.Validate();

                if (!seen.Add(account.Id))
                {
                    throw new ArgumentException("Account list contains duplicate ids.", nameof(accounts));
                }

                if (_removalReserved.Contains(account.Id))
                {
                    // The lifecycle is saving or draining this removal. Keep any existing state
                    // untouched so a failed persistence rollback can resume normal refresh, but
                    // do not let this sync re-register or update the account.
                    continue;
                }

                // OWNER AUTHORIZATION 2026-12-16: an account that has been linked but has not
                // finished the verification handshake is scheduled too, so its own isolated
                // profile is actually read. RemovalPending and disabled accounts still drop.
                if (account.RegistrationState is not (AccountRegistrationState.Active
                    or AccountRegistrationState.PendingAuthentication
                    or AccountRegistrationState.PendingVerification))
                {
                    _states.Remove(account.Id);
                    DropInFlightLocked(account.Id, toCancel);
                    removedIds.Add(account.Id);
                    continue;
                }

                if (_states.TryGetValue(account.Id, out var state))
                {
                    var relinked = state.Account.ProviderId != account.ProviderId
                        || state.Account.ProfileDirectoryName != account.ProfileDirectoryName
                        || state.Account.IdentityFingerprint != account.IdentityFingerprint;

                    state.Account = account;

                    if (relinked)
                    {
                        state.ConsecutiveFailures = 0;
                        state.AutomaticPaused = false;
                        state.NextDueUtc = now + StaggerOffset(index);
                        _cache.Remove(account.Id);
                        DropInFlightLocked(account.Id, toCancel);
                    }
                }
                else
                {
                    _states[account.Id] = new AccountState(account)
                    {
                        NextDueUtc = now + StaggerOffset(index)
                    };
                }
            }

            foreach (var id in _states.Keys.Where(id => !seen.Contains(id)).ToArray())
            {
                _states.Remove(id);
                removedIds.Add(id);
                DropInFlightLocked(id, toCancel);
            }
        }

        foreach (var id in removedIds)
        {
            _cache.Remove(id);
        }

        foreach (var entry in toCancel)
        {
            Cancel(entry);
        }
    }

    /// <summary>
    /// Explicit user action. Clears an authentication pause, then starts or joins a read.
    /// </summary>
    public Task<QuotaSnapshot> RefreshNowAsync(Guid accountId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        InFlightRefresh entry;

        lock (_sync)
        {
            if (!_states.TryGetValue(accountId, out var state))
            {
                throw new ArgumentException("Unknown account.", nameof(accountId));
            }

            if (_removalReserved.Contains(accountId))
            {
                throw new AccountNotRefreshableException(accountId, "removal-in-progress");
            }

            if (!IsRefreshable(state.Account))
            {
                throw new AccountNotRefreshableException(
                    accountId,
                    state.Account.IsEnabled ? "account-not-active" : "account-disabled");
            }

            if (_inFlight.TryGetValue(accountId, out var existing))
            {
                return existing.Task;
            }

            state.AutomaticPaused = false;
            state.NextDueUtc = _timeProvider.GetUtcNow();
            entry = new InFlightRefresh(cancellationToken);
            _inFlight[accountId] = entry;
            TrackReadLocked(accountId, entry);
        }

        _ = ExecuteRefreshAsync(accountId, entry);
        return entry.Task;
    }

    /// <summary>
    /// Refreshes at most one due account. Callers tick this repeatedly; the one-account cap
    /// keeps a resume-from-sleep cycle paced instead of firing every account at once.
    /// Returns <see langword="null"/> when nothing is due or every due account is already running.
    /// </summary>
    public async Task<QuotaSnapshot?> RunDueAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        InFlightRefresh entry;
        Guid accountId;

        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            AccountState? due = null;

            foreach (var state in _states.Values)
            {
                if (!IsRefreshable(state.Account)
                    || _removalReserved.Contains(state.Account.Id)
                    || state.AutomaticPaused
                    || state.NextDueUtc > now)
                {
                    continue;
                }

                if (_inFlight.ContainsKey(state.Account.Id))
                {
                    continue;
                }

                if (due is null
                    || state.NextDueUtc < due.NextDueUtc
                    || (state.NextDueUtc == due.NextDueUtc
                        && state.Account.Id.CompareTo(due.Account.Id) < 0))
                {
                    due = state;
                }
            }

            if (due is null)
            {
                return null;
            }

            entry = new InFlightRefresh(cancellationToken);
            accountId = due.Account.Id;
            _inFlight[accountId] = entry;
            TrackReadLocked(accountId, entry);
        }

        _ = ExecuteRefreshAsync(accountId, entry);
        return await entry.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes up to <see cref="SchedulerOptions.MaxConcurrentReads"/> due accounts in parallel,
    /// bounded by the scheduler's read gate. Each account remains isolated and deduplicated.
    /// </summary>
    public async Task<int> RunDueBatchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var batch = new List<(Guid AccountId, InFlightRefresh Entry)>(_options.MaxConcurrentReads);

        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            var candidates = _states.Values
                .Where(state => IsRefreshable(state.Account)
                    && !_removalReserved.Contains(state.Account.Id)
                    && !state.AutomaticPaused
                    && state.NextDueUtc <= now
                    && !_inFlight.ContainsKey(state.Account.Id))
                .OrderBy(state => state.NextDueUtc)
                .ThenBy(state => state.Account.Id)
                .Take(_options.MaxConcurrentReads);

            foreach (var due in candidates)
            {
                var entry = new InFlightRefresh(cancellationToken);
                _inFlight[due.Account.Id] = entry;
                TrackReadLocked(due.Account.Id, entry);
                batch.Add((due.Account.Id, entry));
            }
        }

        if (batch.Count == 0)
        {
            return 0;
        }

        foreach (var (accountId, entry) in batch)
        {
            _ = ExecuteRefreshAsync(accountId, entry);
        }

        try
        {
            await Task.WhenAll(batch.Select(item => item.Entry.Task)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Individual account cancellation/failure is already recorded in cache or ignored on removal.
        }

        return batch.Count;
    }

    /// <summary>Removes one account and rejects any result that is still in flight for it.</summary>
    public bool RemoveAccount(Guid accountId)
    {
        InFlightRefresh[] reads;
        bool removed;

        lock (_sync)
        {
            removed = _states.Remove(accountId);
            reads = GetActiveReadsLocked(accountId);
        }

        _cache.Remove(accountId);

        foreach (var read in reads)
        {
            Cancel(read);
        }

        return removed;
    }

    /// <summary>
    /// Reserves one account for removal. While reserved, new manual and automatic refreshes are
    /// rejected, and <see cref="SyncAccounts"/> will not re-register the account. The reservation
    /// is deliberately acquired before RemovalPending is persisted so no refresh can slip in
    /// between the metadata write and the drain.
    /// </summary>
    public bool TryReserveRemoval(Guid accountId)
    {
        lock (_sync)
        {
            return _removalReserved.Add(accountId);
        }
    }

    /// <summary>Releases a removal reservation after a failed persistence or completed removal.</summary>
    public void ReleaseRemovalReservation(Guid accountId)
    {
        lock (_sync)
        {
            _removalReserved.Remove(accountId);
        }
    }

    /// <summary>
    /// Removes one account, cancels its in-flight read, and waits for that read to finish
    /// before returning. The lifecycle service calls this after persisting RemovalPending so no
    /// child process still owns files in the profile. If the wait is canceled or times out, the
    /// state removal and cache removal stay in effect but the profile directory is untouched, so
    /// removal can be retried safely.
    /// </summary>
    public async Task<bool> DrainAsync(Guid accountId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        InFlightRefresh[] reads;
        bool removed;

        lock (_sync)
        {
            removed = _states.Remove(accountId);
            reads = GetActiveReadsLocked(accountId);
        }

        _cache.Remove(accountId);

        if (reads.Length == 0)
        {
            return removed;
        }

        foreach (var read in reads)
        {
            Cancel(read);
        }

        try
        {
            await Task.WhenAll(reads.Select(read => read.Task))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The removed account's refresh outcomes are intentionally ignored.
        }

        return removed;
    }

    /// <summary>
    /// Compatibility entry point for diagnostics and focused tests. The account lifecycle is the
    /// production owner of removal ordering; it reserves, persists, then calls
    /// <see cref="DrainAsync"/> itself.
    /// </summary>
    public Task<bool> RemoveAccountAndDrainAsync(Guid accountId, CancellationToken cancellationToken) =>
        DrainAsync(accountId, cancellationToken);

    private async Task ExecuteRefreshAsync(Guid accountId, InFlightRefresh entry)
    {
        var token = entry.Cancellation.Token;

        try
        {
            await _readGate.WaitAsync(token).ConfigureAwait(false);

            try
            {
                Account? account;

                lock (_sync)
                {
                    if (!_states.TryGetValue(accountId, out var state))
                    {
                        entry.Completion.TrySetResult(
                            Rejected(accountId, "account-removed", _timeProvider.GetUtcNow()));
                        return;
                    }

                    account = state.Account;
                }

                QuotaSnapshot outcome;

                try
                {
                    var snapshot = await _provider.ReadQuotaAsync(account, token).ConfigureAwait(false);

                    if (snapshot is null)
                    {
                        throw new InvalidOperationException("Provider returned no snapshot.");
                    }

                    if (snapshot.AccountId != accountId)
                    {
                        throw new InvalidOperationException("Provider returned a snapshot for a different account.");
                    }

                    outcome = Commit(account, snapshot);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    entry.Completion.TrySetCanceled(token);
                    return;
                }
                catch (Exception ex)
                {
                    outcome = Fail(accountId, account, ex);
                }

                entry.Completion.TrySetResult(outcome);
            }
            finally
            {
                _readGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            entry.Completion.TrySetCanceled(token);
        }
        catch (Exception ex)
        {
            entry.Completion.TrySetException(ex);
        }
        finally
        {
            lock (_sync)
            {
                if (_inFlight.TryGetValue(accountId, out var current) && ReferenceEquals(current, entry))
                {
                    _inFlight.Remove(accountId);
                }

                if (_activeReads.TryGetValue(accountId, out var active))
                {
                    active.Remove(entry);

                    if (active.Count == 0)
                    {
                        _activeReads.Remove(accountId);
                    }
                }
            }

            entry.Cancellation.Dispose();
        }
    }

    private QuotaSnapshot Commit(Account account, QuotaSnapshot snapshot)
    {
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (!_states.TryGetValue(account.Id, out var state))
            {
                return Rejected(account.Id, "account-removed", now);
            }

            if (!ReferenceEquals(state.Account, account))
            {
                return Rejected(account.Id, "account-changed", now);
            }

            if (_removalReserved.Contains(account.Id))
            {
                return Rejected(account.Id, "account-removing", now);
            }

            if (!IsRefreshable(state.Account))
            {
                return Rejected(account.Id, "account-not-refreshable", now);
            }

            if (snapshot.Status == QuotaStatus.Success)
            {
                state.ConsecutiveFailures = 0;
                state.AutomaticPaused = false;
                state.NextDueUtc = now + _refreshInterval;
                _cache.RecordSuccess(snapshot);
                return snapshot;
            }

            ApplyFailure(state, snapshot.Status, now);
            var code = snapshot.DiagnosticCode ?? "provider-status";
            _cache.RecordFailure(account.Id, snapshot.Status, now, code);
            return QuotaSnapshot.Empty(account.Id, now, snapshot.Status, code);
        }
    }

    private QuotaSnapshot Fail(Guid accountId, Account account, Exception exception)
    {
        var (status, code) = MapException(exception);
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (!_states.TryGetValue(accountId, out var state))
            {
                return Rejected(accountId, "account-removed", now);
            }

            if (!ReferenceEquals(state.Account, account))
            {
                return Rejected(accountId, "account-changed", now);
            }

            if (_removalReserved.Contains(accountId))
            {
                return Rejected(accountId, "account-removing", now);
            }

            if (!IsRefreshable(state.Account))
            {
                return Rejected(accountId, "account-not-refreshable", now);
            }

            ApplyFailure(state, status, now);
            _cache.RecordFailure(accountId, status, now, code);
        }

        return QuotaSnapshot.Empty(accountId, now, status, code);
    }

    private void ApplyFailure(AccountState state, QuotaStatus status, DateTimeOffset now)
    {
        state.ConsecutiveFailures = Math.Min(state.ConsecutiveFailures + 1, 20);

        if (status is QuotaStatus.AuthRequired or QuotaStatus.IdentityUnverified)
        {
            state.AutomaticPaused = true;
        }

        state.NextDueUtc = now + ComputeBackoff(state.ConsecutiveFailures);
    }

    private TimeSpan ComputeBackoff(int consecutiveFailures)
    {
        var exponent = Math.Min(Math.Max(consecutiveFailures - 1, 0), 20);
        var ticks = _options.InitialBackoff.Ticks * Math.Pow(2, exponent);
        return TimeSpan.FromTicks((long)Math.Min(ticks, _options.MaxBackoff.Ticks));
    }

    // OWNER AUTHORIZATION 2026-12-16: linked accounts are refreshable before the verification
    // handshake completes, so an account whose profile was signed in can be read. A
    // removal-pending account never refreshes.
    private static bool IsRefreshable(Account account) =>
        account.RegistrationState is AccountRegistrationState.Active
            or AccountRegistrationState.PendingAuthentication
            or AccountRegistrationState.PendingVerification;

    private TimeSpan StaggerOffset(int index)
    {
        if (_options.StaggerBetweenAccounts == TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var staggerTicks = (decimal)_options.StaggerBetweenAccounts.Ticks;
        var intervalTicks = (decimal)_refreshInterval.Ticks;
        return TimeSpan.FromTicks((long)(staggerTicks * index % intervalTicks));
    }

    private void TrackReadLocked(Guid accountId, InFlightRefresh entry)
    {
        if (!_activeReads.TryGetValue(accountId, out var reads))
        {
            reads = new HashSet<InFlightRefresh>();
            _activeReads[accountId] = reads;
        }

        reads.Add(entry);
    }

    private InFlightRefresh[] GetActiveReadsLocked(Guid accountId) =>
        _activeReads.TryGetValue(accountId, out var reads)
            ? reads.ToArray()
            : Array.Empty<InFlightRefresh>();

    private void DropInFlightLocked(Guid accountId, List<InFlightRefresh> toCancel)
    {
        // Remove the joinable entry so a relink can start a fresh read, but keep it in
        // _activeReads until its task finishes so a concurrent removal drain still waits for it.
        if (_inFlight.Remove(accountId, out var entry))
        {
            toCancel.Add(entry);
        }
    }

    private static void Cancel(InFlightRefresh entry)
    {
        try
        {
            entry.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The refresh already finished; nothing to cancel.
        }
    }

    private static QuotaSnapshot Rejected(Guid accountId, string code, DateTimeOffset now) =>
        QuotaSnapshot.Empty(accountId, now, QuotaStatus.Failed, code);

    private static (QuotaStatus Status, string Code) MapException(Exception exception) => exception switch
    {
        AgyProcessTimeoutException => (QuotaStatus.Failed, "cli-timeout"),
        AgyOutputLimitExceededException => (QuotaStatus.Failed, "cli-output-limit"),
        AgyProcessContainmentException => (QuotaStatus.Failed, "cli-containment"),
        AgyProcessStartException => (QuotaStatus.Failed, "cli-start-failed"),
        CliExecutableValidationException => (QuotaStatus.Failed, "cli-invalid"),
        QuotaParseException => (QuotaStatus.Failed, "malformed-response"),
        UnauthorizedAccessException => (QuotaStatus.AuthRequired, "auth-required"),
        _ => (QuotaStatus.Failed, "provider-error")
    };

    private sealed class AccountState
    {
        public AccountState(Account account)
        {
            Account = account;
        }

        public Account Account { get; set; }

        public DateTimeOffset NextDueUtc { get; set; }

        public int ConsecutiveFailures { get; set; }

        public bool AutomaticPaused { get; set; }
    }

    private sealed class InFlightRefresh
    {
        public InFlightRefresh(CancellationToken callerToken)
        {
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            Completion = new TaskCompletionSource<QuotaSnapshot>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public CancellationTokenSource Cancellation { get; }

        public TaskCompletionSource<QuotaSnapshot> Completion { get; }

        public Task<QuotaSnapshot> Task => Completion.Task;
    }
}

/// <summary>
/// Raised when a manual refresh targets an account that is disabled, not Active, or reserved for
/// removal. The scheduler never starts a provider read for such an account.
/// </summary>
public sealed class AccountNotRefreshableException : Exception
{
    public AccountNotRefreshableException(Guid accountId, string reason)
        : base("The account is not eligible for refresh.")
    {
        AccountId = accountId;
        Reason = reason;
    }

    public Guid AccountId { get; }

    public string Reason { get; }
}
