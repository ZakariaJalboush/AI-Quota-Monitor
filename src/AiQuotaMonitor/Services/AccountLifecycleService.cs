using System.IO;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Services;

public enum AccountLifecycleOutcome
{
    PendingAuthentication,
    AuthenticationRequired,
    PendingVerification,
    Verified,
    IdentityUnverified,
    DuplicateIdentity,
    RemovalPending,
    Removed,
    NotFound,
    Failed
}

public sealed record AccountLifecycleResult(
    AccountLifecycleOutcome Outcome,
    Account? Account = null,
    string? DiagnosticCode = null);

/// <summary>
/// Drives one account through link, verification, and removal:
/// <c>(new) -> PendingAuthentication -> PendingVerification -> Active</c>.
/// Any state can move to <c>RemovalPending</c>, which is persisted before app-owned profile
/// data is deleted so an interrupted removal can be retried safely. Metadata writes are
/// serialized by <see cref="AccountStore.Update"/>, and state transitions re-check the
/// expected state inside that lock so concurrent operations cannot skip a step.
/// </summary>
public sealed class AccountLifecycleService
{
    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(45);

    private readonly AccountStore _store;
    private readonly ProfileManager _profiles;
    private readonly IAccountAuthenticationService _authentication;
    private readonly IAccountIdentityVerifier _identityVerifier;
    private readonly IAccountRefreshDrain _refreshDrain;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _drainTimeout;

    private readonly object _removalLocksSync = new();
    private readonly Dictionary<Guid, SemaphoreSlim> _removalLocks = new();

