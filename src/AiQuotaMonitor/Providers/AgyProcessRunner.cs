using System.Diagnostics;
using System.IO;
using System.Text;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

public sealed class AgyProcessRunnerOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxStdoutBytes { get; init; } = 512 * 1024;

    public int MaxStderrBytes { get; init; } = 64 * 1024;

    public TimeSpan KillGracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    public void Validate()
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Timeout must be positive and at most ten minutes.");
        }

        if (MaxStdoutBytes <= 0 || MaxStdoutBytes > 64 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxStdoutBytes), "Stdout limit is out of range.");
        }

        if (MaxStderrBytes <= 0 || MaxStderrBytes > 16 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxStderrBytes), "Stderr limit is out of range.");
        }

        if (KillGracePeriod < TimeSpan.FromMilliseconds(100) || KillGracePeriod > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(KillGracePeriod), "Kill grace period is out of range.");
        }
    }
}

public sealed record AgyProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration);

/// <summary>
/// Runs the approved CLI with a fixed argument list and a minimal explicit environment.
/// The binary is revalidated against its owner approval before every run, the process is
/// created suspended inside a Job Object, and only then resumed. One read is bounded by time
/// and output size, stdout and stderr are drained concurrently, and the whole owned tree is
/// terminated on success, timeout, cancellation or output overflow. If containment cannot be
/// established or verified, the process is not started.
/// </summary>
public sealed class AgyProcessRunner
{
    public static readonly IReadOnlyList<string> UsageArguments =
        Array.AsReadOnly(new[] { "usage", "--json" });

    private const int MaxEnvironmentEntries = 64;
    private const int MaxEnvironmentKeyLength = 256;
    private const int MaxEnvironmentValueLength = 32 * 1024;

    private readonly ApprovedCliExecutable _executable;
    private readonly AgyProcessRunnerOptions _options;

    public AgyProcessRunner(ApprovedCliExecutable executable, AgyProcessRunnerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(executable);

        options ??= new AgyProcessRunnerOptions();
        options.Validate();

        _executable = executable;
        _options = options;
    }

    public ApprovedCliExecutable Executable => _executable;

    /// <summary>
    /// Executes <c>usage --json</c> in <paramref name="workingDirectory"/> with exactly the
    /// supplied environment variables and no inherited ones.
    /// </summary>
    public Task<AgyProcessResult> ReadUsageAsync(
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory))
        {
            throw new ArgumentException("Working directory must be an absolute path.", nameof(workingDirectory));
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new ArgumentException("Working directory does not exist.", nameof(workingDirectory));
        }

        var copiedEnvironment = CopyEnvironment(environment);

        return RunAsync(workingDirectory, copiedEnvironment, cancellationToken);
    }

    private async Task<AgyProcessResult> RunAsync(
        string workingDirectory,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        // Reject any binary change since the owner approval, before creating anything.
        _executable.Revalidate();

        using var job = Win32JobObject.TryCreateKillOnClose()
            ?? throw new AgyProcessContainmentException(
                "A Job Object could not be created; the CLI was not started.");

        var stopwatch = Stopwatch.StartNew();

        using var owned = Win32ProcessLauncher.Start(
            _executable.FullPath,
            UsageArguments,
            workingDirectory,
            environment,
            job);

        var process = owned.Process;

        using var overflowCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(_options.Timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token,
            overflowCts.Token);

        var stdoutTask = ReadBoundedAsync(
            owned.StandardOutput,
            _options.MaxStdoutBytes,
            () => CancelSilently(overflowCts));

        var stderrTask = ReadBoundedAsync(
            owned.StandardError,
            _options.MaxStderrBytes,
            () => CancelSilently(overflowCts));

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TerminateAsync(process, job).ConfigureAwait(false);

            var stdout = await AwaitReaderAsync(stdoutTask).ConfigureAwait(false);
            var stderr = await AwaitReaderAsync(stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The quota read was canceled.", cancellationToken);
            }

            if (overflowCts.IsCancellationRequested || stdout.Overflowed || stderr.Overflowed)
            {
                throw new AgyOutputLimitExceededException("The CLI output exceeded the configured limit.");
            }

            throw new AgyProcessTimeoutException(_options.Timeout);
        }

        // The direct child exited. Terminate any lingering descendants so no reader is kept
        // alive by a grandchild that still owns a pipe write handle, and so nothing survives
        // a successful read.
        job.Terminate();

        var (stdoutText, stdoutOverflowed) = await stdoutTask.ConfigureAwait(false);
        var (stderrText, stderrOverflowed) = await stderrTask.ConfigureAwait(false);

        if (overflowCts.IsCancellationRequested || stdoutOverflowed || stderrOverflowed)
        {
            throw new AgyOutputLimitExceededException("The CLI output exceeded the configured limit.");
        }

        stopwatch.Stop();
        return new AgyProcessResult(process.ExitCode, stdoutText, stderrText, stopwatch.Elapsed);
    }

    private async Task TerminateAsync(Process process, Win32JobObject job)
    {
        job.Terminate();

        using var graceCts = new CancellationTokenSource(_options.KillGracePeriod);
        try
        {
            await process.WaitForExitAsync(graceCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Closing the Job Object handle on disposal remains the last-resort cleanup.
        }
    }

    private async Task<(string Text, bool Overflowed)> AwaitReaderAsync(
        Task<(string Text, bool Overflowed)> reader)
    {
        var completed = await Task.WhenAny(reader, Task.Delay(_options.KillGracePeriod)).ConfigureAwait(false);

        if (!ReferenceEquals(completed, reader))
        {
            _ = reader.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return (string.Empty, Overflowed: false);
        }

        return await reader.ConfigureAwait(false);
    }

    private static async Task<(string Text, bool Overflowed)> ReadBoundedAsync(
        Stream stream,
        int maxBytes,
        Action onOverflow)
    {
        var buffer = new byte[16 * 1024];
        using var captured = new MemoryStream(capacity: Math.Min(maxBytes, 64 * 1024));
        var overflowed = false;
        long total = 0;

        while (true)
        {
            int read;

            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            if (!overflowed)
            {
                var remaining = maxBytes - total;

                if (read <= remaining)
                {
                    captured.Write(buffer, 0, read);
                }
                else
                {
                    if (remaining > 0)
                    {
                        captured.Write(buffer, 0, (int)remaining);
                    }

                    overflowed = true;
                    onOverflow();
                }
            }

            total += read;
        }

        var text = Encoding.UTF8.GetString(captured.GetBuffer(), 0, (int)captured.Length);
        return (text, overflowed);
    }

    private static Dictionary<string, string> CopyEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        if (environment.Count > MaxEnvironmentEntries)
        {
            throw new ArgumentException("Too many environment variables.", nameof(environment));
        }

        var copy = new Dictionary<string, string>(environment.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var pair in environment)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)
                || pair.Key.Length > MaxEnvironmentKeyLength
                || pair.Key.Contains('=')
                || pair.Key.Any(char.IsControl))
            {
                throw new ArgumentException("Environment variable name is invalid.", nameof(environment));
            }

            if (pair.Value is null
                || pair.Value.Length > MaxEnvironmentValueLength
                || pair.Value.Contains('\0'))
            {
                throw new ArgumentException("Environment variable value is invalid.", nameof(environment));
            }

            if (!copy.TryAdd(pair.Key, pair.Value))
            {
                throw new ArgumentException("Environment contains duplicate names.", nameof(environment));
            }
        }

        return copy;
    }

    private static void CancelSilently(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The read already completed.
        }
    }
}
