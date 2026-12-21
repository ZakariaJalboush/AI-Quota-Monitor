using System.Text.Json;
using System.Text.Json.Serialization;
using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Parses the verified <c>agy usage --json</c> envelope.
///
/// Contract (observed on CLI 1.5.30, synthetic fixtures only):
/// root.status = "SUCCESS"
/// root.command.name = "usage"
/// root.command.data.groups[].name
/// root.command.data.groups[].buckets[].id / name / window / remaining_fraction / reset_time / disabled
///
/// The payload contains no account identity. Attribution comes from the profile context and
/// from the identity line the CLI emits during the same invocation; this parser never guesses it.
/// </summary>
public static class UsageJsonParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 16
    };

    /// <summary>
    /// Parses one response for <paramref name="accountId"/>. Unknown groups, buckets, and extra
    /// properties are preserved or ignored rather than dropped, and malformed quota values are
    /// marked unavailable instead of being clamped.
    /// </summary>
    public static QuotaSnapshot Parse(string json, Guid accountId, DateTimeOffset fetchedUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new QuotaParseException("The quota response was empty.");
        }

        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("Account id is required.", nameof(accountId));
        }

        if (fetchedUtc == default)
        {
            throw new ArgumentException("Fetch time is required.", nameof(fetchedUtc));
        }

        EnvelopeDto? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<EnvelopeDto>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new QuotaParseException(
                "The quota response was not valid JSON for the expected schema.",
                ex);
        }

        if (envelope is null)
        {
            throw new QuotaParseException("The quota response did not contain a JSON object.");
        }

        if (!string.Equals(envelope.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            throw new QuotaParseException("The provider did not report a successful quota read.");
        }

        if (envelope.Command is null
            || !string.Equals(envelope.Command.Name, "usage", StringComparison.Ordinal))
        {
            throw new QuotaParseException("The response was not produced by the usage command.");
        }

        var groupsDto = envelope.Command.Data?.Groups;
        if (groupsDto is null || groupsDto.Count == 0)
        {
            throw new QuotaParseException("The quota response contains no groups.");
        }

        var groups = new List<QuotaGroup>(groupsDto.Count);
        foreach (var groupDto in groupsDto)
        {
            if (groupDto is null)
            {
                throw new QuotaParseException("The quota response contains an empty group.");
            }

            if (string.IsNullOrWhiteSpace(groupDto.Name))
            {
                throw new QuotaParseException("A quota group is missing its name.");
            }

            if (groupDto.Buckets is null || groupDto.Buckets.Count == 0)
            {
                throw new QuotaParseException("A quota group contains no buckets.");
            }

            var buckets = new List<QuotaBucket>(groupDto.Buckets.Count);
            var bucketIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bucketDto in groupDto.Buckets)
            {
                if (bucketDto is null)
                {
                    throw new QuotaParseException("The quota response contains an empty bucket.");
                }

                if (string.IsNullOrWhiteSpace(bucketDto.Id))
                {
                    throw new QuotaParseException("A quota bucket is missing its id.");
                }

                if (!bucketIds.Add(bucketDto.Id))
                {
                    throw new QuotaParseException("A quota group contains duplicate bucket ids.");
                }

                var state = QuotaValueState.Missing;
                double? fraction = null;

                if (bucketDto.RemainingFraction is double raw)
                {
                    if (!double.IsFinite(raw) || raw < 0 || raw > 1)
                    {
                        state = QuotaValueState.OutOfRange;
                    }
                    else
                    {
                        state = QuotaValueState.Valid;
                        fraction = raw;
                    }
                }

                try
                {
                    buckets.Add(new QuotaBucket(
                        bucketDto.Id,
                        bucketDto.Name,
                        bucketDto.Window,
                        fraction,
                        state,
                        bucketDto.ResetTime,
                        bucketDto.Disabled ?? false));
                }
                catch (ArgumentException ex)
                {
                    throw new QuotaParseException("A quota bucket failed schema validation.", ex);
                }
            }

            try
            {
                groups.Add(new QuotaGroup(groupDto.Name, buckets));
            }
            catch (ArgumentException ex)
            {
                throw new QuotaParseException("A quota group failed schema validation.", ex);
            }
        }

        return new QuotaSnapshot(accountId, fetchedUtc, QuotaStatus.Success, groups);
    }

    private sealed class EnvelopeDto
    {
        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("command")]
        public CommandDto? Command { get; init; }
    }

    private sealed class CommandDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("data")]
        public CommandDataDto? Data { get; init; }
    }

    private sealed class CommandDataDto
    {
        [JsonPropertyName("groups")]
        public List<GroupDto?>? Groups { get; init; }
    }

    private sealed class GroupDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("buckets")]
        public List<BucketDto?>? Buckets { get; init; }
    }

    private sealed class BucketDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("window")]
        public string? Window { get; init; }

        [JsonPropertyName("remaining_fraction")]
        public double? RemainingFraction { get; init; }

        [JsonPropertyName("reset_time")]
        public DateTimeOffset? ResetTime { get; init; }

        [JsonPropertyName("disabled")]
        public bool? Disabled { get; init; }
    }
}
