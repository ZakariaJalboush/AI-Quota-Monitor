using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class SnapshotCacheTests
{
    private static readonly Guid AccountId = TestAccounts.Id;

    [Fact]
    public void RecordSuccess_StoresSnapshotAndClearsFailures()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var snapshot = TestSnapshots.Success(AccountId);

        cache.RecordFailure(AccountId, QuotaStatus.Failed, TestSnapshots.Now, "cli-timeout");
        cache.RecordSuccess(snapshot);

        var entry = cache.Get(AccountId);

        Assert.NotNull(entry);
        Assert.Same(snapshot, entry!.Snapshot);
        Assert.Equal(QuotaStatus.Success, entry.Status);
        Assert.Equal(QuotaStatus.Success, entry.EffectiveStatus);
        Assert.Equal(0, entry.ConsecutiveFailures);
        Assert.Equal(TestSnapshots.Now, entry.LastSuccessUtc);
        Assert.False(entry.IsStale);
        Assert.False(entry.ResetDeadlinePassed);
    }

    [Fact]
    public void RecordFailure_KeepsLastKnownSnapshotAndMarksStale()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        var snapshot = TestSnapshots.Success(AccountId);
        cache.RecordSuccess(snapshot);

        time.Advance(TimeSpan.FromMinutes(2));
        var attempted = time.GetUtcNow();
        cache.RecordFailure(AccountId, QuotaStatus.AuthRequired, attempted, "auth-required");

        var entry = cache.Get(AccountId)!;

        Assert.Same(snapshot, entry.Snapshot);
        Assert.Equal(QuotaStatus.AuthRequired, entry.Status);
        Assert.True(entry.IsStale);
        Assert.Equal(1, entry.ConsecutiveFailures);
        Assert.Equal("auth-required", entry.DiagnosticCode);
        Assert.Equal(TestSnapshots.Now, entry.LastSuccessUtc);
    }

    [Fact]
    public void Get_BecomesStaleAfterThreshold()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(10));
        cache.RecordSuccess(TestSnapshots.Success(AccountId));

        time.Advance(TimeSpan.FromMinutes(9));
        Assert.False(cache.Get(AccountId)!.IsStale);

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(cache.Get(AccountId)!.IsStale);
    }

    [Fact]
    public void Get_AfterResetDeadline_MarksValueUnverified()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(30));
        var reset = TestSnapshots.Now.AddMinutes(5);
        cache.RecordSuccess(TestSnapshots.Success(AccountId, resetUtc: reset));

        Assert.False(cache.Get(AccountId)!.ResetDeadlinePassed);

        time.Advance(TimeSpan.FromMinutes(6));

        var entry = cache.Get(AccountId)!;
        Assert.True(entry.ResetDeadlinePassed);
        Assert.Equal(QuotaStatus.UnverifiedAfterReset, entry.EffectiveStatus);
    }

    [Fact]
    public void Get_SnapshotFetchedAfterReset_IsNotMarkedUnverified()
    {
        var reset = TestSnapshots.Now.AddMinutes(-5);
        var time = new MutableTimeProvider(TestSnapshots.Now);
        var cache = new SnapshotCache(time, TimeSpan.FromMinutes(30));
        cache.RecordSuccess(TestSnapshots.Success(AccountId, resetUtc: reset));
        time.Advance(TimeSpan.FromMinutes(10));

        Assert.False(cache.Get(AccountId)!.ResetDeadlinePassed);
    }

    [Fact]
    public void RecordFailure_WithoutSnapshot_CreatesFailureOnlyEntry()
    {
        var time = new MutableTimeProvider(TestSnapshots.Now);
        var cache = new SnapshotCache(time);

        cache.RecordFailure(AccountId, QuotaStatus.Failed, TestSnapshots.Now, "cli-timeout");

        var entry = cache.Get(AccountId)!;
        Assert.Null(entry.Snapshot);
        Assert.Equal(QuotaStatus.Failed, entry.Status);
        Assert.Null(entry.LastSuccessUtc);
        Assert.False(entry.IsStale);
    }

    [Fact]
    public void GetAll_ReturnsOneEntryPerAccount()
    {
        var cache = new SnapshotCache(new MutableTimeProvider(TestSnapshots.Now));
        var second = Guid.Parse("22222222-2222-2222-2222-222222222222");

        cache.RecordSuccess(TestSnapshots.Success(AccountId));
        cache.RecordSuccess(TestSnapshots.Success(second));

        Assert.Equal(2, cache.GetAll().Count);
    }

    [Fact]
    public void Remove_DeletesEntry()
    {
        var cache = new SnapshotCache(new MutableTimeProvider(TestSnapshots.Now));
        cache.RecordSuccess(TestSnapshots.Success(AccountId));

        Assert.True(cache.Remove(AccountId));
        Assert.Null(cache.Get(AccountId));
        Assert.False(cache.Remove(AccountId));
    }

    [Fact]
    public void RecordSuccess_RejectsNonSuccessSnapshot()
    {
        var cache = new SnapshotCache(new MutableTimeProvider(TestSnapshots.Now));
        var failure = QuotaSnapshot.Empty(
            AccountId,
            TestSnapshots.Now,
            QuotaStatus.Failed,
            "x");

        Assert.Throws<ArgumentException>(() => cache.RecordSuccess(failure));
    }

    [Fact]
    public void RecordFailure_RejectsSuccessStatus()
    {
        var cache = new SnapshotCache(new MutableTimeProvider(TestSnapshots.Now));

        Assert.Throws<ArgumentException>(() =>
            cache.RecordFailure(AccountId, QuotaStatus.Success, TestSnapshots.Now));
    }
}
