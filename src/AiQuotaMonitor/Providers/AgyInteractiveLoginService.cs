using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Starts the provider's own interactive sign-in for one isolated profile.
/// OWNER AUTHORIZATION 2026-12-16: the owner explicitly approved launching the official CLI
/// from the app so an account can be linked in one click. The CLI is started with the
/// account's profile as HOME/USERPROFILE, so the session the CLI writes can only land inside
/// that profile. The app never sees, reads, or stores the password or the token value; it only
/// waits for the CLI to finish writing the profile credential and exit.
/// </summary>
public sealed class AgyInteractiveLoginService : IAccountAuthenticationService
{
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan PostWriteExitGrace = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ApprovedCliExecutable _cli;

    public AgyInteractiveLoginService(ApprovedCliExecutable cli)
    {
        _cli = cli ?? throw new ArgumentNullException(nameof(cli));
    }

    public string ProviderId => ProviderIds.Antigravity;

    public async Task<AccountAuthenticationResult> AuthenticateAsync(
        AccountAuthenticationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(context.ProviderId, ProviderId, StringComparison.Ordinal))
        {
            return AccountAuthenticationResult.Failed("provider-mismatch");
        }

        if (!Directory.Exists(context.ProfileDirectory))
        {
            return AccountAuthenticationResult.Failed("profile-missing");
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(context.ScratchDirectory))
            {
                Directory.CreateDirectory(context.ScratchDirectory);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = _cli.FullPath,
                UseShellExecute = false,
                // The CLI opens the browser itself; its own console is not needed and would only
                // cover the sign-in page. Errors are still detected from the credential file.
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = context.ProfileDirectory
            };

            // Only the fixed, approved argument list. No shell, no user-supplied text.
            startInfo.ArgumentList.Add("login");

            // The same isolation the quota reader uses, so the CLI cannot write anywhere else.
            startInfo.Environment["HOME"] = context.ProfileDirectory;
            startInfo.Environment["USERPROFILE"] = context.ProfileDirectory;
            startInfo.Environment["TEMP"] = context.ScratchDirectory;
            startInfo.Environment["TMP"] = context.ScratchDirectory;
            startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            startInfo.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";

            var credential = Path.Combine([context.ProfileDirectory, ..AgyCredentialFileIdentityEvidenceSource.TokenFilePathSegments]);
            var priorStamp = CaptureFileStamp(credential);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return AccountAuthenticationResult.Failed("login-not-started");
            }

            // Await inside the using block so the Process handle stays alive until sign-in
            // completes and any lingering child process is cleaned up.
            return await AwaitCredentialAsync(process, credential, priorStamp, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            return AccountAuthenticationResult.Failed("login-not-started");
        }
    }

    private readonly record struct FileStamp(bool Exists, long WriteTicks, string? Hash);

    private static FileStamp CaptureFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
                return new FileStamp(false, 0, null);

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            return new FileStamp(true, info.LastWriteTimeUtc.Ticks, hash);
        }
        catch (Exception)
        {
            return new FileStamp(false, 0, null);
        }
    }

    private static bool HasFreshCredential(string credential, FileStamp prior)
    {
        if (!File.Exists(credential))
            return false;

        if (!prior.Exists)
            return true;

        var current = CaptureFileStamp(credential);
        return current.Exists
            && (current.WriteTicks != prior.WriteTicks
                || !string.Equals(current.Hash, prior.Hash, StringComparison.Ordinal));
    }

    private static async Task<AccountAuthenticationResult> AwaitCredentialAsync(
        Process process,
        string credential,
        FileStamp priorStamp,
        CancellationToken cancellationToken)
    {
        // The CLI writes its own credential file into the profile once the browser handshake
        // completes. For re-linking an existing profile, wait for the file to be freshly rewritten
        // (or for the CLI to exit cleanly) instead of returning immediately on the stale file.
        var deadline = DateTimeOffset.UtcNow + LoginTimeout;

        try
        {
            while (!HasFreshCredential(credential, priorStamp) && DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (process.HasExited)
                {
                    // Allow a brief moment for filesystem visibility if the CLI exited right after writing.
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    break;
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }

            if (!HasFreshCredential(credential, priorStamp))
            {
                return AccountAuthenticationResult.AuthenticationRequired("login-not-completed");
            }

            // Give the CLI time to flush and exit on its own instead of killing it mid-write.
            var exitGraceDeadline = DateTimeOffset.UtcNow + PostWriteExitGrace;
            while (!process.HasExited && DateTimeOffset.UtcNow < exitGraceDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }

            if (!process.HasExited)
            {
                TryKillAndWait(process);
            }

            // Wait briefly for the credential file to be readable, non-empty valid JSON.
            var readyDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
            while (!IsCredentialReady(credential) && DateTimeOffset.UtcNow < readyDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }

            return IsCredentialReady(credential)
                ? AccountAuthenticationResult.Succeeded()
                : AccountAuthenticationResult.AuthenticationRequired("login-not-completed");
        }
        finally
        {
            TryKillAndWait(process);
        }
    }

    private static bool IsCredentialReady(string credentialPath)
    {
        try
        {
            var info = new FileInfo(credentialPath);
            if (!info.Exists || info.Length <= 0)
            {
                return false;
            }

            using var stream = new FileStream(credentialPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static void TryKillAndWait(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Not ours to kill any more.
        }
    }
}
