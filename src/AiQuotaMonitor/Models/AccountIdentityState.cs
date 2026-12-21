namespace AiQuotaMonitor.Models;

/// <summary>
/// Whether the local account has been tied to a provider-emitted identity.
/// A display name or an email typed by the user never sets this to <see cref="Verified"/>.
/// </summary>
public enum AccountIdentityState
{
    Unverified,
    Verified
}
