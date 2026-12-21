using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests;

public class LocalDiagnosticsTests
{
    [Fact]
    public void BoundedAndSanitizedEvenOnStartupFailure()
    {
        var log = new LocalDiagnostics();
        log.Record(Operation.Startup);
        for (int i = 0; i < 100; i++)
            log.Record(Operation.DemoOpen, new UnauthorizedAccessException("private@example.invalid"));
        var events = log.Snapshot();
        Assert.Equal(100, events.Length);
        Assert.All(events, item =>
        {
            Assert.Equal(Operation.DemoOpen, item.Operation);
            Assert.Equal(Failure.Denied, item.Outcome);
            Assert.DoesNotContain("private", item.ToString());
        });
    }

    [Fact]
    public void InitializationFailureIsNotAssumedToBeCorruption()
    {
        var log = new LocalDiagnostics();
        log.Record(Operation.DemoOpen, new IOException());
        log.Record(Operation.SettingsRead, new InvalidDataException());
        Assert.Equal(Failure.Storage, log.Snapshot()[0].Outcome);
        Assert.Equal(Failure.InvalidData, log.Snapshot()[1].Outcome);
    }
}
