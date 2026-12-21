using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class ProviderAuthorizationTests
{
    [Fact]
    public void Approval_RequiresAReferenceWhenGranted()
    {
        Assert.Throws<ArgumentException>(() => new ProviderIntegrationApproval(true, null));
        Assert.Throws<ArgumentException>(() => new ProviderIntegrationApproval(true, "   "));

        var approval = new ProviderIntegrationApproval(true, "owner-approval-001");
        Assert.True(approval.IntegrationApproved);
        Assert.Equal("owner-approval-001", approval.ApprovalReference);
        Assert.False(ProviderIntegrationApproval.NotApproved.IntegrationApproved);
    }

    [Fact]
    public async Task ProductionAuthenticationPlaceholder_ReturnsAuthorizationRequired()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        var service = new ProviderAuthorizationPendingAuthenticationService();

        var result = await service.AuthenticateAsync(
            new AccountAuthenticationContext(
                account.Id,
                account.ProviderId,
                harness.Profiles.GetProfilePath(account),
                harness.Profiles.GetScratchPath(account)),
            CancellationToken.None);

        Assert.Equal(AccountAuthenticationOutcome.ProviderAuthorizationRequired, result.Outcome);
        Assert.Equal("provider-authorization-required", result.DiagnosticCode);
    }

    [Fact]
    public async Task ProductionIdentityVerifier_ReturnsUnavailable()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        var profile = harness.Profiles.OpenProfileDirectory(account);

        var result = await new UnavailableAccountIdentityVerifier()
            .VerifyAsync(account, profile, CancellationToken.None);

        Assert.Equal(AccountIdentityVerificationOutcome.Unavailable, result.Outcome);
        Assert.Equal("identity-mechanism-not-approved", result.DiagnosticCode);
        Assert.Null(result.Identity);
    }

    [Fact]
    public async Task ProductionIdentityEvidence_ReturnsUnavailable()
    {
        using var harness = new P3Harness();
        var account = await harness.BeginAccountAsync();
        var profile = harness.Profiles.OpenProfileDirectory(account);

        var result = await new UnavailableProviderIdentityEvidenceSource()
            .ReadAsync(account, profile, "nonce", CancellationToken.None);

        Assert.Equal(ProviderIdentityEvidenceOutcome.Unavailable, result.Outcome);
        Assert.Equal("identity-evidence-not-approved", result.DiagnosticCode);
        Assert.Null(result.Evidence);
    }

    [Fact]
    public async Task InteractiveLogin_WaitsForDelayedCredentialOnFirstAttempt()
    {
        using var temp = new TempDirectory();
        var profileDir = Path.Combine(temp.Path, "profile");
        var scratchDir = Path.Combine(temp.Path, "scratch");
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(Path.Combine(profileDir, ".testcli-delayed-login"), "1");

        var login = new AgyInteractiveLoginService(TestCliHost.Executable);
        var result = await login.AuthenticateAsync(
            new AccountAuthenticationContext(
                Guid.NewGuid(),
                ProviderIds.Antigravity,
                profileDir,
                scratchDir),
            CancellationToken.None);

        Assert.Equal(AccountAuthenticationOutcome.Succeeded, result.Outcome);
        Assert.True(Directory.Exists(scratchDir));
    }

    [Fact]
    public async Task CredentialEvidence_SurvivesOAuthTokenRotation_AndRejectsDifferentAccount()
    {
        using var harness = new P3Harness();
        var baseAccount = await harness.BeginAccountAsync("Rotated");
        var profile = harness.Profiles.OpenProfileDirectory(baseAccount);
        var tokenPath = Path.Combine([profile.DirectoryPath, ..AgyCredentialFileIdentityEvidenceSource.TokenFilePathSegments]);
        Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);

        var source = new AgyCredentialFileIdentityEvidenceSource();

        // Initial link writes token v1; stable fingerprint is derived from id_token_email.
        File.WriteAllText(tokenPath, """{"id_token_email":"owner@example.invalid","expiry":1000}""");
        var initial = await source.ReadAsync(baseAccount, profile, "n1", CancellationToken.None);
        Assert.Equal(ProviderIdentityEvidenceOutcome.Available, initial.Outcome);

        var verifiedAccount = new AiQuotaMonitor.Models.Account
        {
            Id = baseAccount.Id,
            DisplayName = baseAccount.DisplayName,
            ProviderId = baseAccount.ProviderId,
            ProfileDirectoryName = baseAccount.ProfileDirectoryName,
            IdentityFingerprint = initial.Evidence!.Fingerprint,
            AccountAddress = "owner@example.invalid",
            IdentityState = AiQuotaMonitor.Models.AccountIdentityState.Verified,
            RegistrationState = AiQuotaMonitor.Models.AccountRegistrationState.Active,
            CreatedUtc = baseAccount.CreatedUtc,
            LastVerifiedUtc = DateTimeOffset.UtcNow
        };

        // OAuth token rotates (~1h later): file bytes change, email stays the same -> MUST succeed.
        File.WriteAllText(tokenPath, """{"id_token_email":"owner@example.invalid","expiry":5000}""");
        var afterRotation = await source.ReadAsync(verifiedAccount, profile, "n2", CancellationToken.None);
        Assert.Equal(ProviderIdentityEvidenceOutcome.Available, afterRotation.Outcome);
        Assert.Equal(verifiedAccount.IdentityFingerprint, afterRotation.Evidence!.Fingerprint);

        // Legacy account with old raw-file SHA-256 fingerprint + matching AccountAddress -> MUST succeed.
        var legacyAccount = new AiQuotaMonitor.Models.Account
        {
            Id = baseAccount.Id,
            DisplayName = baseAccount.DisplayName,
            ProviderId = baseAccount.ProviderId,
            ProfileDirectoryName = baseAccount.ProfileDirectoryName,
            IdentityFingerprint = TestFingerprints.A,
            AccountAddress = "owner@example.invalid",
            IdentityState = AiQuotaMonitor.Models.AccountIdentityState.Verified,
            RegistrationState = AiQuotaMonitor.Models.AccountRegistrationState.Active,
            CreatedUtc = baseAccount.CreatedUtc,
            LastVerifiedUtc = DateTimeOffset.UtcNow
        };
        var legacyAfterRotation = await source.ReadAsync(legacyAccount, profile, "n3", CancellationToken.None);
        Assert.Equal(ProviderIdentityEvidenceOutcome.Available, legacyAfterRotation.Outcome);
        Assert.Equal(legacyAccount.IdentityFingerprint, legacyAfterRotation.Evidence!.Fingerprint);

        // Different Google account written into the same profile -> MUST fail closed.
        File.WriteAllText(tokenPath, """{"id_token_email":"other@example.invalid","expiry":9000}""");
        var swapped = await source.ReadAsync(verifiedAccount, profile, "n4", CancellationToken.None);
        Assert.Equal(ProviderIdentityEvidenceOutcome.Invalid, swapped.Outcome);
        Assert.Equal("identity-fingerprint-changed", swapped.DiagnosticCode);

        var legacySwapped = await source.ReadAsync(legacyAccount, profile, "n5", CancellationToken.None);
        Assert.Equal(ProviderIdentityEvidenceOutcome.Invalid, legacySwapped.Outcome);
        Assert.Equal("identity-fingerprint-changed", legacySwapped.DiagnosticCode);
    }

    [Fact]
    public void SyncAccountMetadata_PreservesPlanOnOAuthRotation_UpdatesExplicitTier_AndDetectsFreeQuotaShape()
    {
        using var temp = new TempDirectory();
        var paths = new AiQuotaMonitor.Services.AppPaths(temp.Path);
        var id = Guid.NewGuid();
        var account = new AiQuotaMonitor.Models.Account
        {
            Id = id,
            DisplayName = "AccountA",
            ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = id.ToString("N"),
            IdentityFingerprint = TestFingerprints.A,
            AccountAddress = "member@example.invalid",
            PlanLabel = "Google AI Pro",
            IdentityState = AiQuotaMonitor.Models.AccountIdentityState.Verified,
            RegistrationState = AiQuotaMonitor.Models.AccountRegistrationState.Active,
            CreatedUtc = DateTimeOffset.UtcNow,
            LastVerifiedUtc = DateTimeOffset.UtcNow,
            IsEnabled = true
        };

        new AiQuotaMonitor.Services.AccountStore(paths.AccountsFile).Save([account]);
        var profiles = new AiQuotaMonitor.Services.ProfileManager(paths.ProfilesDirectory);
        var profile = profiles.EnsureProfileDirectory(account);
        var tokenPath = Path.Combine(
            [profile.DirectoryPath, ..AgyCredentialFileIdentityEvidenceSource.TokenFilePathSegments]);
        Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);

        var session = new AiQuotaMonitor.Presentation.AccountSession(paths);

        // OAuth token refresh drops tier_display_name -> MUST preserve existing "Google AI Pro".
        File.WriteAllText(tokenPath, """{"id_token_email":"member@example.invalid","expiry":5000}""");
        var (changedOAuth, afterOAuth) = session.SyncAccountMetadata();
        Assert.False(changedOAuth);
        Assert.Equal("Google AI Pro", Assert.Single(afterOAuth).PlanLabel);

        // Explicit tier_display_name update (e.g. after re-link) -> updates cleanly.
        File.WriteAllText(tokenPath, """{"id_token_email":"member@example.invalid","tier_display_name":"Google AI Ultra"}""");
        var (changedUltra, afterUltra) = session.SyncAccountMetadata();
        Assert.True(changedUltra);
        Assert.Equal("Google AI Ultra", Assert.Single(afterUltra).PlanLabel);

        // Pro/Paid multi-group snapshot is NOT Free shape.
        var now = DateTimeOffset.UtcNow;
        var paidSnapshot = new AiQuotaMonitor.Models.QuotaSnapshot(
            id,
            now,
            AiQuotaMonitor.Models.QuotaStatus.Success,
            [
                new AiQuotaMonitor.Models.QuotaGroup("Gemini Models",
                [
                    new AiQuotaMonitor.Models.QuotaBucket("g-5h", "5h", "5h", 1.0, AiQuotaMonitor.Models.QuotaValueState.Valid, now.AddHours(5), false),
                    new AiQuotaMonitor.Models.QuotaBucket("g-week", "Weekly", "weekly", 1.0, AiQuotaMonitor.Models.QuotaValueState.Valid, now.AddDays(7), false)
                ]),
                new AiQuotaMonitor.Models.QuotaGroup("Claude and GPT models",
                [
                    new AiQuotaMonitor.Models.QuotaBucket("c-5h", "5h", "5h", 1.0, AiQuotaMonitor.Models.QuotaValueState.Valid, now.AddHours(5), false),
                    new AiQuotaMonitor.Models.QuotaBucket("c-week", "Weekly", "weekly", 1.0, AiQuotaMonitor.Models.QuotaValueState.Valid, now.AddDays(7), false)
                ])
            ]);
        Assert.False(AiQuotaMonitor.Presentation.AccountSession.IsFreeQuotaShape(paidSnapshot));

        // Subscription expires -> live quota drops to single Gemini Weekly bucket -> updates to "Free".
        var freeSnapshot = new AiQuotaMonitor.Models.QuotaSnapshot(
            id,
            now,
            AiQuotaMonitor.Models.QuotaStatus.Success,
            [
                new AiQuotaMonitor.Models.QuotaGroup("Gemini Models",
                [
                    new AiQuotaMonitor.Models.QuotaBucket("g-week", "Weekly", "weekly", 1.0, AiQuotaMonitor.Models.QuotaValueState.Valid, now.AddDays(7), false)
                ])
            ]);
        Assert.True(AiQuotaMonitor.Presentation.AccountSession.IsFreeQuotaShape(freeSnapshot));
        session.Cache.RecordSuccess(freeSnapshot);

        var (changedFree, afterFree) = session.SyncAccountMetadata();
        Assert.True(changedFree);
        Assert.Equal("Free", Assert.Single(afterFree).PlanLabel);
        Assert.Equal("Free", Assert.Single(session.Reload()).PlanLabel);
    }
}
