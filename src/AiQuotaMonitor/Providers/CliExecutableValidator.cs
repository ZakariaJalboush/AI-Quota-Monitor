using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Identity of an inspected CLI binary: canonical full path, normalized version, size and
/// SHA-256. Inspection alone never authorizes execution; see <see cref="ApprovedCliExecutable"/>.
/// </summary>
public sealed class CliExecutableInfo
{
    internal CliExecutableInfo(string fullPath, Version version, string sha256, long lengthBytes)
    {
        FullPath = fullPath;
        Version = version;
        Sha256 = sha256;
        LengthBytes = lengthBytes;
    }

    public string FullPath { get; }

    public Version Version { get; }

    /// <summary>
    /// True when the file published no version resource. The owner's approval then binds the
    /// exact bytes by SHA-256 alone.
    /// </summary>
    public bool HasVersion => Version != NoVersion;

    /// <summary>Marker for a file without a version resource.</summary>
    public static readonly Version NoVersion = new(0, 0, 0, 0);

    /// <summary>Lowercase SHA-256 hex, computed over the exact bytes on disk.</summary>
    public string Sha256 { get; }

    public long LengthBytes { get; }
}

/// <summary>
/// The exact version and full SHA-256 that the owner has explicitly approved. Any other
/// version, including a newer one, is rejected; a binary change always requires a new approval.
/// </summary>
public sealed class CliExecutableApproval
{
    private static readonly Regex Sha256Pattern =
        new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public CliExecutableApproval(Version version, string sha256)
    {
        ArgumentNullException.ThrowIfNull(version);

        if (string.IsNullOrWhiteSpace(sha256) || !Sha256Pattern.IsMatch(sha256))
        {
            throw new ArgumentException("The approved SHA-256 must be 64 lowercase hex characters.", nameof(sha256));
        }

        Version = CliExecutableValidator.NormalizeVersion(version);
        Sha256 = sha256;
    }

    public Version Version { get; }

    public string Sha256 { get; }
}

/// <summary>
/// A binary whose exact version and SHA-256 match an explicit owner approval. Instances can
/// only be produced by <see cref="CliExecutableValidator.Validate(string, CliExecutableApproval)"/>,
/// and <see cref="Revalidate"/> checks the file again before every use.
/// </summary>
public sealed class ApprovedCliExecutable
{
    private readonly CliExecutableApproval _approval;

    internal ApprovedCliExecutable(CliExecutableInfo info, CliExecutableApproval approval)
    {
        _approval = approval;
        FullPath = info.FullPath;
        Version = info.Version;
        Sha256 = info.Sha256;
        LengthBytes = info.LengthBytes;
    }

    public string FullPath { get; }

    public Version Version { get; }

    public string Sha256 { get; }

    public long LengthBytes { get; }

    /// <summary>
    /// Recomputes the file identity and rejects any change since the approval was granted.
    /// Call this immediately before every process start.
    /// </summary>
    public void Revalidate() => CliExecutableValidator.Validate(FullPath, _approval);
}

/// <summary>
/// Read-only inspection and approval checks for the explicitly selected CLI executable.
/// No process is started and no network or account access happens here.
/// </summary>
public static class CliExecutableValidator
{
    /// <summary>First CLI version verified to expose <c>agy usage --json</c>.</summary>
    public static readonly Version MinimumSupportedVersion = new(1, 5, 30, 0);

    public const long MaxExecutableBytes = 512L * 1024 * 1024;

    private static readonly Regex Sha256Pattern =
        new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads the candidate binary identity for display and owner approval. This does not
    /// authorize execution; call <see cref="Validate(string, CliExecutableApproval)"/> with
    /// the approved version and hash before running anything.
    /// </summary>
    /// <param name="path">Absolute path, normally supplied by the owner in settings.</param>
    /// <param name="minimumVersion">Defaults to <see cref="MinimumSupportedVersion"/>.</param>
    /// <param name="allowMissingVersion">
    /// When true, a file with no version resource is described with
    /// <see cref="CliExecutableInfo.NoVersion"/> instead of being refused. Every structural
    /// check still applies. Only discovery and the owner's own approval use this, because the
    /// approval binds the exact bytes by SHA-256; a version floor cannot be evaluated without
    /// a version.
    /// </param>
    public static CliExecutableInfo Inspect(
        string path,
        Version? minimumVersion = null,
        bool allowMissingVersion = false)
    {
        var minimum = NormalizeVersion(minimumVersion ?? MinimumSupportedVersion);

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new CliExecutableValidationException("The CLI path is empty.");
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw new CliExecutableValidationException("The CLI path must be absolute.");
        }

        var fullPath = Path.GetFullPath(path);

        if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new CliExecutableValidationException("The CLI path must point to an .exe file.");
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(fullPath);
        }
        catch (FileNotFoundException)
        {
            throw new CliExecutableValidationException("The CLI file does not exist.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new CliExecutableValidationException("The CLI directory does not exist.");
        }

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            throw new CliExecutableValidationException("The CLI path points to a directory.");
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new CliExecutableValidationException("The CLI file is a reparse point.");
        }

        var info = new FileInfo(fullPath);

        if (info.Length <= 0 || info.Length > MaxExecutableBytes)
        {
            throw new CliExecutableValidationException("The CLI file has an unsupported size.");
        }

        using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Span<byte> signature = stackalloc byte[2];
            if (stream.Read(signature) != 2 || signature[0] != (byte)'M' || signature[1] != (byte)'Z')
            {
                throw new CliExecutableValidationException("The CLI file is not a Windows executable.");
            }
        }

        var versionInfo = FileVersionInfo.GetVersionInfo(fullPath);
        var parsed = ParseVersion(versionInfo.FileVersion) ?? ParseVersion(versionInfo.ProductVersion);

        if (parsed is null)
        {
            if (!allowMissingVersion)
            {
                throw new CliExecutableValidationException("The CLI file has no readable version.");
            }

            return new CliExecutableInfo(fullPath, CliExecutableInfo.NoVersion, ComputeSha256(fullPath), info.Length);
        }

        if (parsed < minimum)
        {
            throw new CliExecutableValidationException(
                $"The CLI version {parsed} is older than the supported minimum {minimum}.");
        }

        var sha256 = ComputeSha256(fullPath);

        return new CliExecutableInfo(fullPath, parsed, sha256, info.Length);
    }

    /// <summary>
    /// Authorizes the binary only when its normalized version and full SHA-256 both equal the
    /// owner approval. A newer version is rejected just like an older one.
    /// </summary>
    public static ApprovedCliExecutable Validate(string path, CliExecutableApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);

        // The exact approval is authoritative; the supported-minimum check applies only to
        // unapproved inspection. Tests therefore approve their synthetic host explicitly.
        // A wrapper binary may publish no version resource; the approved SHA-256 is then the
        // whole binding, and every structural check still runs.
        var info = Inspect(path, minimumVersion: new Version(0, 0, 0, 0), allowMissingVersion: true);

        if (info.Version != approval.Version
            || !string.Equals(info.Sha256, approval.Sha256, StringComparison.Ordinal))
        {
            throw new CliExecutableValidationException(
                "The CLI file does not match the approved version and SHA-256.");
        }

        return new ApprovedCliExecutable(info, approval);
    }

    internal static Version NormalizeVersion(Version version) =>
        new(
            version.Major,
            version.Minor,
            Math.Max(version.Build, 0),
            Math.Max(version.Revision, 0));

    private static string ComputeSha256(string fullPath)
    {
        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.SequentialScan);

        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return Version.TryParse(text.Trim(), out var version) ? NormalizeVersion(version) : null;
    }
}
