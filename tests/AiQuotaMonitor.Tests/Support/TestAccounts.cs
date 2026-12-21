using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Tests.Support;

internal static class TestAccounts
{
    public static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static readonly DateTimeOffset CreatedUtc =
        new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

    public static readonly DateTimeOffset VerifiedUtc =
        new(2026, 12, 13, 15, 54, 0, TimeSpan.Zero);

    public static Account Create(
        Guid? id = null,
        string profileDirectoryName = "0123456789abcdef0123456789abcdef",
        string? fingerprint = TestFingerprints.A,
        AccountIdentityState identityState = AccountIdentityState.Verified,
        string providerId = ProviderIds.Antigravity,
        AccountRegistrationState registrationState = AccountRegistrationState.Active,
        bool isEnabled = true)
    {
        return new Account
        {
            Id = id ?? Id,
            DisplayName = "Synthetic account",
            ProviderId = providerId,
            ProfileDirectoryName = profileDirectoryName,
            IdentityFingerprint = fingerprint,
            IdentityState = identityState,
            RegistrationState = registrationState,
            CreatedUtc = CreatedUtc,
            LastVerifiedUtc = VerifiedUtc,
            IsEnabled = isEnabled
        };
    }

    public static Account CreateSecondary(Guid id, int number)
    {
        var profile = number.ToString("x32");
        return Create(
            id: id,
            profileDirectoryName: profile,
            fingerprint: number.ToString("x64"));
    }
}
