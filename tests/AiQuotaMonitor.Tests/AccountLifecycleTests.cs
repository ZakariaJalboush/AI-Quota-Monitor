using System.Security.AccessControl;
using System.Security.Principal;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class AccountLifecycleTests
{
    [Fact]
    public async Task Registration_TransitionsThroughPendingStatesToActive()
    {
        using var harness = new P3Harness();

        var begin = await harness.Lifecycle.BeginRegistrationAsync(
            "Synthetic work account",
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.PendingAuthentication, begin.Outcome);
        var account = Assert.IsType<Account>(begin.Account);
        Assert.Equal(AccountRegistrationState.PendingAuthentication, account.RegistrationState);
        Assert.Equal(AccountIdentityState.Unverified, account.IdentityState);
        Assert.Null(account.IdentityFingerprint);
        Assert.False(account.IsEnabled);
        Assert.True(Directory.Exists(harness.Profiles.GetProfilePath(account)));

        var authenticated = await harness.Lifecycle.AuthenticateAsync(
            account.Id,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.PendingVerification, authenticated.Outcome);
        Assert.Equal(AccountRegistrationState.PendingVerification, authenticated.Account!.RegistrationState);
        Assert.False(authenticated.Account.IsEnabled);

        var verified = await harness.Lifecycle.VerifyAsync(account.Id, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Verified, verified.Outcome);
        var active = verified.Account!;
        Assert.Equal(AccountRegistrationState.Active, active.RegistrationState);
        Assert.Equal(AccountIdentityState.Verified, active.IdentityState);
        Assert.True(Account.IsValidIdentityFingerprint(active.IdentityFingerprint));
        Assert.NotNull(active.LastVerifiedUtc);
        Assert.True(active.IsEnabled);

        var stored = Assert.Single(harness.Store.Load());
        Assert.Equal(active.Id, stored.Id);
        Assert.Equal(AccountRegistrationState.Active, stored.RegistrationState);
        Assert.Equal(active.IdentityFingerprint, stored.IdentityFingerprint);
    }

    [Fact]
    public async Task AuthenticationFailure_KeepsAccountPending()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        harness.Authentication.Outcome = AccountAuthenticationOutcome.AuthenticationRequired;

        var result = await harness.Lifecycle.AuthenticateAsync(account.Id, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.AuthenticationRequired, result.Outcome);
        Assert.Equal("authentication-required", result.DiagnosticCode);

        var stored = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.PendingAuthentication, stored.RegistrationState);
        Assert.False(stored.IsEnabled);
        Assert.Null(stored.IdentityFingerprint);
    }

    [Fact]
    public async Task ProductionAuthenticationPlaceholder_DoesNotStartAnything()
    {
        using var harness = new P3Harness();
        var lifecycle = new AccountLifecycleService(
            harness.Store,
            harness.Profiles,
            new ProviderAuthorizationPendingAuthenticationService(),
            harness.Verifier,
            harness.Drain,
            harness.TimeProvider);

        var begin = await lifecycle.BeginRegistrationAsync("Synthetic account", CancellationToken.None);
        var account = begin.Account!;

        var result = await lifecycle.AuthenticateAsync(account.Id, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.AuthenticationRequired, result.Outcome);
        Assert.Equal("provider-authorization-required", result.DiagnosticCode);

        var profile = harness.Profiles.OpenProfileDirectory(account);
        Assert.False(File.Exists(Path.Combine(
            profile.DirectoryPath,
            SyntheticProfileIdentity.IdentityFileName)));

        var stored = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.PendingAuthentication, stored.RegistrationState);
    }

    [Fact]
    public async Task IdentityUnavailable_KeepsAccountPendingVerification()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        await harness.Lifecycle.AuthenticateAsync(account.Id, CancellationToken.None);
        harness.Verifier.Outcome = AccountIdentityVerificationOutcome.Unavailable;

        var result = await harness.Lifecycle.VerifyAsync(account.Id, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.IdentityUnverified, result.Outcome);
        Assert.Equal("synthetic-identity-unavailable", result.DiagnosticCode);

        var stored = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.PendingVerification, stored.RegistrationState);
        Assert.Null(stored.IdentityFingerprint);
        Assert.False(stored.IsEnabled);
    }

    [Fact]
    public async Task DuplicateIdentity_IsRejectedWithoutOverwritingTheFirstAccount()
    {
        using var harness = new P3Harness();
        var first = await harness.CreateActiveAccountAsync(seed: "shared-synthetic-seed");

        var second = await harness.BeginAccountAsync(seed: "shared-synthetic-seed");
        await harness.Lifecycle.AuthenticateAsync(second.Id, CancellationToken.None);

        var result = await harness.Lifecycle.VerifyAsync(second.Id, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.DuplicateIdentity, result.Outcome);
        Assert.Equal("duplicate-identity", result.DiagnosticCode);

        var stored = harness.Store.Load();
        Assert.Equal(2, stored.Count);

        var firstStored = stored.Single(account => account.Id == first.Id);
        Assert.Equal(AccountRegistrationState.Active, firstStored.RegistrationState);
        Assert.True(firstStored.IsEnabled);

        var secondStored = stored.Single(account => account.Id == second.Id);
        Assert.Equal(AccountRegistrationState.PendingVerification, secondStored.RegistrationState);
        Assert.Null(secondStored.IdentityFingerprint);
        Assert.False(secondStored.IsEnabled);
    }

    [Fact]
    public async Task Remove_DeletesOnlyTheOwnedAssociationAndProfile()
    {
        using var harness = new P3Harness();
        var first = await harness.CreateActiveAccountAsync();
        var second = await harness.CreateActiveAccountAsync();

        var firstProfile = harness.Profiles.GetProfilePath(first);
        var secondProfile = harness.Profiles.GetProfilePath(second);

        var externalSession = harness.Temp.File("external-ide-session.marker");
        File.WriteAllText(externalSession, "synthetic external session");

        var result = await harness.Lifecycle.RemoveAsync(
            first.Id,
            deleteProfileData: true,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, result.Outcome);
        Assert.Null(result.DiagnosticCode);
        Assert.False(Directory.Exists(firstProfile));
        Assert.True(Directory.Exists(secondProfile));
        Assert.True(File.Exists(externalSession));
        Assert.Equal("synthetic external session", File.ReadAllText(externalSession));

        var stored = Assert.Single(harness.Store.Load());
        Assert.Equal(second.Id, stored.Id);
    }

    [Fact]
    public async Task Remove_WithoutProfileDeletion_RetainsTheProfile()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);

        var result = await harness.Lifecycle.RemoveAsync(
            account.Id,
            deleteProfileData: false,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, result.Outcome);
        Assert.Equal("profile-retained", result.DiagnosticCode);
        Assert.True(Directory.Exists(profile));
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task Remove_WhenProfileDeletionFails_LeavesRetryableRemovalState()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profile = harness.Profiles.GetProfilePath(account);

        AddUnexpectedAllowRule(profile);

        var failed = await harness.Lifecycle.RemoveAsync(
            account.Id,
            deleteProfileData: true,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.RemovalPending, failed.Outcome);
        Assert.Equal("profile-delete-failed", failed.DiagnosticCode);

        var pending = Assert.Single(harness.Store.Load());
        Assert.Equal(AccountRegistrationState.RemovalPending, pending.RegistrationState);
        Assert.False(pending.IsEnabled);

        var retry = await harness.Lifecycle.RemoveAsync(
            account.Id,
            deleteProfileData: false,
            CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Removed, retry.Outcome);
        Assert.Empty(harness.Store.Load());
    }

    [Fact]
    public async Task BeginRegistration_InvalidDisplayName_FailsWithoutCreatingState()
    {
        using var harness = new P3Harness();

        foreach (var name in new[] { string.Empty, new string('a', 65), "bad\nname" })
        {
            var result = await harness.Lifecycle.BeginRegistrationAsync(name, CancellationToken.None);

            Assert.Equal(AccountLifecycleOutcome.Failed, result.Outcome);
            Assert.Equal("invalid-display-name", result.DiagnosticCode);
        }

        Assert.Empty(harness.Store.Load());
        Assert.False(Directory.Exists(harness.Paths.ProfilesDirectory));
    }

    [Fact]
    public async Task UnknownAccount_OperationsReturnNotFound()
    {
        using var harness = new P3Harness();
        var id = Guid.NewGuid();

        Assert.Equal(
            AccountLifecycleOutcome.NotFound,
            (await harness.Lifecycle.AuthenticateAsync(id, CancellationToken.None)).Outcome);
        Assert.Equal(
            AccountLifecycleOutcome.NotFound,
            (await harness.Lifecycle.VerifyAsync(id, CancellationToken.None)).Outcome);
        Assert.Equal(
            AccountLifecycleOutcome.NotFound,
            (await harness.Lifecycle.RemoveAsync(id, true, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Verify_BeforeAuthentication_IsRejected()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();

        var result = await harness.Lifecycle.VerifyAsync(account.Id, CancellationToken.None);

        Assert.Equal(AccountLifecycleOutcome.Failed, result.Outcome);
        Assert.Equal("invalid-state", result.DiagnosticCode);
        Assert.Equal(
            AccountRegistrationState.PendingAuthentication,
            Assert.Single(harness.Store.Load()).RegistrationState);
    }

    [Fact]
    public void Account_RemovalPendingAndEnabled_IsRejected()
    {
        var account = TestAccounts.Create(
            registrationState: AccountRegistrationState.RemovalPending,
            isEnabled: true);

        Assert.Throws<ArgumentException>(account.Validate);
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
