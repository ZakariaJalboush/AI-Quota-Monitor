namespace AiQuotaMonitor.Providers;

/// <summary>
/// A quota response did not match the verified provider schema. Messages never contain
/// the raw payload, headers, or credential material.
/// </summary>
public sealed class QuotaParseException : Exception
{
    public QuotaParseException(string message)
        : base(message)
    {
    }

    public QuotaParseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
