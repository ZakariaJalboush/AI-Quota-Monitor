namespace AiQuotaMonitor.Models;

/// <summary>
/// Describes whether a bucket carried a usable remaining-quota value.
/// Missing and out-of-range values are never clamped or replaced with an invented number.
/// </summary>
public enum QuotaValueState
{
    Valid,
    Missing,
    OutOfRange
}
