using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Explicit owner approval for the Antigravity integration mechanism. Multi-account profile
/// isolation relies on an undocumented per-profile token-storage mechanism, and quota
/// attribution needs an approved identity signal. Until the owner accepts both residual risks
/// in writing, the quota provider stays disabled.
/// </summary>
public sealed class ProviderIntegrationApproval
{
    public static ProviderIntegrationApproval NotApproved { get; } = new(false, null);

    public ProviderIntegrationApproval(bool integrationApproved, string? approvalReference)
    {
        if (integrationApproved && string.IsNullOrWhiteSpace(approvalReference))
        {
            throw new ArgumentException(
                "An approval reference is required when the integration is approved.",
                nameof(approvalReference));
        }

        if (approvalReference is { Length: > 128 } || approvalReference?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("The approval reference is invalid.", nameof(approvalReference));
        }

        IntegrationApproved = integrationApproved;
        ApprovalReference = approvalReference;
    }

    public bool IntegrationApproved { get; }

    public string? ApprovalReference { get; }
}

/// <summary>
/// Everything an authentication service may know about one link attempt. It never contains a
/// password, token, cookie, email address, or any other credential material.
/// </summary>
public sealed record AccountAuthenticationContext(
    Guid AccountId,
    string ProviderId,
    string ProfileDirectory,
    string ScratchDirectory);

public enum AccountAuthenticationOutcome
{
    Succeeded,
    AuthenticationRequired,
    ProviderAuthorizationRequired,
    Failed
}

public sealed record AccountAuthenticationResult(
    AccountAuthenticationOutcome Outcome,
    string? DiagnosticCode = null)
{
    public static AccountAuthenticationResult Succeeded() =>
        new(AccountAuthenticationOutcome.Succeeded);

    public static AccountAuthenticationResult AuthenticationRequired(string code = "authentication-required") =>
        new(AccountAuthenticationOutcome.AuthenticationRequired, code);

    public static AccountAuthenticationResult ProviderAuthorizationRequired() =>
        new(AccountAuthenticationOutcome.ProviderAuthorizationRequired, "provider-authorization-required");

    public static AccountAuthenticationResult Failed(string code = "authentication-error") =>
        new(AccountAuthenticationOutcome.Failed, code);
}

/// <summary>
/// Starts the provider's own supported authentication flow for one isolated profile. An
/// implementation must never collect a password, copy credentials, or impersonate the provider
/// client. The production implementation stays disabled until a documented, owner-approved
/// mechanism exists; tests use a synthetic implementation that never touches a real account.
/// </summary>
public interface IAccountAuthenticationService
{
    string ProviderId { get; }

    Task<AccountAuthenticationResult> AuthenticateAsync(
        AccountAuthenticationContext context,
        CancellationToken cancellationToken);
}

/// <summary>
/// Production authentication placeholder. No documented provider-approved mechanism for
/// linking isolated Antigravity profiles has been authorized, so this service refuses to start
/// anything. It does not open a browser, read a credential store, or start the CLI.
/// </summary>
public sealed class ProviderAuthorizationPendingAuthenticationService : IAccountAuthenticationService
{
    public string ProviderId => ProviderIds.Antigravity;

    public Task<AccountAuthenticationResult> AuthenticateAsync(
        AccountAuthenticationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(AccountAuthenticationResult.ProviderAuthorizationRequired());
    }
}
