using System.IO;
using System.Text.Json.Serialization;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Services;

/// <summary>
/// The owner's one-time consent to run one exact CLI binary, stored as non-secret data.
/// </summary>
/// <remarks>
/// The approval records the absolute path, the full SHA-256 and the version that the owner saw
/// and accepted. It is not a capability token: every load re-inspects the file, so a replaced,
/// updated or redirected binary no longer matches and is reported as needing a fresh approval.
/// Storing a hash never protects against an attacker who can already rewrite the file and this
/// store together; it protects against silently running a different binary than the approved one.
/// </remarks>
public sealed class CliApprovalRecord
{
    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("approvedUtc")]
    public DateTimeOffset ApprovedUtc { get; init; }

    [JsonIgnore]
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// Loads and saves <see cref="CliApprovalRecord"/> in app-owned storage.
/// </summary>
public sealed class CliApprovalStore
{
    private readonly string _filePath;

    public CliApprovalStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _filePath = System.IO.Path.Combine(paths.RootDirectory, "cli-approval.json");
    }

    /// <summary>
    /// The stored record, or <see langword="null"/> when the owner has not approved anything yet
    /// or the file cannot be understood. A malformed record never blocks startup.
    /// </summary>
    public CliApprovalRecord? Load()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var record = AtomicJsonFile.Read<CliApprovalRecord>(_filePath);

            if (string.IsNullOrWhiteSpace(record.Path)
                || string.IsNullOrWhiteSpace(record.Sha256)
                || string.IsNullOrWhiteSpace(record.Version))
            {
                return null;
            }

            return record;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Persists the approval the owner just granted.</summary>
    public void Save(CliApprovalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        AtomicJsonFile.Write(_filePath, record);
    }

    /// <summary>
    /// Resolves the approved executable, or <see langword="null"/> when there is no approval or
    /// the binary no longer matches it. Never throws for an unusable binary: the caller shows
    /// "approval required" instead of failing to start.
    /// </summary>
    public ApprovedCliExecutable? ResolveApproved()
    {
        var record = Load();

        if (record is null)
        {
            return null;
        }

        try
        {
            var approval = new CliExecutableApproval(
                System.Version.Parse(record.Version),
                record.Sha256);

            return CliExecutableValidator.Validate(record.Path, approval);
        }
        catch (CliExecutableValidationException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>True when an approval exists and its binary still matches.</summary>
    public bool IsApproved() => ResolveApproved() is not null;
}
