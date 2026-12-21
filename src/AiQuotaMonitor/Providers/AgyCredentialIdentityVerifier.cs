using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Establishes identity from the credential file the provider CLI wrote inside one isolated
/// profile.
/// OWNER AUTHORIZATION 2026-12-16: the owner authorized using this mechanism in writing. The
/// fingerprint is a SHA-256 of the CLI's own credential file, so two profiles that signed in as
/// the same Google account produce the same fingerprint and are rejected as duplicates, while
/// two different accounts produce different fingerprints. The residual risk is a CLI that wrote
/// a credential outside the profile; the evidence source already refuses that case.
/// </summary>
internal sealed class AgyCredentialIdentityVerifier : IAccountIdentityVerifier
{
    private readonly AgyCredentialFileIdentityEvidenceSource _evidence;

    public AgyCredentialIdentityVerifier(AgyCredentialFileIdentityEvidenceSource evidence)
    {
        _evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
    }

    public async Task<AccountIdentityVerificationResult> VerifyAsync(
        Account account,
        ProfileContext profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var evidence = await _evidence
            .ReadAsync(account, profile, "identity-verification", cancellationToken)
            .ConfigureAwait(false);

        // Captured from the same credential file the fingerprint came from, so the metadata and
        // the identity always describe one account. A missing value never blocks the identity.
        var (address, plan) = evidence.Outcome == ProviderIdentityEvidenceOutcome.Available
            ? new AgyCredentialMetadataReader(profile).TryRead()
            : (null, null);

        return evidence.Outcome switch
        {
            ProviderIdentityEvidenceOutcome.Available when evidence.Evidence is { } found =>
                AccountIdentityVerificationResult.Verified(
                    new ProviderIdentity(found.ProviderId, found.Fingerprint),
                    address,
                    plan),

            ProviderIdentityEvidenceOutcome.Invalid =>
                AccountIdentityVerificationResult.Failed(
                    evidence.DiagnosticCode ?? "identity-evidence-invalid"),

            _ => AccountIdentityVerificationResult.Unavailable(
                evidence.DiagnosticCode ?? "identity-evidence-unavailable")
        };
    }
}
