using System.IO;
using System.Security.Cryptography;
using System.Text;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Presentation;

// The composition is intentionally synthetic only. No live provider is constructed here.
internal sealed class DemoSession
{
    private readonly AppPaths _paths;
    private readonly AccountStore _accounts;
    private readonly SettingsStore _settings;
    private readonly AccountLifecycleService _lifecycle;
    private readonly QuotaRefreshScheduler _scheduler;
    public SnapshotCache Cache { get; } = new();
    public int ActiveInterval { get; }
    public AppSettings Settings { get; private set; }

    private DemoSession(AppPaths paths)
    {
        _paths = paths;
        ValidatePaths();
        _accounts = new AccountStore(paths.AccountsFile);
        _settings = new SettingsStore(paths.SettingsFile);
        Settings = _settings.Load();
        ActiveInterval = Settings.RefreshIntervalMinutes;
        _scheduler = new QuotaRefreshScheduler(new FakeQuotaProvider(), Cache,
            SchedulerOptions.FromAppSettings(Settings));
        _lifecycle = new AccountLifecycleService(_accounts, new ProfileManager(paths.ProfilesDirectory),
            new DemoAuthentication(), new DemoIdentity(), _scheduler);
    }

    public static async Task<DemoSession> OpenAsync(AppPaths paths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = new DemoSession(paths);
        session.Reload(); // Validate any existing metadata before the first write.
        if (!File.Exists(paths.AccountsFile))
        {
            // An empty, persisted list is the first-launch marker. Never reseed an emptied list.
            session._accounts.Save(Array.Empty<Account>());
            for (var i = 1; i <= 8; i++)
            {
                var outcome = await session.AddAsync($"Demo {i:00}", token).ConfigureAwait(false);
                if (outcome != AccountLifecycleOutcome.Verified)
                    throw new InvalidOperationException("Demo initialization incomplete.");
            }
        }
        return session;
    }

    public IReadOnlyList<Account> Reload()
    {
        ValidatePaths();
        var accounts = _accounts.Load();
        // Reject non-demo verified identities even if someone copied normal metadata here.
        if (accounts.Any(a => a.ProviderId != ProviderIds.Antigravity ||
            !a.DisplayName.StartsWith("Demo ", StringComparison.Ordinal) ||
            a.ProfileDirectoryName != a.Id.ToString("N") ||
            (a.IdentityFingerprint is not null && a.IdentityFingerprint != Fingerprint(a.Id))))
            throw new InvalidDataException("Non-demo account metadata.");
        _scheduler.SyncAccounts(accounts);
        return accounts;
    }

    public async Task<AccountLifecycleOutcome> AddAsync(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!name.StartsWith("Demo ", StringComparison.Ordinal) || name.Contains('@'))
            return AccountLifecycleOutcome.Failed;
        Reload();
        try
        {
            var result = await _lifecycle.BeginRegistrationAsync(name, token).ConfigureAwait(false);
            if (result.Outcome != AccountLifecycleOutcome.PendingAuthentication || result.Account is null)
                return result.Outcome;
            var id = result.Account.Id;
            result = await _lifecycle.AuthenticateAsync(id, token).ConfigureAwait(false);
            if (result.Outcome != AccountLifecycleOutcome.PendingVerification) return result.Outcome;
            result = await _lifecycle.VerifyAsync(id, token).ConfigureAwait(false);
            return result.Outcome;
        }
        finally { Reload(); }
    }

    public async Task<AccountLifecycleOutcome> RemoveAsync(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Reload();
        try
        {
            var result = await _lifecycle.RemoveAsync(id, deleteProfileData: false, token).ConfigureAwait(false);
            return result.Outcome;
        }
        finally { Reload(); }
    }

    public async Task<int> RefreshAllAsync(CancellationToken token)
    {
        var successes = 0;
        foreach (var account in Reload().Where(IsEligible))
        {
            token.ThrowIfCancellationRequested();
            var snapshot = await _scheduler.RefreshNowAsync(account.Id, token).ConfigureAwait(false);
            if (snapshot.Status == QuotaStatus.Success) successes++;
        }
        return successes;
    }

    public Task RunAutomaticAsync(CancellationToken token) => new RefreshLoop(_scheduler).RunAsync(token);

    public void SaveInterval(int minutes)
    {
        ValidatePaths();
        Settings = _settings.Update(current => new AppSettings
        {
            SchemaVersion = current.SchemaVersion,
            Language = current.Language,
            RefreshIntervalMinutes = minutes,
            AlwaysOnTop = current.AlwaysOnTop,
            CloseToTray = current.CloseToTray,
            StartWithWindows = current.StartWithWindows
        });
    }

    public void SaveAppearance(string language, bool pinned, bool? closeToTray = null)
    {
        ValidatePaths();
        Settings = _settings.Update(current => new AppSettings
        {
            SchemaVersion = current.SchemaVersion,
            RefreshIntervalMinutes = current.RefreshIntervalMinutes,
            Language = language,
            AlwaysOnTop = pinned,
            CloseToTray = closeToTray ?? current.CloseToTray,
            StartWithWindows = current.StartWithWindows
        });
    }

    public static bool IsEligible(Account a) => a.IsEnabled && a.RegistrationState == AccountRegistrationState.Active;

    private static string Fingerprint(Guid id) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes("AiQuotaMonitor-demo-only:" + id.ToString("N")))).ToLowerInvariant();

    // Reject existing redirected paths. This is not protection against a concurrent same-user attacker.
    private void ValidatePaths() => ValidateStorage(_paths, true);

    internal static void ValidateStorage(AppPaths _paths, bool accounts)
    {
        for (DirectoryInfo? dir = new(_paths.RootDirectory); dir is not null; dir = dir.Parent)
            RejectRedirect(dir.FullName);
        RejectRedirect(_paths.SettingsFile);
        if (!accounts) return;
        RejectRedirect(_paths.AccountsFile);
        RejectRedirect(_paths.ProfilesDirectory);
    }

    private static void RejectRedirect(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Redirected demo storage is not supported.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private sealed class DemoAuthentication : IAccountAuthenticationService
    {
        public string ProviderId => ProviderIds.Antigravity;
        public Task<AccountAuthenticationResult> AuthenticateAsync(AccountAuthenticationContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(AccountAuthenticationResult.Succeeded());
        }
    }

    private sealed class DemoIdentity : IAccountIdentityVerifier
    {
        public Task<AccountIdentityVerificationResult> VerifyAsync(Account account, ProfileContext profile, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(AccountIdentityVerificationResult.Verified(
                new ProviderIdentity(ProviderIds.Antigravity, Fingerprint(account.Id))));
        }
    }
}
