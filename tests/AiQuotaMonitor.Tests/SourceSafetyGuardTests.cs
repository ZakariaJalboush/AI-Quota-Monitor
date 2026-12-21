using System.Text.RegularExpressions;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

/// <summary>
/// Supplementary source tripwires. These tests catch an accidental reintroduction of browser,
/// registry, persistent-environment, or automatic-authentication capabilities, but they are not
/// proof of runtime isolation and do not replace behavioral tests or an isolated environment.
/// </summary>
public sealed class SourceSafetyGuardTests
{
    private static readonly (string Label, string Pattern)[] ForbiddenPatterns =
    {
        ("shell-execute", @"\bUseShellExecute\s*=\s*true\b|\bShellExecute\w*\s*\("),
        ("registry-api", @"\bMicrosoft\s*\.\s*Win32\s*\.\s*Registry\b|\bRegistryKey\b|\bOpenSubKey\b|\bCreateSubKey\b|\bRegistry\s*\.\s*(CurrentUser|LocalMachine|ClassesRoot|Users|CurrentConfig)\b"),
        ("startup-folder", @"\bSpecialFolder\s*\.\s*Startup\b"),
        ("persistent-environment", @"\bEnvironment\s*\.\s*SetEnvironmentVariables?\s*\("),
        ("webview", @"\bWebView2?\b"),
        ("url", @"https?://"),
        ("browser-name", @"\b(Brave|Chrome|Chromium|Firefox|MicrosoftEdge|msedge|Safari|Opera)\b"),
        ("browser-profile", @"\b(Login Data|Local State|Web Data|Cookies|User Data)\b|--user-data-dir|--profile-directory"),
        ("browser-launch", @"\bexplorer\s*\.\s*exe\b")
    };

    [Fact]
    public void ProductionSource_DoesNotContainBrowserRegistryOrPersistentEnvironmentCapabilities()
    {
        var lines = TestRepository.ProductionCodeLines().ToArray();

        // If discovery breaks, fail instead of silently scanning an empty set.
        Assert.True(
            lines.Select(line => line.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 20,
            "The production source scan found fewer files than expected.");

        var violations = new List<string>();

        foreach (var (file, line, text) in lines)
        {
            foreach (var (label, pattern) in ForbiddenPatterns)
            {
                // OWNER AUTHORIZATION 2026-12-16: WindowsStartupRegistration.cs is the sole file
                // permitted to access per-user HKCU\...\Run for opt-in Start with Windows.
                if (label == "registry-api"
                    && string.Equals(Path.GetFileName(file), "WindowsStartupRegistration.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // OWNER AUTHORIZATION 2026-12-16: OfficialCliLink.cs is the sole file permitted to
                // open Google's fixed official Antigravity CLI install page in the default browser.
                if (label is "shell-execute" or "url"
                    && string.Equals(Path.GetFileName(file), "OfficialCliLink.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    violations.Add($"{Path.GetFileName(file)}:{line} [{label}] {text.Trim()}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Forbidden production capabilities were found:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void RefreshAndRemovalPaths_DoNotReferenceAuthenticationCalls()
    {
        var relativeFiles = new[]
        {
            Path.Combine("Services", "QuotaRefreshScheduler.cs"),
            Path.Combine("Services", "RefreshLoop.cs"),
            Path.Combine("Services", "SnapshotCache.cs"),
            Path.Combine("Services", "AccountLifecycleService.cs"),
            Path.Combine("Providers", "AntigravityQuotaProvider.cs"),
            Path.Combine("Providers", "AgyProcessRunner.cs")
        };

        var violations = new List<string>();

        foreach (var relative in relativeFiles)
        {
            var fullPath = Path.Combine(TestRepository.ProductionSourceDirectory, relative);
            var lines = File.ReadAllLines(fullPath);

            for (var index = 0; index < lines.Length; index++)
            {
                var trimmed = lines[index].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                if (lines[index].Contains(".AuthenticateAsync", StringComparison.Ordinal)
                    || lines[index].Contains("IAccountAuthenticationService", StringComparison.Ordinal))
                {
                    // The lifecycle owns the explicit, user-initiated authentication entry point.
                    // Refresh, removal, provider, and cache paths must never reach it.
                    if (relative.EndsWith("AccountLifecycleService.cs", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    violations.Add($"{relative}:{index + 1} {lines[index].Trim()}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Authentication was referenced from a refresh or removal path:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public async Task ProductionAuthenticationPlaceholder_RemainsDisabled()
    {
        var service = new ProviderAuthorizationPendingAuthenticationService();

        var result = await service.AuthenticateAsync(
            new AccountAuthenticationContext(
                Guid.NewGuid(),
                ProviderIds.Antigravity,
                "synthetic-profile",
                "synthetic-scratch"),
            CancellationToken.None);

        Assert.Equal(AccountAuthenticationOutcome.ProviderAuthorizationRequired, result.Outcome);
        Assert.Equal("provider-authorization-required", result.DiagnosticCode);
    }

    [Fact]
    public void WindowsStartupRegistration_TouchesOnlyCurrentUserRunKey()
    {
        var path = Path.Combine(TestRepository.ProductionSourceDirectory, "Services", "WindowsStartupRegistration.cs");
        var source = File.ReadAllText(path);

        Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", source, StringComparison.Ordinal);
        Assert.Contains("Registry.CurrentUser.OpenSubKey", source, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\b(LocalMachine|ClassesRoot|Users|CurrentConfig|CreateSubKey)\b", source);
    }

    [Fact]
    public void OfficialCliLink_OpensOnlyFixedOfficialGoogleInstallUrl()
    {
        var path = Path.Combine(TestRepository.ProductionSourceDirectory, "Services", "OfficialCliLink.cs");
        var source = File.ReadAllText(path);

        Assert.Equal("https://antigravity.google/docs/install/", AiQuotaMonitor.Services.OfficialCliLink.OfficialDownloadUrl);
        Assert.Equal("irm https://antigravity.google/cli/install.ps1 | iex", AiQuotaMonitor.Services.OfficialCliLink.OfficialInstallCommand);

        var urls = Regex.Matches(source, @"https?://[^\s""]+");
        Assert.NotEmpty(urls);
        Assert.All(urls, m => Assert.StartsWith("https://antigravity.google/", m.Value, StringComparison.Ordinal));
        Assert.Contains("new ProcessStartInfo(OfficialDownloadUrl)", source, StringComparison.Ordinal);
    }
}
