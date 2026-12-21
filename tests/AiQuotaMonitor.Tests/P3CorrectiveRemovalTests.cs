using System.Security.AccessControl;
using System.Security.Principal;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class P3CorrectiveRemovalTests
{
    [Fact]
    public async Task Remove_ReservesBeforePersisting_ThenDrainsAndReleases()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);
        var sawPendingAtDrain = false;
        var releaseCountAtDrain = -1;

        harness.Drain.DrainOverride = (_, _) =>
        {
            var stored = harness.Store.Load();
            sawPendingAtDrain = stored.Count == 1
                && stored[0].RegistrationState == AccountRegistrationState.RemovalPending
                && !stored[0].IsEnabled;
            releaseCountAtDrain = harness.Drain.ReleaseCount;
            return Task.FromResult(true);
        };

        var result = await harness.Lifecycle.RemoveAsync(
            account.Id,
            deleteProfileData: true,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, result.Outcome);
        Assert.True(sawPendingAtDrain);
        Assert.Equal(0, releaseCountAtDrain);
        Assert.Equal(1, harness.Drain.ReserveCount);
        Assert.Equal(1, harness.Drain.ReleaseCount);
        Assert.Equal(new[] { "reserve", "drain", "release" }, harness.Drain.GetEvents());
        Assert.False(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task Remove_KeepsProfileUntilInFlightReadIsDrained()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (_, _) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        var refresh = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await started.Task;

        var removal = harness.Lifecycle.RemoveAsync(
            account.Id,
            deleteProfileData: true,
            CancellationToken.None);

        await TestWait.UntilAsync(() => harness.Drain.DrainCount == 1, TimeSpan.FromSeconds(2));

        Assert.False(removal.IsCompleted);
        Assert.True(Directory.Exists(profile));

        var pending = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.RemovalPending, pending.RegistrationState);
        Assert.False(pending.IsEnabled);

        release.SetResult();

        var refreshResult = await refresh;
        Assert.Equal("account-removed", refreshResult.DiagnosticCode);

        var result = await removal;
        Assert.Equal(AccountLifecycleOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
        Assert.Null(cache.Get(account.Id));
    }

    [Fact]
    public async Task RemovalReservation_RejectsNewRefreshAndSchedulerSync()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var provider = new TestQuotaProvider();
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        var drainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Drain.DrainOverride = async (_, _) =>
        {
            drainStarted.TrySetResult();
            await releaseDrain.Task.ConfigureAwait(false);
            return true;
        };

        var removal = harness.Lifecycle.RemoveAsync(
            account.Id,
            deleteProfileData: false,
            CancellationToken.None);

        await drainStarted.Task;

        var rejected = await Assert.ThrowsAsync<AccountNotRefreshableException>(
            () => scheduler.RefreshNowAsync(account.Id, CancellationToken.None));
        Assert.Equal("removal-in-progress", rejected.Reason);

        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        // A UI re-sync that still contains RemovalPending must not re-register the account.
        scheduler.SyncAccounts(harness.Store.Load());
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        releaseDrain.SetResult();

        var result = await removal;
        Assert.Equal(AccountLifecycleOutcome.Removed, result.Outcome);
        Assert.Equal("profile-retained", result.DiagnosticCode);
        Assert.True(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
        Assert.Equal(1, harness.Drain.ReserveCount);
        Assert.Equal(1, harness.Drain.ReleaseCount);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task Remove_CancellationDuringDrain_PreservesRemovalPendingAndProfile()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (_, _) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        var refresh = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await started.Task;

        harness.Drain.DrainOverride = async (id, token) =>
        {
            scheduler.RemoveAccount(id);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return true;
        };

        using var cancellation = new CancellationTokenSource();
        var removal = harness.Lifecycle.RemoveAsync(account.Id, true, cancellation.Token);

        await TestWait.UntilAsync(() => harness.Drain.DrainCount == 1, TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removal);

        var pending = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.RemovalPending, pending.RegistrationState);
        Assert.False(pending.IsEnabled);
        Assert.True(Directory.Exists(profile));
        Assert.Equal(1, harness.Drain.ReleaseCount);

        release.SetResult();
        await refresh;

        harness.Drain.DrainOverride = null;
        var retry = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, retry.Outcome);
        Assert.False(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task Remove_DrainTimeout_PreservesRemovalPendingAndProfile()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time, drainTimeout: TimeSpan.FromMilliseconds(100));
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (_, _) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        var refresh = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await started.Task;

        harness.Drain.DrainOverride = async (id, token) =>
        {
            scheduler.RemoveAccount(id);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return true;
        };

        var result = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.RemovalPending, result.Outcome);
        Assert.Equal("drain-timeout", result.DiagnosticCode);
        Assert.True(Directory.Exists(profile));

        var pending = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.RemovalPending, pending.RegistrationState);
        Assert.False(pending.IsEnabled);
        Assert.Equal(1, harness.Drain.ReleaseCount);

        release.SetResult();
        await refresh;

        harness.Drain.DrainOverride = null;
        var retry = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, retry.Outcome);
        Assert.False(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task Remove_FailedDrain_LeavesRetryableRemovalState()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);

        harness.Drain.DrainOverride = (_, _) =>
            Task.FromException<bool>(new IOException("synthetic drain failure"));

        var failed = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.RemovalPending, failed.Outcome);
        Assert.Equal("drain-failed", failed.DiagnosticCode);
        Assert.True(Directory.Exists(profile));

        var pending = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.RemovalPending, pending.RegistrationState);
        Assert.False(pending.IsEnabled);
        Assert.Equal(1, harness.Drain.ReleaseCount);

        harness.Drain.DrainOverride = null;
        var retry = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, retry.Outcome);
        Assert.False(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task Remove_ProfileDeletionFailure_LeavesRemovalPendingForRetry()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);

        AddUnexpectedAllowRule(profile);

        var failed = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.RemovalPending, failed.Outcome);
        Assert.Equal("profile-delete-failed", failed.DiagnosticCode);
        Assert.Equal(1, harness.Drain.DrainCount);
        Assert.True(Directory.Exists(profile));

        var pending = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.RemovalPending, pending.RegistrationState);
        Assert.False(pending.IsEnabled);

        var retry = await harness.Lifecycle.RemoveAsync(account.Id, false, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, retry.Outcome);
        Assert.Equal("profile-retained", retry.DiagnosticCode);
        Assert.True(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task Remove_ConcurrentCalls_DoNotDoubleDeleteOrResurrectAccount()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);

        var first = harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);
        var second = harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        var results = await Task.WhenAll(first, second);

        Assert.Contains(results, result => result.Outcome == AccountLifecycleOutcome.Removed);
        Assert.Contains(results, result => result.Outcome == AccountLifecycleOutcome.NotFound);
        Assert.Equal(1, harness.Drain.ReserveCount);
        Assert.Equal(1, harness.Drain.ReleaseCount);
        Assert.Empty(harness.Store.Load());
        Assert.False(Directory.Exists(profile));
    }

    [Fact]
    public async Task Remove_PersistenceFailure_RollsBackReservation()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);
        var accountsFile = harness.Paths.AccountsFile;

        using (var hold = new FileStream(accountsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

            Assert.Equal(AccountLifecycleOutcome.Failed, failed.Outcome);
            Assert.Equal("store-unavailable", failed.DiagnosticCode);
        }

        Assert.Equal(1, harness.Drain.ReserveCount);
        Assert.Equal(1, harness.Drain.ReleaseCount);
        Assert.Equal(0, harness.Drain.DrainCount);
        Assert.True(Directory.Exists(profile));

        var stored = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.Active, stored.RegistrationState);
        Assert.True(stored.IsEnabled);

        var retry = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, retry.Outcome);
        Assert.False(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task DisabledAccount_PreservesLastKnownSnapshot_ButRefreshIsRejected()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        var provider = new TestQuotaProvider();
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        scheduler.SyncAccounts(new[] { account });

        await scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        Assert.NotNull(cache.Get(account.Id)!.Snapshot);

        var disabled = TestAccounts.Create(
            id: account.Id,
            profileDirectoryName: account.ProfileDirectoryName,
            fingerprint: account.IdentityFingerprint,
            isEnabled: false);

        scheduler.SyncAccounts(new[] { disabled });

        Assert.NotNull(cache.Get(account.Id));
        Assert.NotNull(cache.Get(account.Id)!.Snapshot);
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        var rejected = await Assert.ThrowsAsync<AccountNotRefreshableException>(
            () => scheduler.RefreshNowAsync(account.Id, CancellationToken.None));
        Assert.Equal("account-disabled", rejected.Reason);
        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task RemovalPendingAccount_IsNotRegisteredAfterRestart()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var provider = new TestQuotaProvider();
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(provider, cache);
        var pending = TestAccounts.Create(
            registrationState: AccountRegistrationState.RemovalPending,
            isEnabled: false);

        cache.RecordSuccess(TestSnapshots.Success(pending.Id));
        scheduler.SyncAccounts(new[] { pending });

        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Null(cache.Get(pending.Id));
        await Assert.ThrowsAsync<ArgumentException>(
            () => scheduler.RefreshNowAsync(pending.Id, CancellationToken.None));
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task RefreshAndRemoval_DoNotCallAuthenticationService()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        using var harness = new P3Harness(time);
        var account = await harness.CreateActiveAccountAsync();
        var authenticationCalls = harness.Authentication.CallCount;
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = harness.CreateScheduler(new TestQuotaProvider(), cache);
        scheduler.SyncAccounts(new[] { account });

        await scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        var result = await harness.Lifecycle.RemoveAsync(account.Id, true, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, result.Outcome);
        Assert.Equal(authenticationCalls, harness.Authentication.CallCount);
    }

    private static void AddUnexpectedAllowRule(string profilePath)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new DirectorySecurity();

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));

        new DirectoryInfo(profilePath).SetAccessControl(security);
    }
}
