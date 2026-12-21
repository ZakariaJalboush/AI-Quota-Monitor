using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Identifies the app-owned profile directory used for exactly one account. The path is always
/// re-derived from validated metadata; it is never accepted from a caller directly.
/// </summary>
public sealed record ProfileContext(
    Guid AccountId,
    string ProviderId,
    string DirectoryName,
    string DirectoryPath,
    string ScratchDirectoryPath);

/// <summary>Raised when an app-owned profile path fails isolation or permission validation.</summary>
public class ProfilePathException : Exception
{
    public ProfilePathException(string message)
        : base(message)
    {
    }

    public ProfilePathException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Creates and deletes one isolated directory per account below a single app-owned root.
/// Directories are created with a protected ACL that grants the current Windows user only,
/// and every access revalidates containment, the leaf name, the reparse-point state and the ACL.
/// Deletion only ever touches the verified profile directory, never a path supplied by a caller.
/// </summary>
public sealed class ProfileManager
{
    private static readonly Regex ProfileNamePattern =
        new("^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public ProfileManager(string profilesRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(profilesRootDirectory))
        {
            throw new ArgumentException("Profiles root directory is required.", nameof(profilesRootDirectory));
        }

        if (!Path.IsPathFullyQualified(profilesRootDirectory))
        {
            throw new ArgumentException("Profiles root directory must be absolute.", nameof(profilesRootDirectory));
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilesRootDirectory));

        if (string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The filesystem root cannot be used as the profiles root.", nameof(profilesRootDirectory));
        }

        RootDirectory = full;
    }

    /// <summary>
    /// The per-account folder the provider CLI uses for its scratch files. It sits beside the
    /// profiles root on purpose: whatever the CLI leaves behind stays out of the profile, so a
    /// profile can always be deleted, and the profiles root keeps nothing but real profiles.
    /// </summary>
    public string GetScratchPath(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);

        var name = account.ProfileDirectoryName ?? string.Empty;

        if (!ProfileDirectoryPattern.IsMatch(name))
        {
            throw new ProfilePathException("The profile directory name is not app-owned.");
        }

