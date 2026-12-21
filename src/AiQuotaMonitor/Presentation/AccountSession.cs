using System.IO;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Presentation;

// Registration stops at PendingAuthentication until a verified connection is available.
internal sealed class AccountSession
{
    private readonly AppPaths _paths;
    private readonly AccountStore _accounts;
    private readonly AccountLifecycleService _lifecycle;
    private readonly ProfileManager _profiles;
    private readonly QuotaRefreshScheduler _scheduler;
    private readonly RefreshLoop _loop;
    private readonly QuotaCacheFile _cacheFile;
    private Task? _loopTask;

    public SnapshotCache Cache { get; } = new();

    public QuotaRefreshScheduler Scheduler => _scheduler;

    public AccountSession(AppPaths paths)
    {
        _paths = paths;
        ValidatePaths();
        _accounts = new AccountStore(paths.AccountsFile);
        _cacheFile = new QuotaCacheFile(paths);

        var profiles = new ProfileManager(paths.ProfilesDirectory);
        _profiles = profiles;
        var environment = new AgyQuotaReadEnvironmentFactory();

        // One scheduler for the whole process: it owns per-account state, cancellation and
        // backoff, so manual and automatic refreshes share exactly one view of the world.
        var options = SchedulerOptions.FromAppSettings(new SettingsStore(paths.SettingsFile).Load());
        var approved = new CliApprovalStore(paths).ResolveApproved();

        // Without an approved binary the app still starts: it reports "approval required"
        // instead of running an executable the owner never accepted.
        // OWNER AUTHORIZATION 2026-12-16: the owner authorized bypassing the provider-risk gate
        // and accepted the residual attribution risk in writing. Attribution stays bound to the
        // credential file inside each isolated profile; the residual risk is a CLI that ignored
        // HOME and read another account's session. Every reading is still per-profile isolated.
        IQuotaProvider provider = approved is null
            ? new DisconnectedProvider()
            : new AntigravityQuotaProvider(
                new AgyProcessRunner(approved),
                profiles,
                new AgyCredentialFileIdentityEvidenceSource(),
                environment,
                new ProviderIntegrationApproval(true, "owner-authorization-2026-12-16"));

        _scheduler = new QuotaRefreshScheduler(provider, Cache, options);

        _loop = new RefreshLoop(_scheduler);

        var evidence = new AgyCredentialFileIdentityEvidenceSource();

        _lifecycle = new AccountLifecycleService(
            _accounts,
            profiles,
            approved is null
                ? new ProviderAuthorizationPendingAuthenticationService()
                : new AgyInteractiveLoginService(approved),
            approved is null
                ? new UnavailableAccountIdentityVerifier()
                : new AgyCredentialIdentityVerifier(evidence),
            _scheduler);
    }

    /// <summary>
    /// Registers the persisted accounts with the scheduler and starts the automatic refresh
    /// loop. Only <see cref="AccountRegistrationState.Active"/> accounts are ever scheduled.
    /// Calling this twice is a no-op, so startup cannot create a second loop.
    /// </summary>
    public void Start(IReadOnlyList<Account> accounts, CancellationToken stopToken)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        _scheduler.SyncAccounts(accounts);

        // Put the previous session's readings back before the loop starts, so the window opens
        // with data instead of waiting for the first scheduled read to finish.
        _cacheFile.Restore(Cache, accounts, DateTimeOffset.UtcNow);

        if (_loopTask is not null)
        {
            return;
        }

