using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests.Support;

internal sealed class SyntheticAuthenticationService : IAccountAuthenticationService
{
    public string ProviderId => ProviderIds.Antigravity;

    public AccountAuthenticationOutcome Outcome { get; set; } = AccountAuthenticationOutcome.Succeeded;

    public string? Seed { get; set; }

    public string? LastFingerprint { get; private set; }

    public string? LastMarker { get; private set; }

    public int CallCount { get; private set; }

    public Task<AccountAuthenticationResult> AuthenticateAsync(
        AccountAuthenticationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        CallCount++;

        var result = Outcome switch
        {
            AccountAuthenticationOutcome.Succeeded => AccountAuthenticationResult.Succeeded(),
            AccountAuthenticationOutcome.AuthenticationRequired =>
                AccountAuthenticationResult.AuthenticationRequired(),
            AccountAuthenticationOutcome.ProviderAuthorizationRequired =>
                AccountAuthenticationResult.ProviderAuthorizationRequired(),
            _ => AccountAuthenticationResult.Failed("synthetic-authentication-failed")
        };

        if (Outcome != AccountAuthenticationOutcome.Succeeded)
        {
            return Task.FromResult(result);
        }

        var seed = Seed ?? SyntheticProfileIdentity.CreateSeed();
        var marker = SyntheticProfileIdentity.CreateMarker();
        var fingerprint = SyntheticProfileIdentity.FingerprintFor(seed);

        SyntheticProfileIdentity.WriteIdentity(
            context.ProfileDirectory,
            context.ProviderId,
            fingerprint,
            marker);

        LastFingerprint = fingerprint;
        LastMarker = marker;

        return Task.FromResult(result);
    }
}

internal sealed class SyntheticIdentityVerifier : IAccountIdentityVerifier
{
    public AccountIdentityVerificationOutcome Outcome { get; set; } =
        AccountIdentityVerificationOutcome.Verified;

    public string? FingerprintOverride { get; set; }

    public Task<AccountIdentityVerificationResult> VerifyAsync(
        Account account,
        ProfileContext profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        switch (Outcome)
        {
            case AccountIdentityVerificationOutcome.Unavailable:
                return Task.FromResult(
                    AccountIdentityVerificationResult.Unavailable("synthetic-identity-unavailable"));

            case AccountIdentityVerificationOutcome.Mismatch:
                return Task.FromResult(
                    AccountIdentityVerificationResult.Mismatch());

            case AccountIdentityVerificationOutcome.Failed:
                return Task.FromResult(
                    AccountIdentityVerificationResult.Failed());

            case AccountIdentityVerificationOutcome.Verified:
                break;

            default:
                return Task.FromResult(
                    AccountIdentityVerificationResult.Failed());
        }

        var record = SyntheticProfileIdentity.ReadIdentity(profile.DirectoryPath);
        if (record is null)
        {
            return Task.FromResult(
                AccountIdentityVerificationResult.Unavailable("synthetic-identity-missing"));
        }

        if (!string.Equals(record.ProviderId, account.ProviderId, StringComparison.Ordinal)
            || !string.Equals(record.ProfileDirectory, profile.DirectoryName, StringComparison.Ordinal))
        {
            return Task.FromResult(
                AccountIdentityVerificationResult.Mismatch("synthetic-profile-mismatch"));
        }

        var fingerprint = FingerprintOverride ?? record.Fingerprint;
        if (!Account.IsValidIdentityFingerprint(fingerprint))
        {
            return Task.FromResult(
                AccountIdentityVerificationResult.Failed("synthetic-identity-invalid"));
        }

        return Task.FromResult(AccountIdentityVerificationResult.Verified(
            new ProviderIdentity(record.ProviderId, fingerprint)));
    }
}

internal sealed class SyntheticIdentityEvidenceSource : IProviderIdentityEvidenceSource
{
    public ProviderIdentityEvidenceOutcome Outcome { get; set; } =
        ProviderIdentityEvidenceOutcome.Available;

    public string? FingerprintOverride { get; set; }

    public Task<ProviderIdentityEvidenceResult> ReadAsync(
        Account account,
        ProfileContext profile,
        string runNonce,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        switch (Outcome)
        {
            case ProviderIdentityEvidenceOutcome.Unavailable:
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Unavailable("synthetic-evidence-unavailable"));

            case ProviderIdentityEvidenceOutcome.Invalid:
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid());

            case ProviderIdentityEvidenceOutcome.Available:
                break;

            default:
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid());
        }

        var identity = SyntheticProfileIdentity.ReadIdentity(profile.DirectoryPath);
        if (identity is null)
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Invalid("synthetic-identity-missing"));
        }

        if (!string.Equals(identity.ProviderId, account.ProviderId, StringComparison.Ordinal)
            || !string.Equals(identity.ProfileDirectory, profile.DirectoryName, StringComparison.Ordinal))
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Invalid("synthetic-profile-mismatch"));
        }

        var run = SyntheticProfileIdentity.ReadRun(profile.DirectoryPath);
        if (run is null)
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Invalid("synthetic-run-missing"));
        }

        if (!string.Equals(run.RunNonce, runNonce, StringComparison.Ordinal))
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Invalid("synthetic-run-nonce-mismatch"));
        }

        if (!string.Equals(run.ProviderId, identity.ProviderId, StringComparison.Ordinal)
            || !string.Equals(run.ProfileMarker, identity.ProfileMarker, StringComparison.Ordinal))
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Invalid("synthetic-run-mismatch"));
        }

        var fingerprint = FingerprintOverride ?? run.Fingerprint;
        if (!Account.IsValidIdentityFingerprint(fingerprint))
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Invalid("synthetic-fingerprint-invalid"));
        }

        return Task.FromResult(ProviderIdentityEvidenceResult.Available(
            new ProviderIdentityEvidence(run.ProviderId, fingerprint, identity.ProfileMarker)));
    }
}

internal sealed class SyntheticQuotaEnvironmentFactory : IQuotaReadEnvironmentFactory
{
    public string Scenario { get; set; } = "success";

    public string? Payload { get; set; }

    public Func<Account, string?>? PayloadFactory { get; set; }

    public Dictionary<string, string> Extra { get; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> Create(
        Account account,
        ProfileContext profile,
        string runNonce)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);

        var identity = SyntheticProfileIdentity.ReadIdentity(profile.DirectoryPath)
            ?? throw new InvalidOperationException("The synthetic identity record is missing.");

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TESTCLI_SCENARIO"] = Scenario,
            ["TESTCLI_PROVIDER"] = identity.ProviderId,
            ["TESTCLI_RUN_FILE"] = Path.Combine(
                profile.DirectoryPath,
                SyntheticProfileIdentity.RunFileName),
            ["TESTCLI_RUN_NONCE"] = runNonce,
            ["TESTCLI_IDENTITY_FINGERPRINT"] = identity.Fingerprint,
            ["TESTCLI_PROFILE_MARKER"] = identity.ProfileMarker
        };

        var payload = PayloadFactory?.Invoke(account) ?? Payload;
        if (payload is not null)
        {
            environment["TESTCLI_PAYLOAD"] = payload;
        }

        foreach (var pair in Extra)
        {
            environment[pair.Key] = pair.Value;
        }

        return environment;
    }
}