    public AccountLifecycleService(
        AccountStore store,
        ProfileManager profiles,
        IAccountAuthenticationService authentication,
        IAccountIdentityVerifier identityVerifier,
        IAccountRefreshDrain refreshDrain,
        TimeProvider? timeProvider = null,
        TimeSpan? drainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(authentication);
        ArgumentNullException.ThrowIfNull(identityVerifier);
        ArgumentNullException.ThrowIfNull(refreshDrain);

        _store = store;
        _profiles = profiles;
        _authentication = authentication;
        _identityVerifier = identityVerifier;
        _refreshDrain = refreshDrain;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _drainTimeout = drainTimeout ?? DefaultDrainTimeout;

        if (_drainTimeout <= TimeSpan.Zero || _drainTimeout > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(drainTimeout),
                "The drain timeout must be positive and at most one day.");
        }
    }

    /// <summary>
    /// Creates disabled metadata and an isolated, current-user-only profile directory.
    /// No provider call and no authentication starts here.
    /// </summary>
    public Task<AccountLifecycleResult> BeginRegistrationAsync(
        string displayName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var account = new Account
        {
            Id = Guid.NewGuid(),
            DisplayName = displayName,
            ProviderId = _authentication.ProviderId,
            ProfileDirectoryName = string.Empty,
            IdentityState = AccountIdentityState.Unverified,
            RegistrationState = AccountRegistrationState.PendingAuthentication,
            CreatedUtc = _timeProvider.GetUtcNow(),
            IsEnabled = false
        };

        account = Copy(
            account,
            profileDirectoryName: account.Id.ToString("N"));

        try
        {
            account.Validate();
        }
        catch (ArgumentException)
        {
            return Task.FromResult(new AccountLifecycleResult(
                AccountLifecycleOutcome.Failed,
                null,
                "invalid-display-name"));
        }

        try
        {
            _profiles.EnsureProfileDirectory(account);
        }
        catch (ProfilePathException)
        {
            return Task.FromResult(new AccountLifecycleResult(
                AccountLifecycleOutcome.Failed,
                null,
                "profile-unavailable"));
        }
        catch (IOException)
        {
            return Task.FromResult(new AccountLifecycleResult(
                AccountLifecycleOutcome.Failed,
                null,
                "profile-unavailable"));
        }
        catch (UnauthorizedAccessException)
        {
            return Task.FromResult(new AccountLifecycleResult(
                AccountLifecycleOutcome.Failed,
                null,
                "profile-unavailable"));
        }

        try
        {
            _store.Update(current =>
            {
                if (current.Any(existing => existing.Id == account.Id))
                {
                    throw new DuplicateRegistrationException();
                }

                return current.Append(account).ToArray();
            });
        }
        catch (DuplicateRegistrationException)
        {
            TryDeleteProfile(account);
            return Task.FromResult(new AccountLifecycleResult(
                AccountLifecycleOutcome.Failed,
                null,
                "duplicate-account"));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            TryDeleteProfile(account);
            return Task.FromResult(new AccountLifecycleResult(
                AccountLifecycleOutcome.Failed,
                null,
                "store-unavailable"));
        }

        return Task.FromResult(new AccountLifecycleResult(
            AccountLifecycleOutcome.PendingAuthentication,
            account));
    }

    /// <summary>
    /// Invokes the injected authentication abstraction for one pending account. The production
    /// implementation refuses because provider authorization is not established; tests use a
    /// synthetic implementation. A successful call only advances to identity verification.
    /// </summary>
    public async Task<AccountLifecycleResult> AuthenticateAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var account = LoadAccount(accountId, out var loadError);
        if (loadError is not null)
        {
            return Failed(loadError);
        }

        if (account is null)
        {
            return new AccountLifecycleResult(AccountLifecycleOutcome.NotFound);
        }

        switch (account.RegistrationState)
        {
            case AccountRegistrationState.Active:
                return new AccountLifecycleResult(AccountLifecycleOutcome.Verified, account);

            case AccountRegistrationState.PendingVerification:
                return new AccountLifecycleResult(AccountLifecycleOutcome.PendingVerification, account);

            case AccountRegistrationState.RemovalPending:
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.RemovalPending,
                    account,
                    "account-removing");

            case AccountRegistrationState.PendingAuthentication:
                break;

            default:
                return Failed("invalid-state");
        }

        ProfileContext profile;

        try
        {
            profile = _profiles.EnsureProfileDirectory(account);
        }
        catch (Exception ex) when (ex is ProfilePathException or IOException or UnauthorizedAccessException)
        {
            return Failed("profile-unavailable");
        }

        AccountAuthenticationResult authentication;

        try
        {
            authentication = await _authentication
                .AuthenticateAsync(
                    new AccountAuthenticationContext(
                        account.Id,
                        account.ProviderId,
                        profile.DirectoryPath,
                        profile.ScratchDirectoryPath),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Failed("authentication-error");
        }

        switch (authentication.Outcome)
        {
            case AccountAuthenticationOutcome.Succeeded:
                try
                {
                    var updated = Transition(
                        account.Id,
                        AccountRegistrationState.PendingAuthentication,
                        current => Copy(
                            current,
                            registrationState: AccountRegistrationState.PendingVerification,
                            isEnabled: false));

                    return new AccountLifecycleResult(
                        AccountLifecycleOutcome.PendingVerification,
                        updated);
                }
                catch (TransitionException)
                {
                    return Failed("account-changed");
                }
                catch (DuplicateIdentityException)
                {
                    return Failed("duplicate-identity");
                }
                catch (InvalidDataException)
                {
                    return Failed("store-rejected");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Failed("store-unavailable");
                }

            case AccountAuthenticationOutcome.AuthenticationRequired:
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.AuthenticationRequired,
                    account,
                    authentication.DiagnosticCode ?? "authentication-required");

            case AccountAuthenticationOutcome.ProviderAuthorizationRequired:
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.AuthenticationRequired,
                    account,
                    "provider-authorization-required");

            case AccountAuthenticationOutcome.Failed:
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.Failed,
                    account,
                    authentication.DiagnosticCode ?? "authentication-error");

            default:
                return Failed("authentication-error");
        }
    }

    /// <summary>
    /// Verifies the provider identity recorded in the isolated profile. Registration succeeds
    /// only when the verifier returns a fingerprint and no other account already owns it.
    /// </summary>
    public async Task<AccountLifecycleResult> VerifyAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var account = LoadAccount(accountId, out var loadError);
        if (loadError is not null)
        {
            return Failed(loadError);
        }

        if (account is null)
        {
            return new AccountLifecycleResult(AccountLifecycleOutcome.NotFound);
        }

        switch (account.RegistrationState)
        {
            case AccountRegistrationState.Active:
                return new AccountLifecycleResult(AccountLifecycleOutcome.Verified, account);

            case AccountRegistrationState.RemovalPending:
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.RemovalPending,
                    account,
                    "account-removing");

            case AccountRegistrationState.PendingVerification:
                break;

            case AccountRegistrationState.PendingAuthentication:
                return Failed("invalid-state");

            default:
                return Failed("invalid-state");
        }

        ProfileContext profile;

        try
        {
            profile = _profiles.OpenProfileDirectory(account);
        }
        catch (ProfileNotFoundException)
        {
            return IdentityUnverified(account, "profile-missing");
        }
        catch (ProfilePathException)
        {
            return Failed("profile-invalid");
        }

        AccountIdentityVerificationResult verification;

        try
        {
            verification = await _identityVerifier
                .VerifyAsync(account, profile, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return IdentityUnverified(account, "identity-error");
        }

        switch (verification.Outcome)
        {
            case AccountIdentityVerificationOutcome.Verified:
                break;

            case AccountIdentityVerificationOutcome.Unavailable:
                return IdentityUnverified(
                    account,
                    verification.DiagnosticCode ?? "identity-unavailable");

            case AccountIdentityVerificationOutcome.Mismatch:
                return IdentityUnverified(
                    account,
                    verification.DiagnosticCode ?? "identity-mismatch");

            case AccountIdentityVerificationOutcome.Failed:
                return IdentityUnverified(
                    account,
                    verification.DiagnosticCode ?? "identity-error");

            default:
                return IdentityUnverified(account, "identity-error");
        }

        var identity = verification.Identity;
        if (identity is null)
        {
            return IdentityUnverified(account, "identity-missing");
        }

        if (!string.Equals(identity.ProviderId, account.ProviderId, StringComparison.Ordinal))
        {
            return IdentityUnverified(account, "identity-provider-mismatch");
        }

        if (!Account.IsValidIdentityFingerprint(identity.Fingerprint))
        {
            return IdentityUnverified(account, "identity-invalid");
        }

        if (account.IdentityFingerprint is not null
            && !string.Equals(account.IdentityFingerprint, identity.Fingerprint, StringComparison.Ordinal))
        {
            return IdentityUnverified(account, "identity-mismatch");
        }

        var verifiedUtc = _timeProvider.GetUtcNow();

        try
        {
            var updated = Transition(
                account.Id,
                AccountRegistrationState.PendingVerification,
                current => Copy(
                    current,
                    registrationState: AccountRegistrationState.Active,
                    identityState: AccountIdentityState.Verified,
                    identityFingerprint: identity.Fingerprint,
                    lastVerifiedUtc: verifiedUtc,
                    accountAddress: verification.AccountAddress,
                    planLabel: verification.PlanLabel,
                    isEnabled: true));

            return new AccountLifecycleResult(AccountLifecycleOutcome.Verified, updated);
        }
        catch (DuplicateIdentityException)
        {
            return new AccountLifecycleResult(
                AccountLifecycleOutcome.DuplicateIdentity,
                account,
                "duplicate-identity");
        }
        catch (TransitionException)
        {
            return Failed("account-changed");
        }
        catch (InvalidDataException)
        {
            return Failed("store-rejected");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed("store-unavailable");
        }
    }

    /// <summary>
    /// Removes one app-owned association. The account is reserved before metadata is marked
    /// removal-pending and disabled, so no new manual or automatic refresh can start between the
    /// state snapshot and the drain. Profile deletion happens only after the scheduler has
    /// canceled and awaited any in-flight provider read. A failed persistence releases the
    /// reservation; a failed, canceled or timed-out drain keeps RemovalPending and the profile
    /// directory for a safe retry. No other application session, IDE profile, or provider
    /// process is opened or modified.
    /// </summary>
    public async Task<AccountLifecycleResult> RemoveAsync(
        Guid accountId,
        bool deleteProfileData,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var gate = GetRemovalGate(accountId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await RemoveCoreAsync(accountId, deleteProfileData, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AccountLifecycleResult> RemoveCoreAsync(
        Guid accountId,
        bool deleteProfileData,
        CancellationToken cancellationToken)
    {
        var account = LoadAccount(accountId, out var loadError);
        if (loadError is not null)
        {
            return Failed(loadError);
        }

        if (account is null)
        {
            return new AccountLifecycleResult(AccountLifecycleOutcome.NotFound);
        }

        if (!_refreshDrain.TryReserveRemoval(accountId))
        {
            return Failed("removal-in-progress");
        }

        try
        {
            if (account.RegistrationState != AccountRegistrationState.RemovalPending)
            {
                try
                {
                    account = Transition(
                        account.Id,
                        account.RegistrationState,
                        current => Copy(
                            current,
                            registrationState: AccountRegistrationState.RemovalPending,
                            isEnabled: false));
                }
                catch (TransitionException)
                {
                    return Failed("account-changed");
                }
                catch (InvalidDataException)
                {
                    return Failed("store-rejected");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Failed("store-unavailable");
                }
            }

            using var drainCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCancellation.CancelAfter(_drainTimeout);

            try
            {
                await _refreshDrain
                    .DrainAsync(accountId, drainCancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.RemovalPending,
                    account,
                    "drain-timeout");
            }
            catch (Exception)
            {
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.RemovalPending,
                    account,
                    "drain-failed");
            }

            if (deleteProfileData)
            {
                try
                {
                    _profiles.DeleteProfileDirectory(account);
                }
                catch (Exception ex) when (ex is ProfilePathException or IOException or UnauthorizedAccessException)
                {
                    return new AccountLifecycleResult(
                        AccountLifecycleOutcome.RemovalPending,
                        account,
                        "profile-delete-failed");
                }
            }

            try
            {
                _store.Update(current => current.Where(existing => existing.Id != account.Id).ToArray());
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return new AccountLifecycleResult(
                    AccountLifecycleOutcome.RemovalPending,
                    account,
                    "store-unavailable");
            }

            return new AccountLifecycleResult(
                AccountLifecycleOutcome.Removed,
                account,
                deleteProfileData ? null : "profile-retained");
        }
        finally
        {
            _refreshDrain.ReleaseRemovalReservation(accountId);
        }
    }

    /// <summary>
    /// Serializes removal attempts for one account. The gate is intentionally kept for the
    /// lifetime of the service: a removed account can still have a retry racing with another
    /// caller, and the metadata store is the only durable source of truth.
    /// </summary>
    private SemaphoreSlim GetRemovalGate(Guid accountId)
    {
        lock (_removalLocksSync)
        {
            if (!_removalLocks.TryGetValue(accountId, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _removalLocks[accountId] = gate;
            }

            return gate;
        }
    }

    private Account? LoadAccount(Guid accountId, out string? error)
    {
        if (accountId == Guid.Empty)
        {
            error = "invalid-account-id";
            return null;
        }

        try
        {
            error = null;
            return _store.Load().FirstOrDefault(account => account.Id == accountId);
        }
        catch (InvalidDataException)
        {
            error = "store-corrupt";
            return null;
        }
        catch (IOException)
        {
            error = "store-unavailable";
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            error = "store-unavailable";
            return null;
        }
    }

    private Account Transition(
        Guid accountId,
        AccountRegistrationState expectedState,
        Func<Account, Account> transform)
    {
        Account? updated = null;

        _store.Update(current =>
        {
            var index = -1;
            for (var i = 0; i < current.Count; i++)
            {
                if (current[i].Id == accountId)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                throw new TransitionException();
            }

            var existing = current[index];
            if (existing.RegistrationState != expectedState)
            {
                throw new TransitionException();
            }

            var next = transform(existing);
            next.Validate();

            // Two signals are required to agree before a profile counts as a new account. The
            // fingerprint alone is not enough: the CLI rewrites the credential file (its expiry
            // and tokens change), so the same Google account can produce a different fingerprint
            // on a second sign-in. A matching recorded address rejects that case.
            if (current.Any(other => other.Id != next.Id && DescribeDuplicate(other, next) is not null))
            {
                throw new DuplicateIdentityException();
            }

            var copy = current.ToArray();
            copy[index] = next;
            updated = next;
            return copy;
        });

        return updated ?? throw new TransitionException();
    }

    /// <summary>
    /// Re-runs the provider's interactive login and identity verification for an already-Active
    /// account so the owner can refresh an expired session or pull an updated subscription tier
    /// (<c>tier_display_name</c>) without removing and re-adding the account.
    /// </summary>
    public async Task<AccountLifecycleResult> ReauthenticateAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var account = LoadAccount(accountId, out var loadError);
        if (loadError is not null)
            return Failed(loadError);

        if (account is null)
            return new AccountLifecycleResult(AccountLifecycleOutcome.NotFound);

        if (account.RegistrationState != AccountRegistrationState.Active)
            return await AuthenticateAsync(accountId, cancellationToken).ConfigureAwait(false);

        ProfileContext profile;
        try
        {
            profile = _profiles.EnsureProfileDirectory(account);
        }
        catch (Exception ex) when (ex is ProfilePathException or IOException or UnauthorizedAccessException)
        {
            return Failed("profile-unavailable");
        }

        AccountAuthenticationResult authentication;
        try
        {
            authentication = await _authentication
                .AuthenticateAsync(
                    new AccountAuthenticationContext(
                        account.Id,
                        account.ProviderId,
                        profile.DirectoryPath,
                        profile.ScratchDirectoryPath),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Failed("authentication-error");
        }

        if (authentication.Outcome != AccountAuthenticationOutcome.Succeeded)
        {
            return authentication.Outcome switch
            {
                AccountAuthenticationOutcome.AuthenticationRequired => new AccountLifecycleResult(
                    AccountLifecycleOutcome.AuthenticationRequired,
                    account,
                    authentication.DiagnosticCode ?? "authentication-required"),
                AccountAuthenticationOutcome.ProviderAuthorizationRequired => new AccountLifecycleResult(
                    AccountLifecycleOutcome.AuthenticationRequired,
                    account,
                    "provider-authorization-required"),
                _ => new AccountLifecycleResult(
                    AccountLifecycleOutcome.Failed,
                    account,
                    authentication.DiagnosticCode ?? "authentication-error")
            };
        }

        AccountIdentityVerificationResult verification;
        try
        {
            verification = await _identityVerifier
                .VerifyAsync(account, profile, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Failed("verification-error");
        }

        if (verification.Outcome != AccountIdentityVerificationOutcome.Verified || verification.Identity is null)
        {
            return IdentityUnverified(account, verification.DiagnosticCode ?? "identity-unavailable");
        }

        var identity = verification.Identity;
        if (!string.Equals(identity.ProviderId, account.ProviderId, StringComparison.Ordinal))
        {
            return IdentityUnverified(account, "identity-provider-mismatch");
        }

        var verifiedUtc = _timeProvider.GetUtcNow();
        try
        {
            var updated = Transition(
                account.Id,
                AccountRegistrationState.Active,
                current => Copy(
                    current,
                    identityState: AccountIdentityState.Verified,
                    identityFingerprint: identity.Fingerprint,
                    lastVerifiedUtc: verifiedUtc,
                    accountAddress: verification.AccountAddress,
                    planLabel: verification.PlanLabel,
                    isEnabled: true));

            return new AccountLifecycleResult(AccountLifecycleOutcome.Verified, updated);
        }
        catch (DuplicateIdentityException)
        {
            return new AccountLifecycleResult(
                AccountLifecycleOutcome.DuplicateIdentity,
                account,
                "duplicate-identity");
        }
        catch (TransitionException)
        {
            return Failed("account-changed");
        }
        catch (InvalidDataException)
        {
            return Failed("store-rejected");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed("store-unavailable");
        }
    }

    private static Account Copy(
        Account source,
        string? profileDirectoryName = null,
        AccountRegistrationState? registrationState = null,
        AccountIdentityState? identityState = null,
        string? identityFingerprint = null,
        DateTimeOffset? lastVerifiedUtc = null,
        string? accountAddress = null,
        string? planLabel = null,
        bool? isEnabled = null)
    {
        return new Account
        {
            Id = source.Id,
            DisplayName = source.DisplayName,
            ProviderId = source.ProviderId,
            ProfileDirectoryName = profileDirectoryName ?? source.ProfileDirectoryName,
            IdentityFingerprint = identityFingerprint ?? source.IdentityFingerprint,
            AccountAddress = accountAddress ?? source.AccountAddress,
            PlanLabel = planLabel ?? source.PlanLabel,
            IdentityState = identityState ?? source.IdentityState,
            RegistrationState = registrationState ?? source.RegistrationState,
            CreatedUtc = source.CreatedUtc,
            LastVerifiedUtc = lastVerifiedUtc ?? source.LastVerifiedUtc,
            IsEnabled = isEnabled ?? source.IsEnabled
        };
    }

    private void TryDeleteProfile(Account account)
    {
        try
        {
            _profiles.DeleteProfileDirectory(account);
        }
        catch (Exception ex) when (ex is ProfilePathException or IOException or UnauthorizedAccessException)
        {
            // A directory created moments ago and never authenticated contains no credentials.
        }
    }

    private static AccountLifecycleResult Failed(string code) =>
        new(AccountLifecycleOutcome.Failed, null, code);

    private static AccountLifecycleResult IdentityUnverified(Account account, string code) =>
        new(AccountLifecycleOutcome.IdentityUnverified, account, code);

    private sealed class TransitionException : Exception;

    /// <summary>
    /// Returns a reason when <paramref name="candidate"/> would duplicate <paramref name="other"/>
    /// for the same provider: identical fingerprint, or identical recorded address.
    /// </summary>
    private static string? DescribeDuplicate(Account other, Account candidate)
    {
        if (!string.Equals(other.ProviderId, candidate.ProviderId, StringComparison.Ordinal))
        {
            return null;
        }

        if (candidate.IdentityFingerprint is not null
            && string.Equals(other.IdentityFingerprint, candidate.IdentityFingerprint,
                StringComparison.OrdinalIgnoreCase))
        {
            return "identity";
        }

        return candidate.AccountAddress is not null
            && string.Equals(other.AccountAddress, candidate.AccountAddress,
                StringComparison.OrdinalIgnoreCase)
            ? "address"
            : null;
    }

    private sealed class DuplicateIdentityException : Exception;

    private sealed class DuplicateRegistrationException : Exception;
}
