using System.Text.RegularExpressions;

namespace AiQuotaMonitor.Models;

/// <summary>
/// Local metadata for one linked account. Contains no credentials, tokens, or email addresses.
/// Identity is represented only by a provider-derived SHA-256 fingerprint.
/// </summary>
public sealed class Account
{
    private static readonly Regex ProviderIdPattern =
        new("^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProfileDirectoryPattern =
        new("^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Full SHA-256 hex. Truncated prefixes are display-only: 8 hex characters have a
    // realistic birthday-collision rate and must never identify a stored account.
    private static readonly Regex FingerprintPattern =
        new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public Guid Id { get; init; }

    /// <summary>User-facing label. Never used as proof of provider identity.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Provider key, for example "antigravity".</summary>
    public string ProviderId { get; init; } = string.Empty;

    /// <summary>
    /// App-owned directory name below the profiles root. Restricted to a lowercase GUID
    /// so a tampered accounts file cannot escape the profiles directory.
    /// </summary>
    public string ProfileDirectoryName { get; init; } = string.Empty;

    /// <summary>Provider-emitted identity fingerprint (full SHA-256 hex), never an email.</summary>
    public string? IdentityFingerprint { get; init; }

    /// <summary>
    /// The account address the provider CLI itself recorded in this profile, captured once when
    /// the account was linked. It is display metadata only: identity is still the fingerprint,
    /// and nothing is ever attributed from this value. Null when the CLI recorded none.
    /// </summary>
    public string? AccountAddress { get; init; }

    /// <summary>
    /// The plan label the provider CLI itself recorded for this profile, captured when the
    /// account was linked. Display metadata only, and null when the CLI recorded none: the app
    /// never guesses a plan from quota values.
    /// </summary>
    public string? PlanLabel { get; init; }

    public AccountIdentityState IdentityState { get; init; } = AccountIdentityState.Unverified;

    /// <summary>
    /// Link-flow state. Defaults to <see cref="AccountRegistrationState.Active"/> for
    /// backward compatibility with account files written before registration states existed.
    /// New accounts are created as <see cref="AccountRegistrationState.PendingAuthentication"/>.
    /// </summary>
    public AccountRegistrationState RegistrationState { get; init; } = AccountRegistrationState.Active;

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? LastVerifiedUtc { get; init; }

    public bool IsEnabled { get; init; } = true;

    // A plain, single address. No local part tricks, no display name, no whitespace.
    private static readonly Regex AddressPattern =
        new("^[^@\\s]{1,64}@[A-Za-z0-9.-]{1,190}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// A conservative check that a string is one address and nothing else. Used only to decide
    /// whether a provider log line may become display metadata.
    /// </summary>
    public static bool IsPlausibleAddress(string? value) =>
        value is not null && value.Length <= 254 && AddressPattern.IsMatch(value);

    /// <summary>
    /// True when the value is a full lowercase SHA-256 hex fingerprint. Truncated prefixes are
    /// display-only and are never accepted as account identity.
    /// </summary>
    public static bool IsValidIdentityFingerprint(string? value) =>
        value is not null && FingerprintPattern.IsMatch(value);

    /// <summary>
    /// Validates metadata loaded from disk or supplied by a future add-account flow.
    /// Throws <see cref="ArgumentException"/> when the account is not safe to persist.
    /// </summary>
    public void Validate()
    {
        if (Id == Guid.Empty)
        {
            throw new ArgumentException("Account id is required.");
        }

        if (string.IsNullOrWhiteSpace(DisplayName)
            || DisplayName.Length > 64
            || DisplayName.Any(char.IsControl))
        {
            throw new ArgumentException("Display name must be 1-64 printable characters.");
        }

        if (!ProviderIdPattern.IsMatch(ProviderId))
        {
            throw new ArgumentException("Provider id is invalid.");
        }

        if (!ProfileDirectoryPattern.IsMatch(ProfileDirectoryName))
        {
            throw new ArgumentException("Profile directory name must be a lowercase 32-character GUID.");
        }

        if (!Enum.IsDefined(IdentityState))
        {
            throw new ArgumentException("Identity state is invalid.");
        }

        if (!Enum.IsDefined(RegistrationState))
        {
            throw new ArgumentException("Registration state is invalid.");
        }

        if (RegistrationState == AccountRegistrationState.RemovalPending && IsEnabled)
        {
            throw new ArgumentException("An account awaiting removal cannot be enabled.");
        }

        if (IdentityFingerprint is not null && !FingerprintPattern.IsMatch(IdentityFingerprint))
        {
            throw new ArgumentException("Identity fingerprint must be a lowercase SHA-256 hex string.");
        }

        if (AccountAddress is not null && !IsPlausibleAddress(AccountAddress))
        {
            throw new ArgumentException("Account address must be a single plain address.");
        }

        if (PlanLabel is { Length: > 64 } || PlanLabel?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("Plan label must be a short single-line label.");
        }

        if (IdentityState == AccountIdentityState.Verified)
        {
            if (IdentityFingerprint is null || LastVerifiedUtc is null)
            {
                throw new ArgumentException(
                    "A verified account requires an identity fingerprint and a verification time.");
            }
        }

        if (CreatedUtc == default)
        {
            throw new ArgumentException("Creation time is required.");
        }

        if (LastVerifiedUtc is DateTimeOffset verified && verified == default)
        {
            throw new ArgumentException("Verification time is invalid.");
        }
    }
}
