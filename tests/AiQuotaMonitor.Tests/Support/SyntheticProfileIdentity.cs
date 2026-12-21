using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiQuotaMonitor.Tests.Support;

internal sealed record SyntheticIdentityRecord(
    string ProviderId,
    string ProfileDirectory,
    string Fingerprint,
    string ProfileMarker);

internal sealed record SyntheticRunRecord(
    string ProviderId,
    string Fingerprint,
    string ProfileMarker,
    string RunNonce,
    int ProcessId);

/// <summary>
/// Synthetic app-owned identity files used only by tests. They contain no credentials and are
/// never read by production code. The identity record is written when a synthetic profile is
/// linked; the run record is written by the synthetic CLI during one quota invocation.
/// </summary>
internal static class SyntheticProfileIdentity
{
    public const string IdentityFileName = "synthetic-identity.json";
    public const string RunFileName = "synthetic-run.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string CreateSeed() => Guid.NewGuid().ToString("N");

    public static string CreateMarker() =>
        Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    public static string FingerprintFor(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic:" + seed)))
            .ToLowerInvariant();

    public static void WriteIdentity(
        string profileDirectory,
        string providerId,
        string fingerprint,
        string profileMarker)
    {
        var record = new SyntheticIdentityRecord(
            providerId,
            Path.GetFileName(profileDirectory),
            fingerprint,
            profileMarker);

        File.WriteAllText(
            Path.Combine(profileDirectory, IdentityFileName),
            JsonSerializer.Serialize(record, Options));
    }

    public static SyntheticIdentityRecord? ReadIdentity(string profileDirectory) =>
        Read<SyntheticIdentityRecord>(Path.Combine(profileDirectory, IdentityFileName));

    public static SyntheticRunRecord? ReadRun(string profileDirectory) =>
        Read<SyntheticRunRecord>(Path.Combine(profileDirectory, RunFileName));

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
