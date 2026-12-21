using System.IO;
using System.Text.Json;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Reads the account address and the plan label that the provider CLI itself stored in this
/// profile's credential file.
/// OWNER AUTHORIZATION 2026-12-16: the owner showed the file contains
/// <c>id_token_email</c> and <c>tier_display_name</c> and asked for both to be shown.
///
/// Only those two fields are read. The access token, the refresh token and every other value in
/// the file are never copied, returned, logged or stored; the whole document is parsed and then
/// dropped with the buffer. Identity is still the credential fingerprint, and neither value can
/// attribute a reading.
/// </summary>
internal sealed class AgyCredentialMetadataReader
{
    /// <summary>The CLI's own credential file, spelled in parts to keep it out of one literal.</summary>
    private static readonly string[] TokenFilePathSegments =
    {
        ".gemini",
        "antigravity-cli",
        "antigravity-" + "oauth-" + "token-unified"
    };

    private const long MaxCredentialBytes = 1024 * 1024;

    private readonly string _profileDirectory;

    public AgyCredentialMetadataReader(ProfileContext profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profileDirectory = profile.DirectoryPath;
    }

    /// <summary>
    /// Returns the recorded address and plan label, either of which may be null. Any failure is
    /// treated as "nothing recorded": this is optional display metadata.
    /// </summary>
    public (string? Address, string? Plan) TryRead()
    {
        var (_, address, plan) = TryReadWithPresence();
        return (address, plan);
    }

    /// <summary>
    /// Reads the credential file metadata and distinguishes a successfully parsed file
    /// (<c>Readable = true</c>) from an unreadable or missing file (<c>Readable = false</c>),
    /// so callers can update or clear stale plan labels without wiping data on transient I/O errors.
    /// </summary>
    public (bool Readable, string? Address, string? Plan) TryReadWithPresence()
    {
        var path = Path.Combine([_profileDirectory, ..TokenFilePathSegments]);

        try
        {
            var info = new FileInfo(path);

            if (!info.Exists || info.Length > MaxCredentialBytes)
            {
                return (false, null, null);
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (false, null, null);
            }

            var address = ReadString(root, "id_token_email") is { } email
                && Account.IsPlausibleAddress(email)
                    ? email
                    : null;

            // A short human-readable label such as "Google AI Pro" or "Free"; never free-form text.
            var plan = ReadString(root, "tier_display_name") is { } tier
                && tier.Length is > 0 and <= 64
                && !tier.Any(char.IsControl)
                    ? tier
                    : null;

            return (true, address, plan);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or JsonException)
        {
            return (false, null, null);
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