        _loopTask = _loop.RunAsync(stopToken);
    }

    /// <summary>
    /// Persists the current successful readings. Called after each refresh cycle and on exit so
    /// the next launch can show them without a read.
    /// </summary>
    public void SaveCache(IReadOnlyList<Account> accounts) =>
        _cacheFile.Save(Cache, accounts, DateTimeOffset.UtcNow);

    public IReadOnlyList<Account> Reload()
    {
        ValidatePaths();
        var accounts = _accounts.Load();
        // OWNER AUTHORIZATION 2026-12-16: a linked account may be enabled, may carry a
        // credential fingerprint, and may already be Active. Those are the states produced by
        // the link flow, so they must survive a restart instead of failing the whole load.
        if (accounts.Any(a => a.ProviderId != ProviderIds.Antigravity
            || a.ProfileDirectoryName != a.Id.ToString("N")
            || a.RegistrationState is AccountRegistrationState.RemovalPending))
            throw new InvalidDataException("Unsupported account state.");
        return accounts;
    }

    public async Task<AccountLifecycleOutcome> AddAsync(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        name = name.Trim();
        if (name.Length is 0 or > 48 || name.Any(char.IsControl) || name.Contains('@') ||
            Reload().Any(a => string.Equals(a.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
            return AccountLifecycleOutcome.Failed;
        return (await _lifecycle.BeginRegistrationAsync(name, token).ConfigureAwait(false)).Outcome;
    }

    public async Task<AccountLifecycleOutcome> RemoveAsync(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Reload().Any(a => a.Id == id)) return AccountLifecycleOutcome.NotFound;
        // OWNER AUTHORIZATION 2026-12-16: removing an account now deletes its profile directory
        // too. A retained directory kept a live Google session on disk for an account the owner
        // had already removed, and it made a re-added account look like a second one.
        return (await _lifecycle.RemoveAsync(id, deleteProfileData: true, token).ConfigureAwait(false)).Outcome;
    }

    /// <summary>
    /// Deletes every profile directory that belongs to no stored account. Used to clean up after
    /// an older removal that deliberately kept those directories.
    /// </summary>
    public int PurgeOrphanProfiles()
    {
        ValidatePaths();
        var known = Reload().Select(a => a.ProfileDirectoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _profiles.DeleteProfilesExcept(known);
    }

    /// <summary>
    /// Runs the provider's own interactive sign-in for one account, then records the credential
    /// fingerprint found in that account's profile. Returns the resulting outcome so the window
    /// can report exactly what happened instead of a generic failure.
    /// </summary>
    public async Task<AccountLifecycleOutcome> LinkAsync(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = Reload().FirstOrDefault(a => a.Id == id);
        if (target is null) return AccountLifecycleOutcome.NotFound;

        AccountLifecycleResult verified;
        if (target.RegistrationState == AccountRegistrationState.Active)
        {
            verified = await _lifecycle.ReauthenticateAsync(id, token).ConfigureAwait(false);
        }
        else
        {
            var authenticated = await _lifecycle.AuthenticateAsync(id, token).ConfigureAwait(false);
            if (authenticated.Outcome is not (AccountLifecycleOutcome.PendingVerification
                or AccountLifecycleOutcome.Verified))
            {
                return authenticated.Outcome;
            }

            verified = await _lifecycle.VerifyAsync(id, token).ConfigureAwait(false);
        }

        if (verified.Outcome is AccountLifecycleOutcome.Verified)
        {
            // Sync the freshly verified account (and any refreshed plan metadata) into the
            // scheduler first so newly added accounts are known before the immediate read runs.
            try
            {
                var (_, synced) = SyncAccountMetadata();
                _scheduler.SyncAccounts(synced);
                await _scheduler.RefreshNowAsync(id, token).ConfigureAwait(false);
                SyncAccountMetadata();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The snapshot state already records the failure; the link itself succeeded.
            }
        }

        return verified.Outcome;
    }

    /// <summary>
    /// OWNER AUTHORIZATION 2026-12-17: owner approved classifying an account as Free when its
    /// verified live Google Antigravity quota snapshot contains only the single Gemini Weekly
    /// window (no 5h window and no shared Claude + GPT group), since agy drops tier_display_name
    /// during OAuth token rotation and usage --json omits tier (upstream #2278).
    /// </summary>
    internal static bool IsFreeQuotaShape(QuotaSnapshot? snapshot) =>
        snapshot is { Status: QuotaStatus.Success, Groups.Count: 1 }
        && snapshot.Groups[0].Buckets.Count == 1
        && !snapshot.Groups[0].Name.Contains("claude", StringComparison.OrdinalIgnoreCase)
        && !snapshot.Groups[0].Name.Contains("gpt", StringComparison.OrdinalIgnoreCase)
        && ((snapshot.Groups[0].Buckets[0].Window?.Contains("week", StringComparison.OrdinalIgnoreCase) == true)
            || (snapshot.Groups[0].Buckets[0].Name?.Contains("week", StringComparison.OrdinalIgnoreCase) == true));

    /// <summary>
    /// Re-reads optional display metadata (<c>tier_display_name</c> and <c>id_token_email</c>)
    /// from each active account's isolated credential file and checks live Free-tier quota shape.
    /// Never wipes an existing <see cref="Account.PlanLabel"/> when <c>tier_display_name</c> is
    /// absent (agy drops that field after OAuth token rotation).
    /// </summary>
    public (bool Changed, IReadOnlyList<Account> Accounts) SyncAccountMetadata()
    {
        ValidatePaths();
        var current = Reload();
        var updates = new Dictionary<Guid, (string? Address, string? Plan)>();

        foreach (var account in current)
        {
            if (account.RegistrationState != AccountRegistrationState.Active)
                continue;

            string? nextAddress = account.AccountAddress;
            string? nextPlan = account.PlanLabel;

            try
            {
                var profile = _profiles.OpenProfileDirectory(account);
                var (readable, address, plan) = new AgyCredentialMetadataReader(profile).TryReadWithPresence();
                if (readable)
                {
                    if (!string.IsNullOrWhiteSpace(address))
                        nextAddress = address;
                    // Only overwrite PlanLabel when agy explicitly wrote a non-empty tier_display_name;
                    // OAuth token refresh drops tier_display_name and must never clear an existing badge.
                    if (!string.IsNullOrWhiteSpace(plan))
                        nextPlan = plan;
                }
            }
            catch (Exception ex) when (ex is ProfileNotFoundException or ProfilePathException
                or IOException or UnauthorizedAccessException)
            {
                // Keep existing metadata when the profile cannot be read right now.
            }

            var cached = Cache.Get(account.Id);
            if (cached is not null && IsFreeQuotaShape(cached.Snapshot))
            {
                nextPlan = "Free";
            }

            if (!string.Equals(nextPlan, account.PlanLabel, StringComparison.Ordinal)
                || !string.Equals(nextAddress, account.AccountAddress, StringComparison.Ordinal))
            {
                updates[account.Id] = (nextAddress, nextPlan);
            }
        }

        if (updates.Count == 0)
            return (false, current);

        var saved = _accounts.Update(existing => existing.Select(a =>
            updates.TryGetValue(a.Id, out var change)
                ? new Account
                {
                    Id = a.Id,
                    DisplayName = a.DisplayName,
                    ProviderId = a.ProviderId,
                    ProfileDirectoryName = a.ProfileDirectoryName,
                    IdentityFingerprint = a.IdentityFingerprint,
                    AccountAddress = change.Address,
                    PlanLabel = change.Plan,
                    IdentityState = a.IdentityState,
                    RegistrationState = a.RegistrationState,
                    CreatedUtc = a.CreatedUtc,
                    LastVerifiedUtc = a.LastVerifiedUtc,
                    IsEnabled = a.IsEnabled
                }
                : a).ToArray());

        _scheduler.SyncAccounts(saved);
        return (true, saved);
    }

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
                throw new InvalidDataException("Redirected storage is not supported.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>
    /// Used until an approved CLI exists. It reports "no verified connection" instead of
    /// pretending an account has data, and never starts a process or opens a browser.
    /// </summary>
    private sealed class DisconnectedProvider : IQuotaProvider
    {
        public string ProviderId => ProviderIds.Antigravity;

        public Task<QuotaSnapshot> ReadQuotaAsync(Account account, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(account);
            cancellationToken.ThrowIfCancellationRequested();

            throw new InvalidOperationException("No verified connection.");
        }
    }
}