        // Resolved once so the value a child process receives contains no relative segment.
        return Path.GetFullPath(Path.Combine(RootDirectory, "..", "scratch", name));
    }

    public string RootDirectory { get; }

    /// <summary>App-owned profile leaf names are always a lowercase GUID.</summary>
    private static readonly Regex ProfileDirectoryPattern =
        new("^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Creates the profile directory when missing, otherwise validates the existing one.
    /// A profile directory is never reused for another account because the leaf name is the
    /// account's own 32-character GUID.
    /// </summary>
    public ProfileContext EnsureProfileDirectory(Account account)
    {
        var path = GetProfilePath(account);
        EnsureRootDirectory();

        if (Directory.Exists(path))
        {
            ValidateDirectory(path, "Profile");
            VerifyRestrictedAccess(path);
            return ToContext(account, path);
        }

        if (File.Exists(path))
        {
            throw new ProfilePathException("The profile path exists but is not a directory.");
        }

        try
        {
            CreateRestrictedDirectory(path);
        }
        catch (IOException) when (Directory.Exists(path))
        {
            // Another thread created the same deterministic directory. Validate it below.
        }

        ValidateDirectory(path, "Profile");
        VerifyRestrictedAccess(path);
        return ToContext(account, path);
    }

    /// <summary>
    /// Opens an existing profile without creating anything. Missing or invalid profiles fail
    /// closed so a quota read is never attempted with an unverified context.
    /// </summary>
    public ProfileContext OpenProfileDirectory(Account account)
    {
        var path = GetProfilePath(account);

        if (!Directory.Exists(path))
        {
            throw new ProfileNotFoundException("The account profile directory does not exist.");
        }

        ValidateProfilesRoot();
        ValidateDirectory(path, "Profile");
        VerifyRestrictedAccess(path);
        return ToContext(account, path);
    }

    /// <summary>
    /// Deletes every profile directory whose name is not in <paramref name="knownNames"/>.
    /// Only directories that look exactly like an app-owned profile (32 lowercase hex digits)
    /// are candidates, each is re-validated as a real directory below the profiles root, and a
    /// failure on one directory never stops the others. Returns how many were removed.
    /// </summary>
    public int DeleteProfilesExcept(IReadOnlySet<string> knownNames)
    {
        ArgumentNullException.ThrowIfNull(knownNames);

        if (!Directory.Exists(RootDirectory))
        {
            return 0;
        }

        ValidateProfilesRoot();
        var removed = 0;

        foreach (var entry in Directory.EnumerateDirectories(RootDirectory).ToArray())
        {
            var name = Path.GetFileName(entry);

            if (knownNames.Contains(name) || !ProfileDirectoryPattern.IsMatch(name))
            {
                continue;
            }

            try
            {
                Directory.Delete(entry, recursive: true);
                removed++;
                DeleteScratchQuietly(name);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A directory in use or already gone. Keep scanning the rest.
            }
        }

        return removed;
    }

    /// <summary>
    /// Deletes only the verified app-owned profile directory. Returns
    /// <see langword="false"/> when it was already absent. Junctions and symbolic links below
    /// the profile are removed as links and never traversed, so deletion cannot follow a link
    /// out of the app-owned tree.
    /// </summary>
    public bool DeleteProfileDirectory(Account account)
    {
        var path = GetProfilePath(account);

        if (!Directory.Exists(path))
        {
            if (File.Exists(path))
            {
                throw new ProfilePathException("The profile path exists but is not a directory.");
            }

            return false;
        }

        ValidateProfilesRoot();
        ValidateDirectory(path, "Profile");
        VerifyRestrictedAccess(path);
        DeleteDirectoryContents(path);
        Directory.Delete(path, recursive: false);
        DeleteScratchQuietly(Path.GetFileName(path));
        return true;
    }

    private void DeleteScratchQuietly(string profileDirectoryName)
    {
        try
        {
            var scratch = Path.Combine(RootDirectory, "..", "scratch", profileDirectoryName);

            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Scratch files may still be open. The profile itself is already gone.
        }
    }

    /// <summary>Validated absolute path for one account, without touching the filesystem.</summary>
    public string GetProfilePath(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        account.Validate();

        if (!ProfileNamePattern.IsMatch(account.ProfileDirectoryName))
        {
            throw new ProfilePathException("The profile directory name is invalid.");
        }

        var path = Path.GetFullPath(Path.Combine(RootDirectory, account.ProfileDirectoryName));

        if (!string.Equals(Path.GetDirectoryName(path), RootDirectory, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(path), account.ProfileDirectoryName, StringComparison.Ordinal))
        {
            throw new ProfilePathException("The profile path escapes the app-owned profiles root.");
        }

        return path;
    }

    private void EnsureRootDirectory()
    {
        if (Directory.Exists(RootDirectory))
        {
            ValidateProfilesRoot();
            return;
        }

        if (File.Exists(RootDirectory))
        {
            throw new ProfilePathException("The profiles root exists but is not a directory.");
        }

        var parent = Path.GetDirectoryName(RootDirectory);
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }

        try
        {
            CreateRestrictedDirectory(RootDirectory);
        }
        catch (IOException) when (Directory.Exists(RootDirectory))
        {
            // Another thread created it first; validation below decides whether it is usable.
        }

        ValidateProfilesRoot();
    }

    /// <summary>
    /// Revalidates the app-owned root before any open or delete. A replaced root, a junction, or
    /// weakened permissions therefore fails closed before a profile path is trusted.
    /// </summary>
    private void ValidateProfilesRoot()
    {
        ValidateDirectory(RootDirectory, "Profiles root");
        VerifyRestrictedAccess(RootDirectory);
    }

    private static void CreateRestrictedDirectory(string path)
    {
        var security = CreateRestrictedSecurity();
        new DirectoryInfo(path).Create(security);
    }

    private static DirectorySecurity CreateRestrictedSecurity()
    {
        var user = CurrentUserSid();
        var security = new DirectorySecurity();

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        return security;
    }

    private static void ValidateDirectory(string path, string label)
    {
        FileAttributes attributes;

        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException ex)
        {
            throw new ProfilePathException($"{label} disappeared during validation.", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new ProfilePathException($"{label} disappeared during validation.", ex);
        }

        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            throw new ProfilePathException($"{label} is not a directory.");
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ProfilePathException($"{label} is a reparse point; isolation cannot be verified.");
        }
    }

    private static void VerifyRestrictedAccess(string path)
    {
        var user = CurrentUserSid();
        var info = new DirectoryInfo(path);
        DirectorySecurity security;

        try
        {
            security = info.GetAccessControl(AccessControlSections.Access);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ProfilePathException("The profile permissions could not be read.", ex);
        }

        if (!security.AreAccessRulesProtected)
        {
            throw new ProfilePathException("The profile permissions still inherit from a parent.");
        }

        var rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier));

        if (rules.Count != 1)
        {
            throw new ProfilePathException("The profile permissions contain unexpected entries.");
        }

        if (rules[0] is not FileSystemAccessRule rule
            || rule.AccessControlType != AccessControlType.Allow
            || !rule.IdentityReference.Equals(user)
            || (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
        {
            throw new ProfilePathException("The profile permissions are not restricted to the current user.");
        }
    }

    private static SecurityIdentifier CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new ProfilePathException("The current Windows user has no security identifier.");
    }

    private ProfileContext ToContext(Account account, string path) =>
        new(account.Id, account.ProviderId, account.ProfileDirectoryName, path,
            GetScratchPath(account));

    private static void DeleteDirectoryContents(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory).ToArray())
        {
            var fullPath = Path.GetFullPath(entry);

            if (!IsDirectChild(fullPath, directory))
            {
                throw new ProfilePathException("A profile entry resolved outside its profile directory.");
            }

            var attributes = File.GetAttributes(fullPath);

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // Delete the link itself; never traverse into an unknown target.
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    Directory.Delete(fullPath, recursive: false);
                }
                else
                {
                    File.Delete(fullPath);
                }

                continue;
            }

            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(fullPath, attributes & ~FileAttributes.ReadOnly);
            }

            if (attributes.HasFlag(FileAttributes.Directory))
            {
                DeleteDirectoryContents(fullPath);
                Directory.Delete(fullPath, recursive: false);
                continue;
            }

            File.Delete(fullPath);
        }
    }

    private static bool IsDirectChild(string path, string parent)
    {
        var parentWithSeparator = Path.EndsInDirectorySeparator(parent)
            ? parent
            : parent + Path.DirectorySeparatorChar;

        return !string.Equals(path, parent, StringComparison.OrdinalIgnoreCase)
            && path.StartsWith(parentWithSeparator, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Raised when the app-owned profile for an account is missing.</summary>
public sealed class ProfileNotFoundException : ProfilePathException
{
    public ProfileNotFoundException(string message)
        : base(message)
    {
    }
}
