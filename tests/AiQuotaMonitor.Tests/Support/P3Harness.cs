using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests.Support;

/// <summary>
/// Wires the real profile manager, stores, lifecycle service, synthetic CLI runner, and
/// synthetic authentication/identity components against one temporary app directory.
/// </summary>
internal sealed class P3Harness : IDisposable
{
    private int _accountNumber;

    public P3Harness(TimeProvider? timeProvider = null, TimeSpan? drainTimeout = null)
    {
        Temp = new TempDirectory();
        Paths = new AppPaths(Path.Combine(Temp.Path, "app"));
        Profiles = new ProfileManager(Paths.ProfilesDirectory);
        Store = new AccountStore(Paths.AccountsFile);
        TimeProvider = timeProvider ?? new FixedTimeProvider(TestSnapshots.Now);
        Authentication = new SyntheticAuthenticationService();
        Verifier = new SyntheticIdentityVerifier();
        Evidence = new SyntheticIdentityEvidenceSource();
        Environment = new SyntheticQuotaEnvironmentFactory();
        Drain = new TestRefreshDrain();
        Lifecycle = new AccountLifecycleService(
            Store,
            Profiles,
            Authentication,
            Verifier,
            Drain,
            TimeProvider,
            drainTimeout);
    }

    public TempDirectory Temp { get; }

    public AppPaths Paths { get; }

    public ProfileManager Profiles { get; }

    public AccountStore Store { get; }

    public TimeProvider TimeProvider { get; }

    public SyntheticAuthenticationService Authentication { get; }

    public SyntheticIdentityVerifier Verifier { get; }

    public SyntheticIdentityEvidenceSource Evidence { get; }

    public SyntheticQuotaEnvironmentFactory Environment { get; }

    public TestRefreshDrain Drain { get; }

    public AccountLifecycleService Lifecycle { get; }

    public async Task<Account> CreateActiveAccountAsync(string? seed = null)
    {
        var account = await BeginAccountAsync(seed).ConfigureAwait(false);

        var authenticated = await Lifecycle
            .AuthenticateAsync(account.Id, CancellationToken.None)
            .ConfigureAwait(false);

        Assert.Equal(AccountLifecycleOutcome.PendingVerification, authenticated.Outcome);

        var verified = await Lifecycle
            .VerifyAsync(account.Id, CancellationToken.None)
            .ConfigureAwait(false);

        Assert.Equal(AccountLifecycleOutcome.Verified, verified.Outcome);
        return verified.Account!;
    }

    public async Task<Account> BeginAccountAsync(string? seed = null)
    {
        Authentication.Seed = seed;

        var result = await Lifecycle
            .BeginRegistrationAsync($"Synthetic account {++_accountNumber}", CancellationToken.None)
            .ConfigureAwait(false);

        Assert.Equal(AccountLifecycleOutcome.PendingAuthentication, result.Outcome);
        return result.Account!;
    }

    public AntigravityQuotaProvider CreateProvider(bool approved = true) =>
        new(
            TestCliHost.CreateRunner(),
            Profiles,
            Evidence,
            Environment,
            approved
                ? new ProviderIntegrationApproval(true, "synthetic-integration-test")
                : ProviderIntegrationApproval.NotApproved,
            TimeProvider);

    public QuotaRefreshScheduler CreateScheduler(
        IQuotaProvider provider,
        SnapshotCache cache,
        SchedulerOptions? options = null)
    {
        var scheduler = new QuotaRefreshScheduler(
            provider,
            cache,
            options ?? new SchedulerOptions
            {
                RefreshInterval = TimeSpan.FromMinutes(5),
                StaggerBetweenAccounts = TimeSpan.Zero,
                InitialBackoff = TimeSpan.FromMinutes(1),
                MaxBackoff = TimeSpan.FromMinutes(15)
            },
            TimeProvider);

        Drain.Inner = scheduler;
        return scheduler;
    }

    public void Dispose() => Temp.Dispose();
}
