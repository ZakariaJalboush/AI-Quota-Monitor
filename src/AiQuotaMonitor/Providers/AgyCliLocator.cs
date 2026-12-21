using System.IO;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Outcome of one discovery attempt: the accepted CLI, or the reason every candidate was
/// rejected. Rejections carry only a file name and a fixed validator message, never content.
/// </summary>
public sealed record AgyCliLocatorResult(
    CliExecutableInfo? Info,
    IReadOnlyList<string> Rejections,
    int Searched = 0)
{
    public bool Found => Info is not null;
}

/// <summary>
/// Finds the owner's installed Antigravity CLI (<c>agy.exe</c>) without running it.
/// </summary>
/// <remarks>
/// Discovery is read-only: it enumerates candidate paths and asks
/// <see cref="CliExecutableValidator.Inspect"/> about each one. That inspection already rejects
/// a reparse point, a non-<c>.exe</c>, a directory, an oversized file, a missing
/// <c>MZ</c> signature and a version below the supported minimum, so a candidate that survives
/// inspection is the only kind ever offered to the owner. Nothing here starts a process,
/// downloads anything, or reads credentials.
/// <para>
/// The first candidate whose inspection succeeds is used. A path is never guessed from output;
/// every returned value is an absolute path that exists on this machine right now.
/// </para>
/// </remarks>
internal static class AgyCliLocator
{
    internal const string ExecutableName = "agy.exe";

    /// <summary>
    /// Finds the CLI and reports why each candidate was rejected, so a missing installation can
    /// be told apart from an installation that exists but failed inspection.
    /// </summary>
    public static AgyCliLocatorResult Locate()
    {
        var rejections = new List<string>(4);
        var searched = 0;

        foreach (var candidate in EnumerateCandidates())
        {
            searched++;

            try
            {
                // The owner approves the exact bytes by SHA-256, so a wrapper binary that
                // publishes no version resource is still offered; every structural check runs.
                return new AgyCliLocatorResult(
                    CliExecutableValidator.Inspect(candidate, allowMissingVersion: true),
                    rejections,
                    searched);
            }
            catch (CliExecutableValidationException ex)
            {
                rejections.Add($"{Path.GetFileName(candidate)}: {ex.Message}");
            }
            catch (IOException)
            {
                rejections.Add($"{Path.GetFileName(candidate)}: unreadable");
            }
            catch (UnauthorizedAccessException)
            {
                rejections.Add($"{Path.GetFileName(candidate)}: access denied");
            }
        }

        return new AgyCliLocatorResult(null, rejections, searched);
    }

    /// <summary>
    /// Candidate paths in priority order: the documented per-user install directory first, then
    /// the directories on <c>PATH</c>. Duplicates are removed and the list is bounded.
    /// </summary>
    internal static IReadOnlyList<string> EnumerateCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>(4);

        void Offer(string? directory)
        {
            if (candidates.Count >= 16 || string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            string path;

            try
            {
                path = Path.GetFullPath(Path.Combine(directory, ExecutableName));
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }

            if (seen.Add(path))
            {
                candidates.Add(path);
            }
        }

        // Documented per-user CLI install location: %LOCALAPPDATA%\agy\bin\agy.exe
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Offer(Path.Combine(local, "agy", "bin"));

        // The CLI may be installed together with the IDE rather than on its own.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        foreach (var root in new[] { programFiles, programFilesX86 })
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            Offer(Path.Combine(root, "Antigravity", "bin"));
            Offer(Path.Combine(root, "Antigravity"));
            Offer(Path.Combine(root, "Google", "Antigravity", "bin"));
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH");

        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (var directory in pathVariable.Split(Path.PathSeparator))
            {
                Offer(directory.Trim().Trim('"'));
            }
        }

        return candidates;
    }
}
