using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class AccountQuotaIntegrationTests
{
    [Fact]
    public async Task SchedulerAndCache_AttributeEachSnapshotToItsOwnIsolatedAccount()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var first = await harness.CreateActiveAccountAsync(seed: "first-account-seed");
        var second = await harness.CreateActiveAccountAsync(seed: "second-account-seed");

        Assert.NotEqual(first.IdentityFingerprint, second.IdentityFingerprint);

        harness.Environment.PayloadFactory = account =>
        {
            var fraction = account.Id == first.Id ? "0.25" : "0.75";

            return UsageFixtures.WithBuckets($$"""
                {
                  "id": "gemini-weekly",
                  "name": "Weekly Limit Remaining",
                  "window": "weekly",
                  "remaining_fraction": {{fraction}}
                }
                """);
        };

        var provider = harness.CreateProvider();
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var scheduler = harness.CreateScheduler(provider, cache);

        scheduler.SyncAccounts(harness.Store.Load());

        var firstResult = await scheduler.RunDueAsync(CancellationToken.None);
        var secondResult = await scheduler.RunDueAsync(CancellationToken.None);
        var thirdResult = await scheduler.RunDueAsync(CancellationToken.None);

        Assert.NotNull(firstResult);
        Assert.NotNull(secondResult);
        Assert.Null(thirdResult);
        Assert.Equal(QuotaStatus.Success, firstResult.Status);
        Assert.Equal(QuotaStatus.Success, secondResult.Status);
        Assert.Equal(
            0.25,
            cache.Get(first.Id)!.Snapshot!.Groups[0].Buckets[0].RemainingFraction);
        Assert.Equal(
            0.75,
            cache.Get(second.Id)!.Snapshot!.Groups[0].Buckets[0].RemainingFraction);
        Assert.Equal(2, cache.GetAll().Count);
    }

    [Fact]
    public async Task Scheduler_FailureKeepsLastSnapshotStaleThenRecovers()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        var provider = harness.CreateProvider();
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);

        scheduler.SyncAccounts(new[] { account });

        var success = await scheduler.RunDueAsync(CancellationToken.None);
        Assert.Equal(QuotaStatus.Success, success!.Status);
        Assert.False(cache.Get(account.Id)!.IsStale);

        harness.Environment.Scenario = "exit";
        harness.Environment.Extra["TESTCLI_EXIT_CODE"] = "1";
        time.Advance(TimeSpan.FromMinutes(5));

        var failure = await scheduler.RunDueAsync(CancellationToken.None);

        Assert.NotNull(failure);
        Assert.Equal(QuotaStatus.Failed, failure.Status);
        Assert.Equal("cli-exit", failure.DiagnosticCode);

        var stale = cache.Get(account.Id)!;
        Assert.NotNull(stale.Snapshot);
        Assert.Equal(QuotaStatus.Failed, stale.Status);
        Assert.True(stale.IsStale);
        Assert.Equal("cli-exit", stale.DiagnosticCode);

        harness.Environment.Scenario = "success";
        time.Advance(TimeSpan.FromMinutes(1));

        var recovered = await scheduler.RunDueAsync(CancellationToken.None);

        Assert.Equal(QuotaStatus.Success, recovered!.Status);
        Assert.False(cache.Get(account.Id)!.IsStale);
    }

    [Fact]
    public async Task Scheduler_AuthenticationRequiredPausesAutomaticRefresh()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        Directory.Delete(harness.Profiles.GetProfilePath(account), recursive: true);

        var provider = harness.CreateProvider();
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        var first = await scheduler.RunDueAsync(CancellationToken.None);

        Assert.NotNull(first);
        Assert.Equal(QuotaStatus.AuthRequired, first.Status);
        Assert.Equal("profile-missing", first.DiagnosticCode);
        Assert.Equal(QuotaStatus.AuthRequired, cache.Get(account.Id)!.Status);

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        var manual = await scheduler.RefreshNowAsync(account.Id, CancellationToken.None);

        Assert.Equal(QuotaStatus.AuthRequired, manual.Status);
        Assert.Equal("profile-missing", manual.DiagnosticCode);
    }

    [Fact]
    public async Task Scheduler_IdentityUnverifiedPausesAutomaticRefresh()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        harness.Evidence.Outcome = ProviderIdentityEvidenceOutcome.Unavailable;

        var provider = harness.CreateProvider();
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        var first = await scheduler.RunDueAsync(CancellationToken.None);

        Assert.NotNull(first);
        Assert.Equal(QuotaStatus.IdentityUnverified, first.Status);
        Assert.Empty(first.Groups);
        Assert.Equal(QuotaStatus.IdentityUnverified, cache.Get(account.Id)!.Status);

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        harness.Evidence.Outcome = ProviderIdentityEvidenceOutcome.Available;
        var manual = await scheduler.RefreshNowAsync(account.Id, CancellationToken.None);

        Assert.Equal(QuotaStatus.Success, manual.Status);
    }

    [Fact]
    public async Task Removal_StopsRefreshAndLeavesOtherAccountsAndExternalSessionsUntouched()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var first = await harness.CreateActiveAccountAsync();
        var second = await harness.CreateActiveAccountAsync();

        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(harness.CreateProvider(), cache);
        scheduler.SyncAccounts(harness.Store.Load());

        await scheduler.RefreshNowAsync(first.Id, CancellationToken.None);
        await scheduler.RefreshNowAsync(second.Id, CancellationToken.None);

        var firstProfile = harness.Profiles.GetProfilePath(first);
        var secondProfile = harness.Profiles.GetProfilePath(second);
        var externalSession = harness.Temp.File("external-ide-session.marker");
        File.WriteAllText(externalSession, "synthetic external session");

        Assert.True(await scheduler.RemoveAccountAndDrainAsync(first.Id, CancellationToken.None));

        var removed = await harness.Lifecycle.RemoveAsync(
            first.Id,
            deleteProfileData: true,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, removed.Outcome);

        scheduler.SyncAccounts(harness.Store.Load());

        Assert.Null(cache.Get(first.Id));
        Assert.NotNull(cache.Get(second.Id));
        Assert.False(Directory.Exists(firstProfile));
        Assert.True(Directory.Exists(secondProfile));
        Assert.True(File.Exists(externalSession));
        Assert.Equal("synthetic external session", File.ReadAllText(externalSession));
        Assert.Equal(second.Id, Assert.Single(harness.Store.Load()).Id);
    }
}
