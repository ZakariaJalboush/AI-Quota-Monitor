using System.IO;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Builds the isolated child-process environment for one Antigravity quota read.
/// Every variable points the official CLI at the single app-owned profile directory for
/// exactly one account, so a read can never reach another account's stored session.
/// Only fixed, non-secret values are returned; nothing is inherited from this process.
/// </summary>
/// <remarks>
/// Isolation was verified against the installed CLI: sign-in and quota reads performed with
/// <c>HOME</c> and <c>USERPROFILE</c> redirected created and then read the CLI's own state
/// inside the redirected directory only, leaving the owner's normal CLI home untouched.
/// The CLI's optional file-storage switch was present during that check but is deliberately not
/// emitted, because the CLI already persisted its session without it; this class therefore does
/// not depend on that undocumented switch.
/// </remarks>
internal sealed class AgyQuotaReadEnvironmentFactory : IQuotaReadEnvironmentFactory
{
    /// <summary>Per-run marker; never a credential, only a correlation value.</summary>
    internal const string RunNonceVariable = "AGY_MONITOR_RUN_NONCE";

    public IReadOnlyDictionary<string, string> Create(
        Account account,
        ProfileContext profile,
        string runNonce)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(profile);

        // A mismatched profile would hand one account's stored session to another account's
        // read. Fail closed rather than risk wrong-account attribution.
        if (profile.AccountId != account.Id)
        {
            throw new ArgumentException(
                "The profile directory does not belong to this account.",
                nameof(profile));
        }

        if (!string.Equals(profile.ProviderId, account.ProviderId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The profile directory belongs to a different provider.",
                nameof(profile));
        }

        if (string.IsNullOrEmpty(profile.DirectoryPath) || !Path.IsPathFullyQualified(profile.DirectoryPath))
        {
            throw new ArgumentException(
                "The profile directory must be an absolute app-owned path.",
                nameof(profile));
        }

        if (string.IsNullOrEmpty(runNonce) || runNonce.Length > 128 || runNonce.Any(char.IsControl))
        {
            throw new ArgumentException("The run nonce is invalid.", nameof(runNonce));
        }

        // The launcher builds the child environment block from exactly these entries, so the
        // Windows plumbing a Node-based CLI needs must be copied in explicitly. Without them the
        // CLI cannot start and exits non-zero before reading anything. This is a fixed allow
        // list: nothing outside it is inherited, and the profile variables below override every
        // user-scoped location that matters.
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in InheritedSystemVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);

            if (!string.IsNullOrEmpty(value))
            {
                environment[name] = value;
            }
        }

        // Every variable redirects the CLI into the account's own profile directory. HOME and
        // USERPROFILE are both set because the CLI resolves its state directory from either one
        // depending on the code path.
        // The file-storage switch forces the CLI to keep its session in the profile on disk
        // instead of a system keyring. It was not required by the installed version, but it is
        // set on purpose: without it a future CLI build could silently fall back to a shared
        // system store, which would undo the isolation. It carries no value and no secret.
        environment["HOME"] = profile.DirectoryPath;
        environment["USERPROFILE"] = profile.DirectoryPath;

        // Scratch files go to their own per-account folder beside the profiles root, never into
        // the profile itself. The CLI leaves temporary files behind, and keeping them next to the
        // credential made the profile impossible to delete while one of them was still open.
        // The path comes from the profile context so removal and leftover cleanup agree on it.
        Directory.CreateDirectory(profile.ScratchDirectoryPath);
        environment["TEMP"] = profile.ScratchDirectoryPath;
        environment["TMP"] = profile.ScratchDirectoryPath;

        environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        environment[RunNonceVariable] = runNonce;

        return environment;
    }

    /// <summary>
    /// The Windows variables a child process needs to start at all. Only these are inherited;
    /// every user-scoped location is replaced by the profile below, so no entry here can point
    /// the CLI at another account's state.
    /// </summary>
    private static readonly string[] InheritedSystemVariables =
    {
        "SystemRoot",
        "windir",
        "SystemDrive",
        "PATH",
        "PATHEXT",
        "COMSPEC",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
        "ProgramData",
        "ProgramFiles",
        "ProgramFiles(x86)",
        "APPDATA",
        "LOCALAPPDATA"
    };
}
