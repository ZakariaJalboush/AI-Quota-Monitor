namespace AiQuotaMonitor.Providers;

/// <summary>The CLI did not exit within the configured timeout and its process tree was terminated.</summary>
public sealed class AgyProcessTimeoutException : TimeoutException
{
    public AgyProcessTimeoutException(TimeSpan timeout)
        : base($"The CLI did not finish within {timeout.TotalSeconds:0.###} seconds.")
    {
        Timeout = timeout;
    }

    public TimeSpan Timeout { get; }
}

/// <summary>A stream exceeded its byte limit; the process tree was terminated.</summary>
public sealed class AgyOutputLimitExceededException : Exception
{
    public AgyOutputLimitExceededException(string message)
        : base(message)
    {
    }
}

/// <summary>The executable could not be started at all.</summary>
public sealed class AgyProcessStartException : Exception
{
    public AgyProcessStartException(string message)
        : base(message)
    {
    }

    public AgyProcessStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Reliable process containment could not be established, so the CLI was not started (or was
/// terminated before it could run). The runner fails closed instead of running an uncontained
/// process that could outlive the application.
/// </summary>
public sealed class AgyProcessContainmentException : Exception
{
    public AgyProcessContainmentException(string message)
        : base(message)
    {
    }

    public AgyProcessContainmentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The selected executable is not a trusted, supported CLI binary. Messages never contain
/// raw file contents; the caller already knows which path it asked to validate.
/// </summary>
public sealed class CliExecutableValidationException : Exception
{
    public CliExecutableValidationException(string message)
        : base(message)
    {
    }
}
