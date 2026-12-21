namespace AiQuotaMonitor.Tests.Support;

internal static class UsageFixtures
{
    /// <summary>
    /// Synthetic response with the same shape as the verified CLI 1.5.30 envelope.
    /// No real account data is present.
    /// </summary>
    public const string FullResponse = """
        {
          "conversation_id": "",
          "status": "SUCCESS",
          "response": "synthetic response",
          "duration_seconds": 0,
          "num_turns": 0,
          "usage": {
            "input_tokens": 0,
            "output_tokens": 0,
            "thinking_tokens": 0,
            "cache_read_tokens": 0,
            "total_tokens": 0
          },
          "command": {
            "name": "usage",
            "data": {
              "description": "Synthetic quota response",
              "groups": [
                {
                  "name": "Gemini Models",
                  "description": "Synthetic group",
                  "buckets": [
                    {
                      "id": "gemini-weekly",
                      "name": "Weekly Limit Remaining",
                      "window": "weekly",
                      "remaining_fraction": 0.111,
                      "reset_time": "2026-12-14T20:41:33Z"
                    },
                    {
                      "id": "gemini-5h",
                      "name": "Five Hour Limit Remaining",
                      "window": "5h",
                      "remaining_fraction": 1.0,
                      "reset_time": "2026-12-13T20:56:25Z"
                    }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    {
                      "id": "3p-weekly",
                      "name": "Weekly Limit Remaining",
                      "window": "weekly",
                      "remaining_fraction": 1.0,
                      "reset_time": null
                    },
                    {
                      "id": "3p-5h",
                      "name": "Five Hour Limit Remaining",
                      "window": "5h",
                      "remaining_fraction": 1.0
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

    /// <summary>
    /// Wraps one or more bucket objects in a minimal successful envelope.
    /// <paramref name="extraRootProperties"/> must include its own trailing comma when used.
    /// </summary>
    public static string WithBuckets(
        string bucketsJson,
        string status = "SUCCESS",
        string commandName = "usage",
        string extraRootProperties = "")
    {
        return $$"""
            {
              "status": "{{status}}",
              {{extraRootProperties}}
              "command": {
                "name": "{{commandName}}",
                "data": {
                  "groups": [
                    {
                      "name": "Test group",
                      "buckets": [
                        {{bucketsJson}}
                      ]
                    }
                  ]
                }
              }
            }
            """;
    }
}
