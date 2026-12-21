using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class AntigravityQuotaProviderTests
{
    [Fact]
    public async Task ReadQuota_Success_ReturnsAttributedSnapshot()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.Success, snapshot.Status);
        Assert.Equal(account.Id, snapshot.AccountId);
        Assert.NotEmpty(snapshot.Groups);
        Assert.Null(snapshot.DiagnosticCode);

        var profile = harness.Profiles.OpenProfileDirectory(account);
        var run = SyntheticProfileIdentity.ReadRun(profile.DirectoryPath);
        Assert.NotNull(run);
        Assert.Equal(32, run.RunNonce.Length);
        Assert.True(run.ProcessId > 0);
    }

    [Fact]
    public async Task ReadQuota_WithoutOwnerApproval_ReturnsUnsupportedAndStartsNoProcess()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var provider = harness.CreateProvider(approved: false);
        var profile = harness.Profiles.OpenProfileDirectory(account);

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.Unsupported, snapshot.Status);
        Assert.Equal("provider-authorization-required", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
        Assert.Null(SyntheticProfileIdentity.ReadRun(profile.DirectoryPath));
    }

    [Fact]
    public async Task ReadQuota_PendingAuthentication_ReturnsAuthRequired()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.AuthRequired, snapshot.Status);
        Assert.Equal("account-authentication-required", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
    }

    [Fact]
    public async Task ReadQuota_PendingVerification_ReturnsIdentityUnverified()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        var authenticated = await harness.Lifecycle.AuthenticateAsync(account.Id, CancellationToken.None);
        account = authenticated.Account!;
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.IdentityUnverified, snapshot.Status);
        Assert.Equal("account-verification-pending", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
    }

    [Fact]
    public async Task ReadQuota_ActiveButUnverifiedIdentity_ReturnsIdentityUnverified()
    {
        using var harness = new P3Harness();
        var account = TestAccounts.Create(
            fingerprint: null,
            identityState: AccountIdentityState.Unverified,
            registrationState: AccountRegistrationState.Active);
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.IdentityUnverified, snapshot.Status);
        Assert.Equal("account-identity-unverified", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
    }

    [Fact]
    public async Task ReadQuota_MissingProfile_ReturnsAuthRequired()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        var profilePath = harness.Profiles.GetProfilePath(account);
        Directory.Delete(profilePath, recursive: true);
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.AuthRequired, snapshot.Status);
        Assert.Equal("profile-missing", snapshot.DiagnosticCode);
    }

    [Fact]
    public async Task ReadQuota_UnavailableIdentityEvidence_ReturnsIdentityUnverifiedWithoutGroups()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        harness.Evidence.Outcome = ProviderIdentityEvidenceOutcome.Unavailable;
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.IdentityUnverified, snapshot.Status);
        Assert.Equal("synthetic-evidence-unavailable", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
    }

    [Fact]
    public async Task ReadQuota_FingerprintMismatch_ReturnsIdentityUnverifiedWithoutGroups()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        harness.Evidence.FingerprintOverride =
            SyntheticProfileIdentity.FingerprintFor("another-synthetic-identity");
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.IdentityUnverified, snapshot.Status);
        Assert.Equal("identity-mismatch", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
    }

    [Fact]
    public async Task ReadQuota_NonZeroCliExit_ReturnsFailed()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        harness.Environment.Scenario = "exit";
        harness.Environment.Extra["TESTCLI_EXIT_CODE"] = "3";
        var provider = harness.CreateProvider();

        var snapshot = await provider.ReadQuotaAsync(account, CancellationToken.None);

        Assert.Equal(QuotaStatus.Failed, snapshot.Status);
        Assert.Equal("cli-exit", snapshot.DiagnosticCode);
        Assert.Empty(snapshot.Groups);
    }

    [Fact]
    public async Task ReadQuota_MalformedJson_ThrowsParseException()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        harness.Environment.Scenario = "invalid-json";
        var provider = harness.CreateProvider();

        await Assert.ThrowsAsync<QuotaParseException>(
            () => provider.ReadQuotaAsync(account, CancellationToken.None));
    }

    [Fact]
    public async Task ReadQuota_OtherProviderAccount_IsRejected()
    {
        using var harness = new P3Harness();
        var account = TestAccounts.Create(providerId: "other-provider");
        var provider = harness.CreateProvider();

        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.ReadQuotaAsync(account, CancellationToken.None));
    }

    [Fact]
    public async Task ReadQuota_Cancellation_Propagates()
    {
        using var harness = new P3Harness();
        var account = await harness.CreateActiveAccountAsync();
        harness.Environment.Scenario = "hang";
        var provider = harness.CreateProvider();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ReadQuotaAsync(account, cts.Token));
    }
}
