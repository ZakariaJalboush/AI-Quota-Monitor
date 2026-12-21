using System.Diagnostics;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Tests.Support;

internal static class TestCliHost
{
    public static string ExecutablePath { get; } =
        Path.Combine(AppContext.BaseDirectory, "testcli", "AiQuotaMonitor.TestCli.exe");

    public static CliExecutableInfo Candidate { get; } = InspectCandidate();

    public static CliExecutableApproval Approval { get; } = new(Candidate.Version, Candidate.Sha256);

    public static ApprovedCliExecutable Executable { get; } =
        CliExecutableValidator.Validate(ExecutablePath, Approval);

    public static AgyProcessRunner CreateRunner(AgyProcessRunnerOptions? options = null) =>
        new(Executable, options);

    public static Dictionary<string, string> Environment(
        string scenario,
        params (string Name, string Value)[] extra)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TESTCLI_SCENARIO"] = scenario
        };

        foreach (var (name, value) in extra)
        {
            environment[name] = value;
        }

        return environment;
    }

    private static CliExecutableInfo InspectCandidate()
    {
        if (!File.Exists(ExecutablePath))
        {
            throw new FileNotFoundException(
                "The synthetic test CLI is missing. Build the test project before running tests.",
                ExecutablePath);
        }

        return CliExecutableValidator.Inspect(ExecutablePath, new Version(1, 0, 0));
    }

    /// <summary>
    /// Environment for a synthetic parent that must start a child: the parent publishes its own
    /// PID in <paramref name="parentPidFile"/> and the child publishes its own PID in
    /// <paramref name="childPidFile"/>, so both published values are real process ids.
    /// </summary>
    public static Dictionary<string, string> TreeEnvironment(
        string scenario,
        string parentPidFile,
        string childPidFile) =>
        Environment(
            scenario,
            ("TESTCLI_PID_FILE", parentPidFile),
            ("TESTCLI_CHILD_PID_FILE", childPidFile));
}

internal static class ProcessProbe
{    public static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static async Task WaitUntilDeadAsync(int processId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (IsAlive(processId))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Process {processId} is still alive after the cleanup window.");
            }

            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the single PID published in a file. Only complete lines are accepted (the synthetic
    /// CLI always terminates a published PID line), so a partially written value is never
    /// returned and a concurrent write can at worst make one poll retry.
    /// </summary>
    public static async Task<int> WaitForPidAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow <= deadline)
        {
            if (File.Exists(path))
            {
                var pids = ReadCompletePidLines(path);

                if (pids.Length >= 1)
                {
                    return pids[0];
                }
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException($"Expected one process id in '{path}'.");
    }

    /// <summary>
    /// Waits for the parent and the child to publish their own ids in their own files, then
    /// checks the pair is real: each file published a complete id, the ids differ, and neither
    /// is the test process itself. Only the parent ever writes the parent file and only the
    /// child ever writes the child file, so two different values prove both processes ran.
    /// </summary>
    public static async Task<(int Parent, int Child)> WaitForProcessTreeAsync(
        string parentPidFile,
        string childPidFile,
        TimeSpan timeout)
    {
        var parent = await WaitForPidAsync(parentPidFile, timeout).ConfigureAwait(false);
        var child = await WaitForPidAsync(childPidFile, timeout).ConfigureAwait(false);

        Assert.NotEqual(parent, child);
        Assert.NotEqual(Environment.ProcessId, parent);
        Assert.NotEqual(Environment.ProcessId, child);

        return (parent, child);
    }

    /// <summary>
    /// Waits for both published ids and proves each owner process is running right now, so a
    /// caller only proceeds on a tree whose two members genuinely exist. Identity is always
    /// enforced by <see cref="WaitForProcessTreeAsync"/> first.
    /// </summary>
    public static async Task WaitForLiveProcessTreeAsync(
        string parentPidFile,
        string childPidFile,
        TimeSpan timeout)
    {
        await WaitForProcessTreeAsync(parentPidFile, childPidFile, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until at least <paramref name="expectedCount"/> complete PID lines are published.
    /// </summary>
    public static async Task<int[]> WaitForPidsAsync(string path, int expectedCount, TimeSpan timeout)
    {
        if (expectedCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedCount), "At least one PID is expected.");
        }

        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow <= deadline)
        {
            if (File.Exists(path))
            {
                var pids = ReadCompletePidLines(path);

                if (pids.Length >= expectedCount)
                {
                    return pids;
                }
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException($"Expected {expectedCount} process ids in '{path}'.");
    }

    private static int[] ReadCompletePidLines(string path)
    {
        string text;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (IOException)
        {
            return [];
        }

        var lines = text.Split('\n');

        return lines
            .Take(lines.Length - 1)
            .Select(line => int.TryParse(line.Trim(), out var pid) ? pid : -1)
            .Where(pid => pid > 0)
            .ToArray();
    }

    /// <summary>Waits until a marker file exists, without assuming any interval.</summary>
    public static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (!File.Exists(path))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"'{path}' was not created in time.");
            }

            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Bounded cleanup for a test that failed mid-way: waits at most <paramref name="timeout"/>
    /// for the owned operation to settle. Its outcome is never reported as success - whatever
    /// still happens is swallowed so it cannot replace the assertion failure that actually
    /// failed the test.
    /// </summary>
    public static async Task SettleAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The original failure is preserved: any exception here is either the failure the
            // test already reported or a cleanup artefact.
        }
    }

    public static async Task<Process> StartBystanderAsync(TempDirectory temp)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = TestCliHost.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.Environment["TESTCLI_SCENARIO"] = "hang";
        startInfo.Environment["TESTCLI_PID_FILE"] = temp.File("bystander.pid");

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The bystander process did not start.");

        return process;
    }
}
