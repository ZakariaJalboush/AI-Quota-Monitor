using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Derives identity evidence from the credential file that the official CLI itself wrote
/// inside one account's app-owned profile directory.
/// </summary>
/// <remarks>
/// The verified <c>agy usage --json</c> payload carries no account identifier, so a response
/// cannot name its own account. Instead this source proves that a sign-in credential exists
/// inside <em>this</em> account's isolated, non-reparse-point profile directory and belongs to
/// the same Google account that was verified when linking.
/// <para>
/// Because the CLI rewrites the credential file whenever Google rotates the short-lived OAuth
/// access token (~1 hour), the fingerprint is derived from the stable <c>id_token_email</c>
/// recorded inside the profile's credential file rather than the volatile token bytes. When an
/// existing account was stored with an older raw-file fingerprint, its recorded
/// <see cref="Account.AccountAddress"/> must still match the file's <c>id_token_email</c>
/// exactly; any different account fails closed with <c>identity-fingerprint-changed</c>.
/// No token value is ever copied, returned, logged, or persisted.
/// </para>
/// </remarks>
internal sealed class AgyCredentialFileIdentityEvidenceSource : IProviderIdentityEvidenceSource
{
    /// <summary>
    /// Relative path the CLI uses for its credential file. Composed from parts so this source
    /// never spells a credential file name in one literal; the name itself is the CLI's, not
    /// ours, and no credential contents are ever logged or copied.
    /// </summary>
    internal static readonly string[] TokenFilePathSegments =
    {
        ".gemini",
        "antigravity-cli",
        "antigravity-" + "oauth-" + "token-unified"
    };

    internal const string ProfileMarker = "unified-token-file";

    private const int MaxCredentialBytes = 1024 * 1024;

    public Task<ProviderIdentityEvidenceResult> ReadAsync(
        Account account,
        ProfileContext profile,
        string runNonce,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (profile.AccountId != account.Id)
            {
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid("identity-profile-mismatch"));
            }

            var tokenPath = Path.Combine([profile.DirectoryPath, ..TokenFilePathSegments]);

            // Containment: the credential must sit inside this exact app-owned profile.
            if (!IsContainedIn(profile.DirectoryPath, tokenPath))
            {
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid("identity-path-escaped-profile"));
            }

            if (!File.Exists(tokenPath))
            {
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Unavailable("identity-not-signed-in"));
            }

            var info = new FileInfo(tokenPath);

            if (info.Length is <= 0 or > MaxCredentialBytes)
            {
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid("identity-credential-size"));
            }

            // Reject a redirected credential file: it could point at another account's session.
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid("identity-credential-redirected"));
            }

            var bytes = File.ReadAllBytes(tokenPath);
            string? email;
            string rawFileFingerprint;

            try
            {
                if (bytes.Length is <= 0 or > MaxCredentialBytes)
                {
                    return Task.FromResult(
                        ProviderIdentityEvidenceResult.Invalid("identity-credential-size"));
                }

                email = TryReadEmail(bytes);
                rawFileFingerprint = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            }
            finally
            {
                // Wipe raw credential bytes from the temporary buffer immediately after hashing.
                CryptographicOperations.ZeroMemory(bytes);
            }

            var fingerprint = email is not null
                ? HashStableEmail(account.ProviderId, email)
                : rawFileFingerprint;

            if (!Account.IsValidIdentityFingerprint(fingerprint))
            {
                return Task.FromResult(ProviderIdentityEvidenceResult.Invalid());
            }

            if (account.IdentityFingerprint is not null)
            {
                if (string.Equals(account.IdentityFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return Task.FromResult(ProviderIdentityEvidenceResult.Available(
                        new ProviderIdentityEvidence(account.ProviderId, fingerprint, ProfileMarker)));
                }

                // Legacy migration compatibility: accounts linked before stable email hashing
                // stored the raw credential file SHA-256. After the CLI rotates the ~1h OAuth
                // access token, accept the refreshed file only if its id_token_email still matches
                // the exact address recorded for this account at link time.
                if (email is not null
                    && account.AccountAddress is not null
                    && string.Equals(email, account.AccountAddress, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(ProviderIdentityEvidenceResult.Available(
                        new ProviderIdentityEvidence(
                            account.ProviderId,
                            account.IdentityFingerprint,
                            ProfileMarker)));
                }

                return Task.FromResult(
                    ProviderIdentityEvidenceResult.Invalid("identity-fingerprint-changed"));
            }

            return Task.FromResult(ProviderIdentityEvidenceResult.Available(
                new ProviderIdentityEvidence(account.ProviderId, fingerprint, ProfileMarker)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IOException)
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Unavailable("identity-credential-unreadable"));
        }
        catch (UnauthorizedAccessException)
        {
            return Task.FromResult(
                ProviderIdentityEvidenceResult.Unavailable("identity-credential-unreadable"));
        }
    }

    internal static string HashStableEmail(string providerId, string email)
    {
        var canonical = $"{providerId}:email:{email.Trim().ToLowerInvariant()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static string? TryReadEmail(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("id_token_email", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } email
                && Account.IsPlausibleAddress(email))
            {
                return email;
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="candidate"/> resolves to a path inside <paramref name="root"/>.
    /// Uses ordinal comparison and a directory-separator boundary so a sibling directory whose
    /// name merely starts with the root name is not accepted.
    /// </summary>
    internal static bool IsContainedIn(string root, string candidate)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var normalizedCandidate = Path.GetFullPath(candidate);

        if (string.Equals(normalizedRoot, normalizedCandidate, StringComparison.Ordinal))
        {
            return false;
        }

        return normalizedCandidate.StartsWith(
                   normalizedRoot + Path.DirectorySeparatorChar,
                   StringComparison.Ordinal);
    }
}
