using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>Provider-emitted identity, represented only by a one-way fingerprint.</summary>
public sealed record ProviderIdentity(string ProviderId, string Fingerprint);

public enum AccountIdentityVerificationOutcome
{
    Verified,
    Unavailable,
    Mismatch,
    Failed
}

public sealed record AccountIdentityVerificationResult(
    AccountIdentityVerificationOutcome Outcome,
    ProviderIdentity? Identity = null,
    string? DiagnosticCode = null,
    string? AccountAddress = null,
    string? PlanLabel = null)
{
    public static AccountIdentityVerificationResult Verified(ProviderIdentity identity) =>
        new(AccountIdentityVerificationOutcome.Verified, identity);

    /// <summary>
    /// Verified identity plus the address and plan label the provider recorded for this profile.
    /// Both are optional display metadata and never participate in accepting or rejecting the
    /// identity.
    /// </summary>
    public static AccountIdentityVerificationResult Verified(
        ProviderIdentity identity,
        string? accountAddress,
        string? planLabel) =>
        new(AccountIdentityVerificationOutcome.Verified, identity, null, accountAddress, planLabel);

    public static AccountIdentityVerificationResult Unavailable(string code) =>
        new(AccountIdentityVerificationOutcome.Unavailable, null, code);

    public static AccountIdentityVerificationResult Mismatch(string code = "identity-mismatch") =>
        new(AccountIdentityVerificationOutcome.Mismatch, null, code);

    public static AccountIdentityVerificationResult Failed(string code = "identity-error") =>
        new(AccountIdentityVerificationOutcome.Failed, null, code);
}

/// <summary>
/// Establishes the provider identity stored in one isolated profile. A display name or profile
/// folder name is never sufficient. The production implementation is unavailable because no
/// documented identity signal tied to an approved query context has been authorized.
/// </summary>
public interface IAccountIdentityVerifier
{
    Task<AccountIdentityVerificationResult> VerifyAsync(
        Account account,
        ProfileContext profile,
        CancellationToken cancellationToken);
}

/// <summary>
/// Production identity placeholder. The verified CLI payload contains no account identity, and
/// the alternative profile-log mechanism is undocumented and not owner-approved. Returning
/// "unavailable" keeps every affected reading in the identity-unverified state instead of
/// guessing attribution.
/// </summary>
public sealed class UnavailableAccountIdentityVerifier : IAccountIdentityVerifier
{
    public Task<AccountIdentityVerificationResult> VerifyAsync(
        Account account,
        ProfileContext profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(
            AccountIdentityVerificationResult.Unavailable("identity-mechanism-not-approved"));
    }
}

/// <summary>Identity evidence bound to one specific quota-read invocation.</summary>
public sealed record ProviderIdentityEvidence(
    string ProviderId,
    string Fingerprint,
    string ProfileMarker);

public enum ProviderIdentityEvidenceOutcome
{
    Available,
    Unavailable,
    Invalid
}

public sealed record ProviderIdentityEvidenceResult(
    ProviderIdentityEvidenceOutcome Outcome,
    ProviderIdentityEvidence? Evidence = null,
    string? DiagnosticCode = null)
{
    public static ProviderIdentityEvidenceResult Available(ProviderIdentityEvidence evidence) =>
        new(ProviderIdentityEvidenceOutcome.Available, evidence);

    public static ProviderIdentityEvidenceResult Unavailable(string code) =>
        new(ProviderIdentityEvidenceOutcome.Unavailable, null, code);

    public static ProviderIdentityEvidenceResult Invalid(string code = "identity-evidence-invalid") =>
        new(ProviderIdentityEvidenceOutcome.Invalid, null, code);
}

/// <summary>
/// Reads evidence that must be produced by the same process invocation as the quota payload
/// and must agree with the identity recorded for the profile. The run nonce binds the evidence
/// to that invocation, so evidence from an earlier read or another account cannot be replayed.
/// </summary>
public interface IProviderIdentityEvidenceSource
{
    Task<ProviderIdentityEvidenceResult> ReadAsync(
        Account account,
        ProfileContext profile,
        string runNonce,
        CancellationToken cancellationToken);
}

/// <summary>
/// Production evidence placeholder. No approved mechanism proves which account an
/// <c>agy usage --json</c> invocation actually belongs to, so quota data cannot be attributed
/// and is never shown as a successful reading.
/// </summary>
public sealed class UnavailableProviderIdentityEvidenceSource : IProviderIdentityEvidenceSource
{
    public Task<ProviderIdentityEvidenceResult> ReadAsync(
        Account account,
        ProfileContext profile,
        string runNonce,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(
            ProviderIdentityEvidenceResult.Unavailable("identity-evidence-not-approved"));
    }
}
