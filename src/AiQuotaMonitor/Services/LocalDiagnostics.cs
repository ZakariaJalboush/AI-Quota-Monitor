namespace AiQuotaMonitor.Services;

internal enum Operation { Startup, StartupRegistration, LowIntegrity, SettingsFolder, SettingsCommit, SettingsVerify, TrayAdd, TrayVersion, TrayLocate, Tray, ShellRestart, Activation, SettingsRead, SettingsWrite, AccountsOpen, DemoOpen, Reload, AccountWork, Drain, Cleanup }
internal enum Failure { None, Denied, InvalidData, Storage, Timeout, Cancelled, Unexpected }
internal readonly record struct Diagnostic(DateTimeOffset Utc, Operation Operation, Failure Outcome, int Code);

internal sealed class LocalDiagnostics
{
    private readonly Queue<Diagnostic> _events = new(100);

    public void Record(Operation operation, Exception? error = null, int code = 0)
    {
        try
        {
            var outcome = error switch
            {
                null => Failure.None,
                UnauthorizedAccessException => Failure.Denied,
                System.IO.InvalidDataException => Failure.InvalidData,
                System.IO.IOException => Failure.Storage,
                TimeoutException => Failure.Timeout,
                OperationCanceledException => Failure.Cancelled,
                _ => Failure.Unexpected
            };
            lock (_events)
            {
                if (_events.Count == 100) _events.Dequeue();
                _events.Enqueue(new(DateTimeOffset.UtcNow, operation, outcome, code != 0 ? code : error?.HResult ?? 0));
            }
        }
        catch (Exception) { /* Diagnostics must never interrupt recovery. */ }
    }

    public Diagnostic[] Snapshot()
    {
        lock (_events) return _events.ToArray();
    }
}
