using System.Security.Cryptography;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Read-only Antigravity quota source. It runs only the approved CLI with the fixed
/// <c>usage --json</c> argument list in the account's isolated profile directory, parses the
/// verified envelope, and accepts the result only when invocation-bound identity evidence
/// matches the account's recorded fingerprint. Every other outcome is reported as a state
/// without quota groups, so data can never be attributed to the wrong account.
/// </summary>
public sealed class AntigravityQuotaProvider : IQuotaProvider
{
    private readonly AgyProcessRunner _runner;
    private readonly ProfileManager _profiles;
    private readonly IProviderIdentityEvidenceSource _identityEvidence;
    private readonly IQuotaReadEnvironmentFactory _environmentFactory;
    private readonly ProviderIntegrationApproval _approval;
    private readonly TimeProvider _timeProvider;

    public AntigravityQuotaProvider(
        AgyProcessRunner runner,
        ProfileManager profiles,
        IProviderIdentityEvidenceSource identityEvidence,
        IQuotaReadEnvironmentFactory environmentFactory,
        ProviderIntegrationApproval approval,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(identityEvidence);
        ArgumentNullException.ThrowIfNull(environmentFactory);
        ArgumentNullException.ThrowIfNull(approval);

        _runner = runner;
        _profiles = profiles;
        _identityEvidence = identityEvidence;
        _environmentFactory = environmentFactory;
        _approval = approval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string ProviderId => ProviderIds.Antigravity;

    public async Task<QuotaSnapshot> ReadQuotaAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        account.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The account belongs to a different provider.", nameof(account));
        }

        if (!_approval.IntegrationApproved)
        {
            return QuotaSnapshot.Empty(
                account.Id,
                _timeProvider.GetUtcNow(),
                QuotaStatus.Unsupported,
                "provider-authorization-required");
        }

        switch (account.RegistrationState)
        {
            // OWNER AUTHORIZATION 2026-12-16: a linked account that has not finished the
            // verification handshake is still read, because the owner accepted that risk in
            // writing. The reading stays isolated to this account's own profile either way.
            case AccountRegistrationState.PendingAuthentication:
            case AccountRegistrationState.PendingVerification:
            case AccountRegistrationState.Active:
                break;

            case AccountRegistrationState.RemovalPending:
                return State(account, QuotaStatus.Failed, "account-removal-pending");

            default:
                throw new ArgumentException("The account registration state is invalid.", nameof(account));
        }

        // Identity is required only when the account already recorded one. A linked account
        // without a recorded fingerprint is read from its own isolated profile, and the
        // evidence source still refuses a credential whose hash contradicts a recorded one.
        if (account.IdentityFingerprint is not null
            && account.IdentityState != AccountIdentityState.Verified)
        {
            return State(account, QuotaStatus.IdentityUnverified, "account-identity-unverified");
        }

        ProfileContext profile;

        try
        {
            profile = _profiles.OpenProfileDirectory(account);
        }
        catch (ProfileNotFoundException)
        {
            return State(account, QuotaStatus.AuthRequired, "profile-missing");
        }
        catch (ProfilePathException)
        {
            return State(account, QuotaStatus.Failed, "profile-invalid");
        }

        var runNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var environment = _environmentFactory.Create(account, profile, runNonce)
            ?? throw new InvalidOperationException("The quota read environment was not created.");

        var result = await _runner
            .ReadUsageAsync(profile.DirectoryPath, environment, cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return State(account, QuotaStatus.Failed, "cli-exit");
        }

        ProviderIdentityEvidenceResult evidence;

        try
        {
            evidence = await _identityEvidence
                .ReadAsync(account, profile, runNonce, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return State(account, QuotaStatus.IdentityUnverified, "identity-evidence-error");
        }

        switch (evidence.Outcome)
        {
            case ProviderIdentityEvidenceOutcome.Unavailable:
                return State(
                    account,
                    QuotaStatus.IdentityUnverified,
                    evidence.DiagnosticCode ?? "identity-evidence-unavailable");

            case ProviderIdentityEvidenceOutcome.Invalid:
                return State(
                    account,
                    QuotaStatus.IdentityUnverified,
                    evidence.DiagnosticCode ?? "identity-evidence-invalid");

            case ProviderIdentityEvidenceOutcome.Available:
                break;

            default:
                return State(account, QuotaStatus.IdentityUnverified, "identity-evidence-invalid");
        }

        var identity = evidence.Evidence
            ?? throw new InvalidOperationException("Available evidence contained no identity.");

        if (!string.Equals(identity.ProviderId, account.ProviderId, StringComparison.Ordinal))
        {
            return State(account, QuotaStatus.IdentityUnverified, "identity-provider-mismatch");
        }

        if (!string.Equals(identity.Fingerprint, account.IdentityFingerprint, StringComparison.Ordinal))
        {
            return State(account, QuotaStatus.IdentityUnverified, "identity-mismatch");
        }

        // Only after attribution is proven is the quota payload parsed. A mismatched or
        // unverifiable invocation can therefore never contribute quota groups.
        return UsageJsonParser.Parse(result.StandardOutput, account.Id, _timeProvider.GetUtcNow());
    }

    private QuotaSnapshot State(Account account, QuotaStatus status, string diagnosticCode) =>
        QuotaSnapshot.Empty(account.Id, _timeProvider.GetUtcNow(), status, diagnosticCode);
}
