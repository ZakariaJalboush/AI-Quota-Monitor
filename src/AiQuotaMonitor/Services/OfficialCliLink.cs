using System.Diagnostics;
using System.Text.RegularExpressions;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Audited helper for opening Google's official Antigravity CLI install page and formatting
/// the user-facing CLI installation status.
/// OWNER AUTHORIZATION 2026-12-16: owner approved a button that opens only the fixed official
/// Google Antigravity install documentation URL in the default browser and copies the official
/// PowerShell install command. Never accepts a dynamic or user-supplied URL.
/// </summary>
public static class OfficialCliLink
{
    public const string OfficialDownloadUrl = "https://antigravity.google/docs/install/";
    public const string OfficialInstallCommand = "irm https://antigravity.google/cli/install.ps1 | iex";
    private static readonly Regex SemVerPattern = new(@"\b[vV]?(\d+\.\d+\.\d+)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const int MaxVersionOutputChars = 1024;
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(8);

    public static bool TryOpenDownloadPage(out Exception? error)
    {
        error = null;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(OfficialDownloadUrl)
            {
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    public static (string Label, bool IsReady) FormatStatus(
        bool isApproved,
        bool isDetected,
        Version? version,
        bool arabic)
    {
        string versionSuffix = FormatVersion(version);
        if (isApproved)
        {
            return (arabic ? $"مثبّت{versionSuffix}" : $"Installed{versionSuffix}", true);
        }

        if (isDetected)
        {
            return (arabic ? $"بانتظار الاعتماد{versionSuffix}" : $"Pending approval{versionSuffix}", false);
        }

        return (arabic ? "غير مثبّت" : "Not installed", false);
    }

    public static Version? TryParseCliVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;

        var slice = output.Length > MaxVersionOutputChars ? output[..MaxVersionOutputChars] : output;
        var match = SemVerPattern.Match(slice);
        if (!match.Success)
            return null;

        return Version.TryParse(match.Groups[1].Value, out var parsed) ? parsed : null;
    }

    public static Version? ReadApprovedCliVersion(ApprovedCliExecutable approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        try
        {
            approved.Revalidate();
            var startInfo = new ProcessStartInfo
            {
                FileName = approved.FullPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--version");
            startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

            using var process = Process.Start(startInfo);
            if (process is null) return null;

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxVersionOutputChars);
            var stderrTask = ReadBoundedAsync(process.StandardError, MaxVersionOutputChars);

            if (!process.WaitForExit((int)VersionTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return null;
            }

            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(1));
            if (process.ExitCode != 0) return null;

            return TryParseCliVersion(stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : null)
                ?? TryParseCliVersion(stderrTask.IsCompletedSuccessfully ? stderrTask.Result : null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<string> ReadBoundedAsync(System.IO.StreamReader reader, int maxChars)
    {
        var buffer = new char[Math.Min(256, maxChars)];
        var builder = new System.Text.StringBuilder(Math.Min(128, maxChars));
        while (builder.Length < maxChars)
        {
            int toRead = Math.Min(buffer.Length, maxChars - builder.Length);
            int read = await reader.ReadAsync(buffer, 0, toRead).ConfigureAwait(false);
            if (read <= 0) break;
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    public static bool HasDisplayVersion(Version? version) =>
        version is not null && (version.Major > 0 || version.Minor > 0 || version.Build > 0);

    private static string FormatVersion(Version? version)
    {
        if (!HasDisplayVersion(version))
            return string.Empty;

        int fields = version!.Build >= 0 ? 3 : 2;
        return $" · v{version.ToString(fields)}";
    }
}
