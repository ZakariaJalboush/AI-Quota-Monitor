using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Presentation;

/// <summary>
/// Keeps the last successful reading of every account on disk, so a restart shows the previous
/// values immediately instead of an empty dashboard. Only quota numbers, labels and timestamps
/// are stored: never a token, a session, an email address, or any other credential material.
/// A corrupt or unreadable file is ignored, never fatal.
/// </summary>
internal sealed class QuotaCacheFile
{
    private const int CurrentSchemaVersion = 1;

    /// <summary>Readings older than this are not worth restoring.</summary>
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(8);

    private readonly string _path;

    public QuotaCacheFile(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = Path.Combine(paths.RootDirectory, "quota-cache.json");
    }

    /// <summary>Restores every reading still young enough into the live cache.</summary>
    public void Restore(SnapshotCache cache, IReadOnlyList<Account> accounts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(accounts);

        if (!File.Exists(_path))
        {
            return;
        }

        QuotaCacheDocument? document;

        try
        {
            document = AtomicJsonFile.Read<QuotaCacheDocument>(_path);
        }
        catch (Exception error) when (error is InvalidDataException or IOException
            or UnauthorizedAccessException or JsonException)
        {
            return;
        }

        if (document is null || document.SchemaVersion != CurrentSchemaVersion || document.Readings is null)
        {
            return;
        }

        // Only accounts that still exist may contribute a reading; a removed account's data must
        // never reappear under a reused label.
        var known = accounts.Select(account => account.Id).ToHashSet();

        foreach (var reading in document.Readings)
        {
            if (reading is null || !known.Contains(reading.AccountId))
            {
                continue;
            }

            var snapshot = TryBuild(reading, known, now);
            if (snapshot is not null)
            {
                cache.RecordSuccess(snapshot);
            }
        }
    }

    /// <summary>Writes the current successful readings, dropping anything too old or unknown.</summary>
    public void Save(SnapshotCache cache, IReadOnlyList<Account> accounts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(accounts);

        var known = accounts.Select(account => account.Id).ToHashSet();
        var readings = new List<StoredReading>();

        foreach (var item in cache.GetAll())
        {
            if (item.Snapshot is not { Status: QuotaStatus.Success } snapshot || !known.Contains(item.AccountId))
            {
                continue;
            }

            var stored = ToStored(snapshot);
            if (stored is null)
            {
                continue;
            }

            // Refresh the age here: a stale file must not be rewritten forever.
            if (now - snapshot.FetchedUtc > MaximumAge)
            {
                continue;
            }

            readings.Add(stored);
        }

        try
        {
            AtomicJsonFile.Write(_path, new QuotaCacheDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                Readings = readings.ToArray()
            });
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Persisting is an optimisation; losing it must never disturb a running monitor.
        }
    }

    private static StoredReading? ToStored(QuotaSnapshot snapshot)
    {
        var groups = new List<StoredGroup>(snapshot.Groups.Count);

        foreach (var group in snapshot.Groups)
        {
            var buckets = group.Buckets
                .Select(bucket => new StoredBucket
                {
                    Id = bucket.Id,
                    Name = bucket.Name,
                    Window = bucket.Window,
                    RemainingFraction = bucket.RemainingFraction,
                    ValueState = bucket.ValueState,
                    ResetUtc = bucket.ResetUtc,
                    Disabled = bucket.Disabled
                })
                .ToArray();

            groups.Add(new StoredGroup { Name = group.Name, Buckets = buckets });
        }

        return new StoredReading
        {
            AccountId = snapshot.AccountId,
            FetchedUtc = snapshot.FetchedUtc,
            Groups = groups.ToArray()
        };
    }

    private static QuotaSnapshot? TryBuild(StoredReading reading, HashSet<Guid> known, DateTimeOffset now)
    {
        if (!known.Contains(reading.AccountId) || reading.FetchedUtc == default)
        {
            return null;
        }

        if (now - reading.FetchedUtc > MaximumAge || reading.FetchedUtc - now > TimeSpan.FromMinutes(5))
        {
            return null;
        }

        try
        {
            var groups = reading.Groups
                .Select(group => new QuotaGroup(
                    group.Name,
                    group.Buckets
                        .Select(bucket => new QuotaBucket(
                            bucket.Id,
                            bucket.Name,
                            bucket.Window,
                            bucket.RemainingFraction,
                            bucket.ValueState,
                            bucket.ResetUtc,
                            bucket.Disabled))
                        .ToArray()))
                .ToArray();

            if (groups.Length == 0)
            {
                return null;
            }

            // Rebuilt through the real snapshot constructor, so a tampered or malformed file is
            // rejected by the same validation a live reading goes through.
            return new QuotaSnapshot(reading.AccountId, reading.FetchedUtc, QuotaStatus.Success, groups);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private sealed class QuotaCacheDocument
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("readings")]
        public StoredReading?[]? Readings { get; set; }
    }

    private sealed class StoredReading
    {
        [JsonPropertyName("accountId")]
        public Guid AccountId { get; set; }

        [JsonPropertyName("fetchedUtc")]
        public DateTimeOffset FetchedUtc { get; set; }

        [JsonPropertyName("groups")]
        public StoredGroup[] Groups { get; set; } = [];
    }

    private sealed class StoredGroup
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("buckets")]
        public StoredBucket[] Buckets { get; set; } = [];
    }

    private sealed class StoredBucket
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("window")]
        public string? Window { get; set; }

        [JsonPropertyName("remainingFraction")]
        public double? RemainingFraction { get; set; }

        [JsonPropertyName("valueState")]
        public QuotaValueState ValueState { get; set; }

        [JsonPropertyName("resetUtc")]
        public DateTimeOffset? ResetUtc { get; set; }

        [JsonPropertyName("disabled")]
        public bool Disabled { get; set; }
    }
}
