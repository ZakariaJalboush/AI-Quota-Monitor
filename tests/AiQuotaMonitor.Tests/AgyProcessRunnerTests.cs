using System.Diagnostics;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class AgyProcessRunnerTests
{
    [Fact]
    public async Task ReadUsage_ReturnsExitCodeAndBothStreams()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();
        var environment = TestCliHost.Environment(
            "stderr",
            ("TESTCLI_PAYLOAD", UsageFixtures.FullResponse));

        var result = await runner.ReadUsageAsync(temp.Path, environment, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"status\": \"SUCCESS\"", result.StandardOutput);
        Assert.Equal("synthetic stderr line", result.StandardError);
        Assert.True(result.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task ReadUsage_PassesOnlyTheFixedApprovedArguments()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();

        var result = await runner.ReadUsageAsync(
            temp.Path,
            TestCliHost.Environment("args"),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("usage|--json", result.StandardOutput);
    }

    [Fact]
    public async Task ReadUsage_ReturnsNonZeroExitWithoutThrowing()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();

        var result = await runner.ReadUsageAsync(
            temp.Path,
            TestCliHost.Environment("exit", ("TESTCLI_EXIT_CODE", "7")),
            CancellationToken.None);

        Assert.Equal(7, result.ExitCode);
    }

    [Fact]
    public async Task ReadUsage_DoesNotInheritParentEnvironment()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();

        var withoutPath = await runner.ReadUsageAsync(
            temp.Path,
            TestCliHost.Environment("env", ("TESTCLI_ENV_NAME", "PATH")),
            CancellationToken.None);

        Assert.Equal("<unset>", withoutPath.StandardOutput);

        var withExplicitValue = await runner.ReadUsageAsync(
            temp.Path,
            TestCliHost.Environment(
                "env",
                ("TESTCLI_ENV_NAME", "TESTCLI_ONLY"),
                ("TESTCLI_ONLY", "expected-value")),
            CancellationToken.None);

        Assert.Equal("expected-value", withExplicitValue.StandardOutput);
    }

    [Fact]
    public async Task ReadUsage_UsesTheProvidedWorkingDirectory()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();

        var result = await runner.ReadUsageAsync(
            temp.Path,
            TestCliHost.Environment("cwd"),
            CancellationToken.None);

        Assert.Equal(temp.Path, result.StandardOutput, ignoreCase: true);
    }

    [Fact]
    public async Task ReadUsage_DrainsBothStreamsConcurrently()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            Timeout = TimeSpan.FromSeconds(10)
        });

        var result = await runner.ReadUsageAsync(
            temp.Path,
            TestCliHost.Environment("both-streams"),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(20 * 2048, result.StandardOutput.Length);
        Assert.Equal(20 * 2048, result.StandardError.Length);
    }

    [Fact]
    public async Task ReadUsage_StdoutOverflow_ThrowsAndTerminates()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxStdoutBytes = 1024,
            MaxStderrBytes = 64 * 1024
        });

        await Assert.ThrowsAsync<AgyOutputLimitExceededException>(() =>
            runner.ReadUsageAsync(
                temp.Path,
                TestCliHost.Environment("flood", ("TESTCLI_FLOOD_BYTES", "100000")),
                CancellationToken.None));
    }

    [Fact]
    public async Task ReadUsage_StderrOverflow_Throws()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxStdoutBytes = 1024 * 1024,
            MaxStderrBytes = 512
        });

        await Assert.ThrowsAsync<AgyOutputLimitExceededException>(() =>
            runner.ReadUsageAsync(
                temp.Path,
                TestCliHost.Environment(
                    "flood",
                    ("TESTCLI_FLOOD_BYTES", "10000"),
                    ("TESTCLI_FLOOD_STREAM", "stderr")),
                CancellationToken.None));
    }

    [Fact]
    public async Task ReadUsage_Overflow_KillsOwnedTree()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("overflow-tree.pid");
        var childPidFile = temp.File("overflow-tree.child.pid");
        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxStdoutBytes = 1024,
            MaxStderrBytes = 1024,
            KillGracePeriod = TimeSpan.FromSeconds(3)
        });

        var environment = TestCliHost.TreeEnvironment("flood-tree", pidFile, childPidFile);
        environment["TESTCLI_FLOOD_BYTES"] = "100000";

        using var cts = new CancellationTokenSource();
        var task = runner.ReadUsageAsync(temp.Path, environment, cts.Token);

        try
        {
            // The synthetic parent starts no flood before its child has published its own PID,
            // so both publications existing means the whole tree had started.
            var (parentPid, childPid) = await ProcessProbe.WaitForProcessTreeAsync(
                pidFile,
                childPidFile,
                TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<AgyOutputLimitExceededException>(() => task);

            foreach (var pid in new[] { parentPid, childPid })
            {
                await ProcessProbe.WaitUntilDeadAsync(pid, TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            // The owned operation is canceled through its own token; the Job Object it created is
            // the only process termination mechanism this test relies on.
            cts.Cancel();
            await ProcessProbe.SettleAsync(task, TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// The synthetic parent leaves its running child behind while the read is still in progress.
    /// The test observes the exact child, releases only the parent to exit successfully, and then
    /// asserts that the runner terminated that child before returning. Nothing here depends on a
    /// delay: every step waits on a published marker or on process liveness.
    /// </summary>
    [Fact]
    public async Task ReadUsage_Success_KillsLingeringDescendants()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("orphan.pid");
        var childPidFile = temp.File("orphan.child.pid");
        var releaseFile = temp.File("orphan.release");

        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            Timeout = TimeSpan.FromSeconds(10),
            KillGracePeriod = TimeSpan.FromSeconds(3)
        });

        var environment = TestCliHost.TreeEnvironment("orphan", pidFile, childPidFile);
        environment["TESTCLI_PARENT_RELEASE_FILE"] = releaseFile;

        using var cts = new CancellationTokenSource();
        var task = runner.ReadUsageAsync(temp.Path, environment, cts.Token);

        try
        {
            var (parentPid, childPid) = await ProcessProbe.WaitForProcessTreeAsync(
                pidFile,
                childPidFile,
                TimeSpan.FromSeconds(5));

            // Observed while the runner is still executing and before the parent is released.
            Assert.False(task.IsCompleted, "The read must still be running while the tree is alive.");
            Assert.False(File.Exists(releaseFile), "The harness must not release the parent early.");
            Assert.True(ProcessProbe.IsAlive(parentPid), $"Parent {parentPid} must still be running.");
            Assert.True(ProcessProbe.IsAlive(childPid), $"Lingering child {childPid} must be alive.");

            // Release the parent only: the child never observes this marker, so it keeps running
            // and only the container can end it.
            File.WriteAllText(releaseFile, "1");

            var result = await task;

            Assert.Equal(0, result.ExitCode);

            // The lingering descendant must already be terminated by the time the result exists.
            Assert.False(ProcessProbe.IsAlive(parentPid), $"Parent {parentPid} must have exited.");
            Assert.False(ProcessProbe.IsAlive(childPid), $"Lingering child {childPid} must be terminated.");

            await ProcessProbe.WaitUntilDeadAsync(childPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            // Cleanup never replaces the original failure: it is bounded and swallows its own
            // exceptions, so an earlier assertion remains the reported cause.
            File.WriteAllText(releaseFile, "0");
            cts.Cancel();
            await ProcessProbe.SettleAsync(task, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ReadUsage_Timeout_KillsOwnedTree()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("tree.pid");
        var childPidFile = temp.File("tree.child.pid");
        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            Timeout = TimeSpan.FromSeconds(2),
            KillGracePeriod = TimeSpan.FromSeconds(3)
        });

        var environment = TestCliHost.TreeEnvironment("tree", pidFile, childPidFile);

        using var cts = new CancellationTokenSource();
        var task = runner.ReadUsageAsync(temp.Path, environment, cts.Token);

        try
        {
            var (parentPid, childPid) = await ProcessProbe.WaitForProcessTreeAsync(
                pidFile,
                childPidFile,
                TimeSpan.FromSeconds(5));

            var exception = await Assert.ThrowsAsync<AgyProcessTimeoutException>(() => task);

            Assert.Equal(TimeSpan.FromSeconds(2), exception.Timeout);

            foreach (var pid in new[] { parentPid, childPid })
            {
                await ProcessProbe.WaitUntilDeadAsync(pid, TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            cts.Cancel();
            await ProcessProbe.SettleAsync(task, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ReadUsage_Timeout_DoesNotTouchUnrelatedProcesses()
    {
        using var temp = new TempDirectory();
        using var bystander = await ProcessProbe.StartBystanderAsync(temp);
        var neighborPidFile = temp.File("neighbor.pid");
        var neighborChildPidFile = temp.File("neighbor.child.pid");

        try
        {
            var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
            {
                Timeout = TimeSpan.FromSeconds(1),
                KillGracePeriod = TimeSpan.FromSeconds(3)
            });

            var environment = TestCliHost.TreeEnvironment(
                "tree",
                neighborPidFile,
                neighborChildPidFile);

            using var cts = new CancellationTokenSource();
            var task = runner.ReadUsageAsync(temp.Path, environment, cts.Token);

            try
            {
                var (neighborPid, neighborChildPid) = await ProcessProbe.WaitForProcessTreeAsync(
                    neighborPidFile,
                    neighborChildPidFile,
                    TimeSpan.FromSeconds(5));

                await Assert.ThrowsAsync<AgyProcessTimeoutException>(() => task);

                foreach (var pid in new[] { neighborPid, neighborChildPid })
                {
                    await ProcessProbe.WaitUntilDeadAsync(pid, TimeSpan.FromSeconds(5));
                }

                Assert.True(
                    ProcessProbe.IsAlive(bystander.Id),
                    "The unrelated process must not be terminated.");
            }
            finally
            {
                cts.Cancel();
                await ProcessProbe.SettleAsync(task, TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            // The directly owned bystander is the one process this test terminates itself.
            if (!bystander.HasExited)
            {
                bystander.Kill(entireProcessTree: true);
            }

            await bystander.WaitForExitAsync();
        }
    }

    /// <summary>
    /// Regression: a container abort (here cancellation) must kill the whole owned tree. Both
    /// real PIDs are published and verified alive before cancellation is issued, and nothing is
    /// released beforehand: the synthetic tree never observes a release marker at all, so the
    /// container is the only thing that can end it.
    /// </summary>
    [Fact]
    public async Task ReadUsage_Cancellation_KillsProcessTree()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("cancel.pid");
        var childPidFile = temp.File("cancel.child.pid");

        var runner = TestCliHost.CreateRunner(new AgyProcessRunnerOptions
        {
            KillGracePeriod = TimeSpan.FromSeconds(3)
        });

        using var cts = new CancellationTokenSource();
        var environment = TestCliHost.TreeEnvironment("tree", pidFile, childPidFile);
        var task = runner.ReadUsageAsync(temp.Path, environment, cts.Token);

        try
        {
            var (parentPid, childPid) = await ProcessProbe.WaitForProcessTreeAsync(
                pidFile,
                childPidFile,
                TimeSpan.FromSeconds(5));

            // Both processes are proven alive before cancellation; neither can exit naturally.
            Assert.False(task.IsCompleted, "The read must still be running before cancellation.");
            Assert.True(ProcessProbe.IsAlive(parentPid), $"Parent {parentPid} must be running.");
            Assert.True(ProcessProbe.IsAlive(childPid), $"Child {childPid} must be running.");

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

            foreach (var pid in new[] { parentPid, childPid })
            {
                await ProcessProbe.WaitUntilDeadAsync(pid, TimeSpan.FromSeconds(5));
                Assert.False(ProcessProbe.IsAlive(pid));
            }
        }
        finally
        {
            // Bounded, exception-swallowing cleanup keeps the original failure as the cause; the
            // cancellation source is the only release mechanism and it is idempotent.
            cts.Cancel();
            await ProcessProbe.SettleAsync(task, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ReadUsage_RejectsInvalidEnvironmentNames()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.ReadUsageAsync(
                temp.Path,
                new Dictionary<string, string> { ["BAD=NAME"] = "x" },
                CancellationToken.None));
    }

    [Fact]
    public async Task ReadUsage_RejectsCaseOnlyDuplicateEnvironmentNames()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Path"] = "a",
            ["PATH"] = "b"
        };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.ReadUsageAsync(temp.Path, environment, CancellationToken.None));
    }

    [Fact]
    public async Task ReadUsage_RejectsMissingWorkingDirectory()
    {
        using var temp = new TempDirectory();
        var runner = TestCliHost.CreateRunner();
        var missing = Path.Combine(temp.Path, "does-not-exist");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.ReadUsageAsync(
                missing,
                TestCliHost.Environment("success"),
                CancellationToken.None));
    }

    [Fact]
    public async Task ReadUsage_RevalidatesTheExecutableBeforeEveryRun()
    {
        using var temp = new TempDirectory();
        var cliDirectory = Path.Combine(temp.Path, "cli");
        CopyDirectory(Path.GetDirectoryName(TestCliHost.ExecutablePath)!, cliDirectory);

        var executablePath = Path.Combine(cliDirectory, "AiQuotaMonitor.TestCli.exe");
        var candidate = CliExecutableValidator.Inspect(executablePath, new Version(1, 0, 0));
        var approved = CliExecutableValidator.Validate(
            executablePath,
            new CliExecutableApproval(candidate.Version, candidate.Sha256));
        var runner = new AgyProcessRunner(approved);

        var workingDirectory = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(workingDirectory);

        var first = await runner.ReadUsageAsync(
            workingDirectory,
            TestCliHost.Environment("success"),
            CancellationToken.None);

        Assert.Equal(0, first.ExitCode);

        File.AppendAllText(executablePath, "changed-after-approval");

        var pidFile = Path.Combine(workingDirectory, "must-not-start.pid");

        await Assert.ThrowsAsync<CliExecutableValidationException>(() =>
            runner.ReadUsageAsync(
                workingDirectory,
                TestCliHost.Environment("hang", ("TESTCLI_PID_FILE", pidFile)),
                CancellationToken.None));

        Assert.False(File.Exists(pidFile), "A changed binary must not be executed.");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
