namespace AiQuotaMonitor.Models;

/// <summary>
/// One quota window reported by a provider, for example a five-hour or weekly limit.
/// Instances are immutable and enforce their own invariants.
/// </summary>
public sealed class QuotaBucket
{
    public QuotaBucket(
        string id,
        string? name,
        string? window,
        double? remainingFraction,
        QuotaValueState valueState,
        DateTimeOffset? resetUtc,
        bool disabled)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Bucket id is required.", nameof(id));
        }

        if (id.Length > 128)
        {
            throw new ArgumentException("Bucket id is too long.", nameof(id));
        }

        if (id.Any(char.IsControl))
        {
            throw new ArgumentException("Bucket id must not contain control characters.", nameof(id));
        }

        ValidateLabel(name, nameof(name), 256);
        ValidateLabel(window, nameof(window), 32);

        if (valueState == QuotaValueState.Valid)
        {
            if (remainingFraction is not double value || !double.IsFinite(value) || value < 0 || value > 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(remainingFraction),
                    "A valid quota value must be a finite number between 0 and 1.");
            }
        }
        else if (remainingFraction is not null)
        {
            throw new ArgumentException(
                "A bucket without a valid value must not carry a fraction.",
                nameof(remainingFraction));
        }

        Id = id;
        Name = string.IsNullOrWhiteSpace(name) ? null : name;
        Window = string.IsNullOrWhiteSpace(window) ? null : window;
        RemainingFraction = remainingFraction;
        ValueState = valueState;
        ResetUtc = resetUtc?.ToUniversalTime();
        Disabled = disabled;
    }

    public string Id { get; }

    public string? Name { get; }

    public string? Window { get; }

    /// <summary>
    /// Remaining quota in the inclusive range [0, 1], or <see langword="null"/> when
    /// <see cref="ValueState"/> is not <see cref="QuotaValueState.Valid"/>.
    /// </summary>
    public double? RemainingFraction { get; }

    public QuotaValueState ValueState { get; }

    /// <summary>UTC reset instant, or <see langword="null"/> when the provider did not report one.</summary>
    public DateTimeOffset? ResetUtc { get; }

    public bool Disabled { get; }

    private static void ValidateLabel(string? text, string parameterName, int maxLength)
    {
        if (text is null)
        {
            return;
        }

        if (text.Length > maxLength)
        {
            throw new ArgumentException("Label is too long.", parameterName);
        }

        if (text.Any(char.IsControl))
        {
            throw new ArgumentException("Label must not contain control characters.", parameterName);
        }
    }
}
