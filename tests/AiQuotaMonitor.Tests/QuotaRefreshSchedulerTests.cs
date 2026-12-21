using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class QuotaRefreshSchedulerTests
{
    private static readonly DateTimeOffset Start = TestSnapshots.Now;

    private static SchedulerOptions Options(
        TimeSpan? interval = null,
        TimeSpan? stagger = null,
        TimeSpan? initialBackoff = null,
        TimeSpan? maxBackoff = null) =>
        new()
        {
            RefreshInterval = interval ?? TimeSpan.FromMinutes(5),
            StaggerBetweenAccounts = stagger ?? TimeSpan.Zero,
            InitialBackoff = initialBackoff ?? TimeSpan.FromMinutes(1),
            MaxBackoff = maxBackoff ?? TimeSpan.FromMinutes(15)
        };

    private static QuotaRefreshScheduler Create(
        TestQuotaProvider provider,
        MutableTimeProvider time,
        SnapshotCache? cache = null,
        SchedulerOptions? options = null) =>
        new(provider, cache ?? new SnapshotCache(time, TimeSpan.FromHours(1)), options ?? Options(), time);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The expected condition was not reached.");
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task RunDue_RefreshesOneAccountPerCall_ThenWaitsForInterval()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider();
        var accounts = new[]
        {
            TestAccounts.Create(),
            TestAccounts.CreateSecondary(Guid.Parse("00000002-0000-0000-0000-000000000002"), 2),
            TestAccounts.CreateSecondary(Guid.Parse("00000003-0000-0000-0000-000000000003"), 3)
        };
        var scheduler = Create(provider, time);

        scheduler.SyncAccounts(accounts);

        var first = await scheduler.RunDueAsync(CancellationToken.None);
        var second = await scheduler.RunDueAsync(CancellationToken.None);
        var third = await scheduler.RunDueAsync(CancellationToken.None);
        var fourth = await scheduler.RunDueAsync(CancellationToken.None);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(third);
        Assert.Null(fourth);
        Assert.Equal(3, provider.CallCount);
        Assert.Equal(3, new[] { first!.AccountId, second!.AccountId, third!.AccountId }.Distinct().Count());

        time.Advance(TimeSpan.FromMinutes(5));

        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RunDue_StaggersAccounts()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider();
        var accounts = new[]
        {
            TestAccounts.Create(),
            TestAccounts.CreateSecondary(Guid.Parse("00000002-0000-0000-0000-000000000002"), 2),
            TestAccounts.CreateSecondary(Guid.Parse("00000003-0000-0000-0000-000000000003"), 3)
        };
        var scheduler = Create(provider, time, options: Options(stagger: TimeSpan.FromSeconds(10)));

        scheduler.SyncAccounts(accounts);

        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RefreshNow_IsSequentialAcrossAccounts()
    {
        var time = new MutableTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (account, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var accounts = new[]
        {
            TestAccounts.Create(),
            TestAccounts.CreateSecondary(Guid.Parse("00000002-0000-0000-0000-000000000002"), 2)
        };
        var scheduler = Create(provider, time);

        scheduler.SyncAccounts(accounts);

        var first = scheduler.RefreshNowAsync(accounts[0].Id, CancellationToken.None);
        var second = scheduler.RefreshNowAsync(accounts[1].Id, CancellationToken.None);

        await WaitUntilAsync(() => provider.CallCount == 1, TimeSpan.FromSeconds(2));
        Assert.Equal(1, provider.CallCount);

        release.SetResult();

        await Task.WhenAll(first, second);

        Assert.Equal(2, provider.CallCount);
        Assert.Equal(1, provider.MaxConcurrentCalls);
    }

    [Fact]
    public async Task RefreshNow_CoalescesDuplicateRequests()
    {
        var time = new MutableTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (account, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var account = TestAccounts.Create();
        var scheduler = Create(provider, time);
        scheduler.SyncAccounts(new[] { account });

        var first = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        var second = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);

        Assert.Same(first, second);

        release.SetResult();

        var snapshots = await Task.WhenAll(first, second);

        Assert.Equal(1, provider.CallCount);
        Assert.Same(snapshots[0], snapshots[1]);
    }

    [Fact]
    public async Task RunDue_SkipsAccountThatIsAlreadyRefreshing()
    {
        var time = new MutableTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (account, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var account = TestAccounts.Create();
        var scheduler = Create(provider, time);
        scheduler.SyncAccounts(new[] { account });

        var manual = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await WaitUntilAsync(() => provider.CallCount == 1, TimeSpan.FromSeconds(2));

        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        release.SetResult();
        await manual;

        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task Failure_AppliesExponentialBackoff()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider
        {
            Handler = (_, _) => throw new AgyProcessTimeoutException(TimeSpan.FromSeconds(1))
        };
        var account = TestAccounts.Create();
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var scheduler = Create(provider, time, cache);

        scheduler.SyncAccounts(new[] { account });

        var first = await scheduler.RunDueAsync(CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(QuotaStatus.Failed, first!.Status);
        Assert.Equal("cli-timeout", cache.Get(account.Id)!.DiagnosticCode);

        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));

        Assert.Equal(2, cache.Get(account.Id)!.ConsecutiveFailures);

        time.Advance(TimeSpan.FromSeconds(119));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Failure_KeepsLastKnownSnapshotAsStale()
    {
        var time = new MutableTimeProvider(Start.AddMinutes(-1));
        var provider = new TestQuotaProvider
        {
            Handler = (_, _) => throw new AgyProcessTimeoutException(TimeSpan.FromSeconds(1))
        };
        var account = TestAccounts.Create();
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var scheduler = Create(provider, time, cache);

        cache.RecordSuccess(TestSnapshots.Success(account.Id, time.GetUtcNow()));
        scheduler.SyncAccounts(new[] { account });

        await scheduler.RunDueAsync(CancellationToken.None);

        var entry = cache.Get(account.Id)!;
        Assert.NotNull(entry.Snapshot);
        Assert.Equal(QuotaStatus.Failed, entry.Status);
        Assert.True(entry.IsStale);
        Assert.Equal(1, entry.ConsecutiveFailures);
    }

    [Fact]
    public async Task AuthRequired_PausesAutomaticUntilManualAction()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider
        {
            Handler = (account, _) => Task.FromResult(QuotaSnapshot.Empty(
                account.Id,
                time.GetUtcNow(),
                QuotaStatus.AuthRequired,
                "auth-required"))
        };
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var account = TestAccounts.Create();
        var scheduler = Create(provider, time, cache);

        scheduler.SyncAccounts(new[] { account });

        var first = await scheduler.RunDueAsync(CancellationToken.None);
        Assert.Equal(QuotaStatus.AuthRequired, first!.Status);

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Equal(1, provider.CallCount);

        provider.Handler = (account, _) => Task.FromResult(TestSnapshots.Success(account.Id));

        var manual = await scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        Assert.Equal(QuotaStatus.Success, manual.Status);
        Assert.False(cache.Get(account.Id)!.IsStale);

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Failure_IsIsolatedPerAccount()
    {
        var time = new MutableTimeProvider(Start);
        var failing = TestAccounts.Create();
        var healthy = TestAccounts.CreateSecondary(Guid.Parse("00000002-0000-0000-0000-000000000002"), 2);
        var provider = new TestQuotaProvider
        {
            Handler = (account, _) => account.Id == failing.Id
                ? throw new AgyProcessTimeoutException(TimeSpan.FromSeconds(1))
                : Task.FromResult(TestSnapshots.Success(account.Id))
        };
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var scheduler = Create(provider, time, cache);

        scheduler.SyncAccounts(new[] { failing, healthy });

        var results = await Task.WhenAll(
            scheduler.RefreshNowAsync(failing.Id, CancellationToken.None),
            scheduler.RefreshNowAsync(healthy.Id, CancellationToken.None));

        Assert.Equal(QuotaStatus.Failed, results[0].Status);
        Assert.Equal(QuotaStatus.Success, results[1].Status);
        Assert.Equal(QuotaStatus.Failed, cache.Get(failing.Id)!.Status);
        Assert.Equal(QuotaStatus.Success, cache.Get(healthy.Id)!.Status);
        Assert.Equal(1, provider.MaxConcurrentCalls);
    }

    [Fact]
    public async Task RemovedAccount_ResultIsRejected()
    {
        var time = new MutableTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (account, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var account = TestAccounts.Create();
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var scheduler = Create(provider, time, cache);
        scheduler.SyncAccounts(new[] { account });

        var refresh = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await WaitUntilAsync(() => provider.CallCount == 1, TimeSpan.FromSeconds(2));

        Assert.True(scheduler.RemoveAccount(account.Id));

        release.SetResult();

        var result = await refresh;

        Assert.Equal(QuotaStatus.Failed, result.Status);
        Assert.Equal("account-removed", result.DiagnosticCode);
        Assert.Null(cache.Get(account.Id));
    }

    [Fact]
    public async Task RemoveAccountAndDrain_WaitsForInFlightReadBeforeReturning()
    {
        var time = new MutableTimeProvider(Start);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (account, _) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var account = TestAccounts.Create();
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var scheduler = Create(provider, time, cache);
        scheduler.SyncAccounts(new[] { account });

        var refresh = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await started.Task;

        var removal = scheduler.RemoveAccountAndDrainAsync(account.Id, CancellationToken.None);

        Assert.False(removal.IsCompleted);

        release.SetResult();

        Assert.True(await removal);
        Assert.Equal("account-removed", (await refresh).DiagnosticCode);
        Assert.Null(cache.Get(account.Id));
    }

    [Fact]
    public async Task RelinkedAccount_ResultIsRejected()
    {
        var time = new MutableTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (account, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return TestSnapshots.Success(account.Id);
            }
        };
        var account = TestAccounts.Create();
        var cache = new SnapshotCache(time, TimeSpan.FromHours(1));
        var scheduler = Create(provider, time, cache);
        scheduler.SyncAccounts(new[] { account });

        var refresh = scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        await WaitUntilAsync(() => provider.CallCount == 1, TimeSpan.FromSeconds(2));

        var relinked = TestAccounts.Create(fingerprint: TestFingerprints.B);
        scheduler.SyncAccounts(new[] { relinked });

        release.SetResult();

        var result = await refresh;

        Assert.Equal(QuotaStatus.Failed, result.Status);
        Assert.Equal("account-changed", result.DiagnosticCode);
        Assert.Null(cache.Get(account.Id));
    }

    [Fact]
    public async Task DisabledAccount_IsNotRefreshed()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider();
        var account = TestAccounts.Create();
        var disabled = new Account
        {
            Id = account.Id,
            DisplayName = account.DisplayName,
            ProviderId = account.ProviderId,
            ProfileDirectoryName = account.ProfileDirectoryName,
            IdentityFingerprint = account.IdentityFingerprint,
            IdentityState = account.IdentityState,
            CreatedUtc = account.CreatedUtc,
            LastVerifiedUtc = account.LastVerifiedUtc,
            IsEnabled = false
        };
        var scheduler = Create(provider, time);

        scheduler.SyncAccounts(new[] { disabled });

        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task SyncAccounts_PreservesNextDueForUnchangedAccount()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider();
        var account = TestAccounts.Create();
        var scheduler = Create(provider, time);
        scheduler.SyncAccounts(new[] { account });

        Assert.NotNull(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Equal(1, provider.CallCount);

        time.Advance(TimeSpan.FromMinutes(1));
        scheduler.SyncAccounts(new[] { account });

        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));
        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task EightAccounts_AreRefreshedSequentially()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider();
        var accounts = Enumerable.Range(1, 8)
            .Select(number => TestAccounts.CreateSecondary(
                Guid.Parse($"{number:x8}-0000-0000-0000-000000000000"),
                number))
            .ToArray();
        var scheduler = Create(provider, time);

        scheduler.SyncAccounts(accounts);

        var refreshed = new List<Guid>();
        while (await scheduler.RunDueAsync(CancellationToken.None) is { } snapshot)
        {
            refreshed.Add(snapshot.AccountId);
        }

        Assert.Equal(8, refreshed.Count);
        Assert.Equal(8, refreshed.Distinct().Count());
        Assert.Equal(8, provider.CallCount);
        Assert.Equal(1, provider.MaxConcurrentCalls);
    }

    [Fact]
    public async Task AfterLongGap_RefreshesOneCycleNotABacklog()
    {
        var time = new MutableTimeProvider(Start);
        var provider = new TestQuotaProvider();
        var accounts = Enumerable.Range(1, 7)
            .Select(number => TestAccounts.CreateSecondary(
                Guid.Parse($"{number:x8}-0000-0000-0000-000000000000"),
                number))
            .ToArray();
        var scheduler = Create(provider, time);
        scheduler.SyncAccounts(accounts);

        time.Advance(TimeSpan.FromHours(24));

        var refreshed = 0;
        while (await scheduler.RunDueAsync(CancellationToken.None) is not null)
        {
            refreshed++;
        }

        Assert.Equal(7, refreshed);
        Assert.Equal(7, provider.CallCount);
        Assert.Null(await scheduler.RunDueAsync(CancellationToken.None));
    }

    [Fact]
    public void Settings_DefaultToFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), new SchedulerOptions().RefreshInterval);
        Assert.Equal(TimeSpan.FromMinutes(5), SchedulerOptions.FromAppSettings(new AppSettings()).RefreshInterval);
        Assert.Equal(
            TimeSpan.FromMinutes(12),
            SchedulerOptions.FromAppSettings(new AppSettings { RefreshIntervalMinutes = 12 }).RefreshInterval);
    }

    [Fact]
    public void SyncAccounts_RejectsDuplicateIds()
    {
        var scheduler = Create(new TestQuotaProvider(), new MutableTimeProvider(Start));
        var account = TestAccounts.Create();

        Assert.Throws<ArgumentException>(() => scheduler.SyncAccounts(new[] { account, account }));
    }

    [Fact]
    public async Task RefreshNow_UnknownAccountThrows()
    {
        var scheduler = Create(new TestQuotaProvider(), new MutableTimeProvider(Start));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            scheduler.RefreshNowAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_StopsInFlightReadAndClearsIt()
    {
        var time = new MutableTimeProvider(Start);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestQuotaProvider
        {
            Handler = async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                throw new InvalidOperationException("unreachable");
            }
        };
        var account = TestAccounts.Create();
        var scheduler = Create(provider, time);
        scheduler.SyncAccounts(new[] { account });

        using var cts = new CancellationTokenSource();
        var refresh = scheduler.RefreshNowAsync(account.Id, cts.Token);
        await started.Task;

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);

        provider.Handler = (account, _) => Task.FromResult(TestSnapshots.Success(account.Id));
        var result = await scheduler.RefreshNowAsync(account.Id, CancellationToken.None);
        Assert.Equal(QuotaStatus.Success, result.Status);
    }
}
