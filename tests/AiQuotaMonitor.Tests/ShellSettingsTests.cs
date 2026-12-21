using AiQuotaMonitor.Models;
using AiQuotaMonitor.Presentation;

namespace AiQuotaMonitor.Tests;

public class ShellSettingsTests
{
    [Fact]
    public async Task RapidChangesKeepLatestWhileEarlierSaveIsBlocked()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new List<Appearance>();
        var reports = new List<Exception?>();
        var writer = new AppearanceWriter(async value =>
        {
            saved.Add(value);
            await gate.Task;
        }, reports.Add);
        writer.Submit(new("en", true, true));
        writer.Submit(new("ar", true, true));
        writer.Submit(new("ar", false, false));
        Assert.Single(saved);
        Assert.False(writer.Drain.IsCompleted);
        gate.SetResult();
        await writer.Drain.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, saved.Count);
        Assert.Equal(new Appearance("ar", false, false), saved.Last());
        Assert.Null(Assert.Single(reports));
    }

    [Fact]
    public async Task FailureIsReportedAndNextSaveCanSucceedWithoutAnAccountSession()
    {
        var reports = new List<Exception?>();
        var writer = new AppearanceWriter(value => value.Pinned
            ? Task.FromException(new IOException()) : Task.CompletedTask, reports.Add);
        writer.Submit(new("ar", true, true));
        await writer.Drain;
        Assert.IsType<IOException>(Assert.Single(reports));
        writer.Submit(new("ar", false, true));
        await writer.Drain;
        Assert.Null(reports.Last());
    }

    [Fact]
    public void AppearanceMergePreservesIndependentSettings()
    {
        var old = new AppSettings { RefreshIntervalMinutes = 17, StartWithWindows = true };
        var updated = new Appearance("ar", true, false).Merge(old);
        Assert.Equal(17, updated.RefreshIntervalMinutes);
        Assert.True(updated.StartWithWindows);
        Assert.Equal(old.SchemaVersion, updated.SchemaVersion);
        Assert.Equal(new Appearance("ar", true, false), Appearance.From(updated));
    }
}
