using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class FakeQuotaProviderTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 13, 15, 56, 26, TimeSpan.Zero);

    private static FakeQuotaProvider CreateProvider() => new(new FixedTimeProvider(Now));

    [Fact]
    public async Task ReadQuota_ReturnsVerifiedGroupAndBucketShape()
    {
        var provider = CreateProvider();
        var account = TestAccounts.Create();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.Success, snapshot.Status);
        Assert.Equal(account.Id, snapshot.AccountId);
        Assert.Equal(Now, snapshot.FetchedUtc);
        Assert.Equal(
            new[] { "Gemini Models", "Claude and GPT models" },
            snapshot.Groups.Select(g => g.Name));
        Assert.Equal(
            new[] { "gemini-weekly", "gemini-5h" },
            snapshot.Groups[0].Buckets.Select(b => b.Id));
        Assert.Equal(
            new[] { "3p-weekly", "3p-5h" },
            snapshot.Groups[1].Buckets.Select(b => b.Id));
    }

    [Fact]
    public async Task ReadQuota_IsDeterministicForTheSameAccount()
    {
        var provider = CreateProvider();
        var account = TestAccounts.Create();

        var first = await provider.ReadQuotaAsync(account, CancellationToken.None);
        var second = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(
            first.Groups[0].Buckets[0].RemainingFraction,
            second.Groups[0].Buckets[0].RemainingFraction);
        Assert.Equal(
            first.Groups[0].Buckets[1].RemainingFraction,
            second.Groups[0].Buckets[1].RemainingFraction);
    }

    [Fact]
    public async Task ReadQuota_DiffersForDifferentAccounts()
    {
        var provider = CreateProvider();
        var firstAccount = TestAccounts.Create(
            id: Guid.Parse("00000001-0000-0000-0000-000000000001"),
            profileDirectoryName: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            fingerprint: TestFingerprints.A);
        var secondAccount = TestAccounts.Create(
            id: Guid.Parse("00000002-0000-0000-0000-000000000002"),
            profileDirectoryName: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            fingerprint: TestFingerprints.B);

        var first = await provider.ReadQuotaAsync(firstAccount, CancellationToken.None);
        var second = await provider.ReadQuotaAsync(secondAccount, CancellationToken.None);

        Assert.NotEqual(
            first.Groups[0].Buckets[0].RemainingFraction,
            second.Groups[0].Buckets[0].RemainingFraction);
    }

    [Fact]
    public async Task ReadQuota_AllValuesAreValidFractionsOrExplicitlyAbsent()
    {
        var provider = CreateProvider();
        var snapshot = await provider.ReadQuotaAsync(TestAccounts.Create(), CancellationToken.None);

        Assert.All(snapshot.Groups.SelectMany(g => g.Buckets), bucket =>
        {
            Assert.Equal(QuotaValueState.Valid, bucket.ValueState);
            Assert.InRange(bucket.RemainingFraction!.Value, 0.0, 1.0);
            Assert.False(bucket.Disabled);
        });
    }

    [Fact]
    public async Task ReadQuota_ThirdPartyBucketsHaveNoResetTime()
    {
        var provider = CreateProvider();
        var snapshot = await provider.ReadQuotaAsync(TestAccounts.Create(), CancellationToken.None);

        Assert.All(snapshot.Groups[1].Buckets, bucket => Assert.Null(bucket.ResetUtc));
    }

    [Fact]
    public void ReadQuota_HonorsCancellation()
    {
        var provider = CreateProvider();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(
            () => { _ = provider.ReadQuotaAsync(TestAccounts.Create(), cts.Token); });
    }

    [Fact]
    public void ReadQuota_RejectsMismatchedProvider()
    {
        var provider = CreateProvider();
        var account = TestAccounts.Create(providerId: "other");

        Assert.Throws<ArgumentException>(
            () => { _ = provider.ReadQuotaAsync(account, CancellationToken.None); });
    }
}
