using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class JobObjectTests
{
    [Fact]
    public async Task Start_AssignsAtCreation_AndKillOnCloseTerminatesTree()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("job-tree.pid");
        var childPidFile = temp.File("job-tree.child.pid");
        using var job = Win32JobObject.TryCreateKillOnClose();
        Assert.NotNull(job);

        // The parent and the child each publish their own id in their own file: one file per
        // process, no placeholders.
        using var owned = Win32ProcessLauncher.Start(
            TestCliHost.ExecutablePath,
            AgyProcessRunner.UsageArguments,
            temp.Path,
            TestCliHost.TreeEnvironment("tree", pidFile, childPidFile),
            job!);

        var (parentPid, childPid) = await ProcessProbe.WaitForProcessTreeAsync(
            pidFile,
            childPidFile,
            TimeSpan.FromSeconds(5));

        // Both real processes exist and are alive before the container is closed, so the
        // terminations verified below belong to processes that were genuinely running.
        Assert.True(ProcessProbe.IsAlive(parentPid), $"Parent {parentPid} must be running.");
        Assert.True(ProcessProbe.IsAlive(childPid), $"Child {childPid} must be running.");

        // Closing the owned Job Object is the only termination mechanism: no recorded PID is ever
        // used to kill anything, because Windows can reuse process identifiers.
        job!.Dispose();

        foreach (var pid in new[] { parentPid, childPid })
        {
            await ProcessProbe.WaitUntilDeadAsync(pid, TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void Start_WhenContainmentIsUnavailable_FailsClosedWithoutStarting()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("not-started.pid");
        var job = Win32JobObject.TryCreateKillOnClose();
        Assert.NotNull(job);

        job!.Dispose();

        Assert.Throws<AgyProcessContainmentException>(() =>
            Win32ProcessLauncher.Start(
                TestCliHost.ExecutablePath,
                AgyProcessRunner.UsageArguments,
                temp.Path,
                TestCliHost.Environment("hang", ("TESTCLI_PID_FILE", pidFile)),
                job));

        Assert.False(
            File.Exists(pidFile),
            "The CLI must not run when reliable containment cannot be established.");
    }

    [Fact]
    public void TryCreateKillOnClose_ReturnsHandleOnWindows()
    {
        using var job = Win32JobObject.TryCreateKillOnClose();

        Assert.NotNull(job);
        Assert.False(job!.IsInvalid);
    }
}
