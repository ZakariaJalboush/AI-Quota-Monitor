namespace AiQuotaMonitor.Models;

/// <summary>
/// Non-secret application settings. The refresh interval applies to both visible and hidden modes;
/// there is intentionally no separate hidden-mode interval.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultRefreshIntervalMinutes = 5;
    public const int MinRefreshIntervalMinutes = 1;
    public const int MaxRefreshIntervalMinutes = 1440;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Minutes between automatic refresh cycles. Default is 5 in every mode.</summary>
    public int RefreshIntervalMinutes { get; init; } = DefaultRefreshIntervalMinutes;

    public string Language { get; init; } = "en";

    public bool CloseToTray { get; init; } = true;

    public bool AlwaysOnTop { get; init; }

    public bool StartWithWindows { get; init; }

    public void Validate()
    {
        if (Language is not ("en" or "ar"))
            throw new ArgumentException("Unsupported display language.", nameof(Language));

        if (SchemaVersion != CurrentSchemaVersion)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SchemaVersion),
                "Unsupported settings schema version.");
        }

        if (RefreshIntervalMinutes < MinRefreshIntervalMinutes
            || RefreshIntervalMinutes > MaxRefreshIntervalMinutes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RefreshIntervalMinutes),
                $"Refresh interval must be between {MinRefreshIntervalMinutes} and {MaxRefreshIntervalMinutes} minutes.");
        }
    }
}
