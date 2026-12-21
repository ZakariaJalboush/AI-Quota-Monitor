namespace AiQuotaMonitor.Tests.Support;

internal sealed class MutableTimeProvider : TimeProvider
{
    private long _utcTicks;

    public MutableTimeProvider(DateTimeOffset start)
    {
        _utcTicks = start.UtcTicks;
    }

    public override DateTimeOffset GetUtcNow() =>
        new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan delta) =>
        Interlocked.Add(ref _utcTicks, delta.Ticks);

    public void Set(DateTimeOffset value) =>
        Interlocked.Exchange(ref _utcTicks, value.UtcTicks);
}
