using AiQuotaMonitor.Models;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class QuotaModelTests
{
    private static QuotaBucket Bucket(
        double? fraction = 0.5,
        QuotaValueState state = QuotaValueState.Valid,
        DateTimeOffset? reset = null)
    {
        return new QuotaBucket("b1", "Label", "5h", fraction, state, reset, disabled: false);
    }

    [Fact]
    public void Bucket_ValidValue_IsAccepted()
    {
        var bucket = Bucket();

        Assert.Equal(QuotaValueState.Valid, bucket.ValueState);
        Assert.Equal(0.5, bucket.RemainingFraction!.Value);
    }

    [Fact]
    public void Bucket_ValidWithoutValue_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Bucket(fraction: null, state: QuotaValueState.Valid));
    }

    [Fact]
    public void Bucket_UnavailableWithValue_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => Bucket(fraction: 0.5, state: QuotaValueState.Missing));
    }

    [Fact]
    public void Bucket_OutOfRangeValue_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Bucket(fraction: 1.2));
    }

    [Fact]
    public void Bucket_ResetIsNormalizedToUtc()
    {
        var bucket = Bucket(reset: new DateTimeOffset(2026, 12, 14, 23, 41, 33, TimeSpan.FromHours(3)));

        Assert.Equal(new DateTimeOffset(2026, 12, 14, 20, 41, 33, TimeSpan.Zero), bucket.ResetUtc);
        Assert.Equal(TimeSpan.Zero, bucket.ResetUtc!.Value.Offset);
    }

    [Fact]
    public void Group_WithoutBuckets_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new QuotaGroup("Test group", Array.Empty<QuotaBucket>()));
    }

    [Fact]
    public void Snapshot_SuccessWithoutGroups_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new QuotaSnapshot(
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                QuotaStatus.Success,
                Array.Empty<QuotaGroup>()));
    }

    [Fact]
    public void Snapshot_FailureWithoutGroups_IsAllowed()
    {
        var snapshot = QuotaSnapshot.Empty(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            QuotaStatus.AuthRequired);

        Assert.Empty(snapshot.Groups);
        Assert.Equal(QuotaStatus.AuthRequired, snapshot.Status);
    }

    [Fact]
    public void Account_VerifiedWithoutFingerprint_Throws()
    {
        var account = TestAccounts.Create(fingerprint: null);

        Assert.Throws<ArgumentException>(account.Validate);
    }

    [Fact]
    public void Account_ProfileTraversal_Throws()
    {
        var account = TestAccounts.Create(profileDirectoryName: "..\\evil");

        Assert.Throws<ArgumentException>(account.Validate);
    }

    [Fact]
    public void Account_EmptyId_Throws()
    {
        var account = TestAccounts.Create(id: Guid.Empty);

        Assert.Throws<ArgumentException>(account.Validate);
    }

    [Fact]
    public void Account_UnverifiedWithoutFingerprint_IsAllowed()
    {
        var account = TestAccounts.Create(
            fingerprint: null,
            identityState: AccountIdentityState.Unverified);

        account.Validate();

        Assert.Null(account.IdentityFingerprint);
    }

    [Fact]
    public void Account_ShortFingerprint_IsRejected()
    {
        var account = TestAccounts.Create(fingerprint: "277d2e6d");

        Assert.Throws<ArgumentException>(account.Validate);
    }

    [Fact]
    public void Account_UppercaseFingerprint_IsRejected()
    {
        var account = TestAccounts.Create(fingerprint: new string('A', 64));

        Assert.Throws<ArgumentException>(account.Validate);
    }

    [Fact]
    public void Account_UndefinedIdentityState_IsRejected()
    {
        var account = new Account
        {
            Id = Guid.NewGuid(),
            DisplayName = "Synthetic",
            ProviderId = "antigravity",
            ProfileDirectoryName = "0123456789abcdef0123456789abcdef",
            IdentityFingerprint = TestFingerprints.A,
            IdentityState = (AccountIdentityState)42,
            CreatedUtc = TestAccounts.CreatedUtc,
            LastVerifiedUtc = TestAccounts.VerifiedUtc
        };

        Assert.Throws<ArgumentException>(account.Validate);
    }
}
