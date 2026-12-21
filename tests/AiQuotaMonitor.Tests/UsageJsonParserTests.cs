using System.Text.Json;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class UsageJsonParserTests
{
    private static readonly Guid AccountId = TestAccounts.Id;

    private static readonly DateTimeOffset Fetched =
        new(2026, 12, 13, 15, 56, 26, TimeSpan.Zero);

    [Fact]
    public void Parse_ValidResponse_ReturnsGroupsAndBuckets()
    {
        var snapshot = UsageJsonParser.Parse(UsageFixtures.FullResponse, AccountId, Fetched);

        Assert.Equal(QuotaStatus.Success, snapshot.Status);
        Assert.Equal(AccountId, snapshot.AccountId);
        Assert.Equal(Fetched, snapshot.FetchedUtc);
        Assert.Equal(2, snapshot.Groups.Count);

        var gemini = snapshot.Groups[0];
        Assert.Equal("Gemini Models", gemini.Name);
        Assert.Equal(2, gemini.Buckets.Count);

        var weekly = gemini.Buckets[0];
        Assert.Equal("gemini-weekly", weekly.Id);
        Assert.Equal("weekly", weekly.Window);
        Assert.Equal(QuotaValueState.Valid, weekly.ValueState);
        Assert.Equal(0.111, weekly.RemainingFraction!.Value, 6);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 20, 41, 33, TimeSpan.Zero), weekly.ResetUtc);

        var thirdParty = snapshot.Groups[1];
        Assert.Equal("Claude and GPT models", thirdParty.Name);
        Assert.Null(thirdParty.Buckets[0].ResetUtc);
        Assert.Null(thirdParty.Buckets[1].ResetUtc);
    }

    [Fact]
    public void Parse_DoesNotAssumeTwoGroups()
    {
        const string json = """
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": {
                  "groups": [
                    { "name": "A", "buckets": [ { "id": "a1", "remaining_fraction": 0.1 } ] },
                    { "name": "B", "buckets": [ { "id": "b1", "remaining_fraction": 0.2 } ] },
                    { "name": "C", "buckets": [ { "id": "c1", "remaining_fraction": 0.3 } ] }
                  ]
                }
              }
            }
            """;

        var snapshot = UsageJsonParser.Parse(json, AccountId, Fetched);

        Assert.Equal(3, snapshot.Groups.Count);
        Assert.Equal(new[] { "A", "B", "C" }, snapshot.Groups.Select(g => g.Name));
    }

    [Fact]
    public void Parse_PreservesUnknownBucket()
    {
        var json = UsageFixtures.WithBuckets("""
            {
              "id": "future-window",
              "name": "Future monthly limit",
              "window": "monthly",
              "remaining_fraction": 0.42
            }
            """);

        var snapshot = UsageJsonParser.Parse(json, AccountId, Fetched);
        var bucket = Assert.Single(Assert.Single(snapshot.Groups).Buckets);

        Assert.Equal("future-window", bucket.Id);
        Assert.Equal("Future monthly limit", bucket.Name);
        Assert.Equal("monthly", bucket.Window);
        Assert.Equal(0.42, bucket.RemainingFraction!.Value, 6);
    }

    [Fact]
    public void Parse_MissingFraction_IsMarkedMissingAndNotInvented()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "b1", "name": "No value" }
            """);

        var bucket = Assert.Single(Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets);

        Assert.Equal(QuotaValueState.Missing, bucket.ValueState);
        Assert.Null(bucket.RemainingFraction);
    }

    [Fact]
    public void Parse_NullFraction_IsMarkedMissing()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "b1", "remaining_fraction": null }
            """);

        var bucket = Assert.Single(Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets);

        Assert.Equal(QuotaValueState.Missing, bucket.ValueState);
        Assert.Null(bucket.RemainingFraction);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    [InlineData(100.0)]
    public void Parse_OutOfRangeFraction_IsMarkedOutOfRangeAndNotClamped(double fraction)
    {
        var json = UsageFixtures.WithBuckets($$"""
            { "id": "b1", "remaining_fraction": {{fraction.ToString(System.Globalization.CultureInfo.InvariantCulture)}} }
            """);

        var bucket = Assert.Single(Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets);

        Assert.Equal(QuotaValueState.OutOfRange, bucket.ValueState);
        Assert.Null(bucket.RemainingFraction);
    }

    [Fact]
    public void Parse_ZeroAndOne_AreValid()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "zero", "remaining_fraction": 0 },
            { "id": "one", "remaining_fraction": 1 }
            """);

        var buckets = Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets;

        Assert.Equal(0.0, buckets[0].RemainingFraction!.Value);
        Assert.Equal(1.0, buckets[1].RemainingFraction!.Value);
        Assert.All(buckets, b => Assert.Equal(QuotaValueState.Valid, b.ValueState));
    }

    [Fact]
    public void Parse_UnavailableBucketsArePreserved()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "missing", "name": "No value" },
            { "id": "bad", "name": "Bad value", "remaining_fraction": 2.0 }
            """);

        var buckets = Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets;

        Assert.Equal(2, buckets.Count);
        Assert.Equal(QuotaValueState.Missing, buckets[0].ValueState);
        Assert.Equal(QuotaValueState.OutOfRange, buckets[1].ValueState);
    }

    [Fact]
    public void Parse_ResetTimeNull_IsNull()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "b1", "remaining_fraction": 0.5, "reset_time": null }
            """);

        var bucket = Assert.Single(Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets);

        Assert.Null(bucket.ResetUtc);
    }

    [Fact]
    public void Parse_ResetTimeWithOffset_IsNormalizedToUtc()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "b1", "remaining_fraction": 0.5, "reset_time": "2026-12-14T23:41:33+03:00" }
            """);

        var bucket = Assert.Single(Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets);

        Assert.Equal(new DateTimeOffset(2026, 12, 14, 20, 41, 33, TimeSpan.Zero), bucket.ResetUtc);
        Assert.Equal(TimeSpan.Zero, bucket.ResetUtc!.Value.Offset);
    }

    [Fact]
    public void Parse_DisabledFlag_IsPreserved()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "disabled", "remaining_fraction": 0.5, "disabled": true },
            { "id": "default", "remaining_fraction": 0.5 }
            """);

        var buckets = Assert.Single(UsageJsonParser.Parse(json, AccountId, Fetched).Groups).Buckets;

        Assert.True(buckets[0].Disabled);
        Assert.False(buckets[1].Disabled);
    }

    [Fact]
    public void Parse_UnknownProperties_AreIgnored()
    {
        var json = UsageFixtures.WithBuckets(
            """
            {
              "id": "b1",
              "remaining_fraction": 0.5,
              "future_field": { "nested": [1, 2, 3] }
            }
            """,
            extraRootProperties: "\"futureRoot\": 42,");

        var snapshot = UsageJsonParser.Parse(json, AccountId, Fetched);

        Assert.Equal(QuotaStatus.Success, snapshot.Status);
        Assert.Single(Assert.Single(snapshot.Groups).Buckets);
    }

    [Fact]
    public void Parse_NonSuccessStatus_Throws()
    {
        var json = UsageFixtures.WithBuckets(
            """{ "id": "b1", "remaining_fraction": 0.5 }""",
            status: "ERROR");

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_NonUsageCommand_Throws()
    {
        var json = UsageFixtures.WithBuckets(
            """{ "id": "b1", "remaining_fraction": 0.5 }""",
            commandName: "credits");

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_MissingGroups_Throws()
    {
        const string json = """
            { "status": "SUCCESS", "command": { "name": "usage", "data": { } } }
            """;

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_EmptyGroups_Throws()
    {
        const string json = """
            { "status": "SUCCESS", "command": { "name": "usage", "data": { "groups": [] } } }
            """;

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_EmptyBuckets_Throws()
    {
        const string json = """
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": { "groups": [ { "name": "G", "buckets": [] } ] }
              }
            }
            """;

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_MissingBucketId_Throws()
    {
        var json = UsageFixtures.WithBuckets("""
            { "remaining_fraction": 0.5 }
            """);

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_DuplicateBucketIds_Throws()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "duplicate", "remaining_fraction": 0.5 },
            { "id": "duplicate", "remaining_fraction": 0.6 }
            """);

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_MalformedJson_ThrowsWithJsonInnerException()
    {
        var exception = Assert.Throws<QuotaParseException>(
            () => UsageJsonParser.Parse("{ \"status\": ", AccountId, Fetched));

        Assert.IsType<JsonException>(exception.InnerException);
    }

    [Fact]
    public void Parse_InvalidResetTimestamp_Throws()
    {
        var json = UsageFixtures.WithBuckets("""
            { "id": "b1", "remaining_fraction": 0.5, "reset_time": "not-a-date" }
            """);

        Assert.Throws<QuotaParseException>(() => UsageJsonParser.Parse(json, AccountId, Fetched));
    }

    [Fact]
    public void Parse_EmptyString_Throws()
    {
        Assert.Throws<QuotaParseException>(
            () => UsageJsonParser.Parse("   ", AccountId, Fetched));
    }

    [Fact]
    public void Parse_NonObjectJson_Throws()
    {
        Assert.Throws<QuotaParseException>(
            () => UsageJsonParser.Parse("[]", AccountId, Fetched));
    }

    [Fact]
    public void Parse_UnknownGroupName_IsPreserved()
    {
        var json = UsageFixtures.WithBuckets("""{ "id": "b1", "remaining_fraction": 0.5 }""");

        var snapshot = UsageJsonParser.Parse(json, AccountId, Fetched);

        Assert.Equal("Test group", Assert.Single(snapshot.Groups).Name);
    }
}
