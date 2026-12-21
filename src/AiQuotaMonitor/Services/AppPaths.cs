using System.IO;

namespace AiQuotaMonitor.Services;

/// <summary>
/// App-owned storage locations. Nothing is created until a write is requested.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory is required.", nameof(rootDirectory));
        }

        if (!Path.IsPathFullyQualified(rootDirectory))
        {
            throw new ArgumentException("Root directory must be an absolute path.", nameof(rootDirectory));
        }

        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string AccountsFile => Path.Combine(RootDirectory, "accounts.json");

    public string SettingsFile => Path.Combine(RootDirectory, "settings.json");

    public string ProfilesDirectory => Path.Combine(RootDirectory, "profiles");

    public static AppPaths CreateDefault() =>
        ForLocalRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static AppPaths ForLocalRoot(string local)
    {
        if (!Path.IsPathFullyQualified(local)) throw new InvalidOperationException("Local app data unavailable.");
        return new AppPaths(Path.Combine(local, "AI QUOTA MONITOR"));
    }
}
