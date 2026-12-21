using AiQuotaMonitor.Models;
using AiQuotaMonitor.Presentation;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public class AccountSessionTests
{
    [Fact]
    public void FirstLaunchHasNoSyntheticDataOrProvider()
    {
        using var folder = new TempDirectory();
        var paths = new AppPaths(folder.Path);
        var session = new AccountSession(paths);
        Assert.Empty(session.Reload());
        Assert.Empty(session.Cache.GetAll());
        Assert.False(File.Exists(paths.AccountsFile));
        Assert.Null(typeof(AccountSession).Assembly.GetType("AiQuotaMonitor.Presentation.DemoSession"));
        Assert.Null(typeof(AccountSession).Assembly.GetType("AiQuotaMonitor.Providers.FakeQuotaProvider"));
    }

    [Fact]
    public async Task RegistrationStaysUnverifiedAcrossReopenAndDoesNotReseed()
    {
        using var folder = new TempDirectory();
        var paths = new AppPaths(folder.Path);
        var session = new AccountSession(paths);
        Assert.Equal(AccountLifecycleOutcome.Failed, await session.AddAsync("invalid@example.invalid", default));
        Assert.Equal(AccountLifecycleOutcome.PendingAuthentication, await session.AddAsync("Work", default));
        Assert.Equal(AccountLifecycleOutcome.Failed, await session.AddAsync(" work ", default));
        var reopened = new AccountSession(paths);
        var saved = Assert.Single(reopened.Reload());
        Assert.Equal("Work", saved.DisplayName);
        Assert.False(saved.IsEnabled);
        Assert.Null(saved.IdentityFingerprint);
        Assert.Equal(AccountRegistrationState.PendingAuthentication, saved.RegistrationState);
        Assert.Empty(reopened.Cache.GetAll());
        var view = new DashboardView();
        view.Sync(reopened.Reload());
        view.Tick(reopened.Cache, DateTimeOffset.UtcNow);
        var row = Assert.Single(view.Accounts);
        Assert.Equal("Pending Connection", row.Status);
        Assert.Empty(row.Meters);
        Assert.All(row.CompactMeters, bucket => Assert.Null(bucket));
        Assert.Equal(0, view.ActiveCount);
        Assert.Equal(0, view.ReadCount);
        view.Arabic = true;
        view.Tick(reopened.Cache, DateTimeOffset.UtcNow);
        Assert.Equal("بانتظار الربط", row.Status);
        Assert.Equal(AccountLifecycleOutcome.Removed, await reopened.RemoveAsync(saved.Id, default));
        Assert.Empty(new AccountSession(paths).Reload());
    }
}
