using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests.Support;

/// <summary>
/// Forwards removal coordination to an optional real scheduler and records the calls the
/// lifecycle service makes. Overrides let focused tests simulate a failing or stalled drain
/// without touching a real process or account.
/// </summary>
internal sealed class TestRefreshDrain : IAccountRefreshDrain
{
    private readonly object _sync = new();
    private readonly List<string> _events = new();
    private IAccountRefreshDrain? _inner;
    private int _reserveCount;
    private int _releaseCount;
    private int _drainCount;
    private bool _reserveResult = true;

    public IAccountRefreshDrain? Inner
    {
        get
        {
            lock (_sync)
            {
                return _inner;
            }
        }
        set
        {
            lock (_sync)
            {
                _inner = value;
            }
        }
    }

    public bool ReserveResult
    {
        get
        {
            lock (_sync)
            {
                return _reserveResult;
            }
        }
        set
        {
            lock (_sync)
            {
                _reserveResult = value;
            }
        }
    }

    public Func<Guid, CancellationToken, Task<bool>>? DrainOverride { get; set; }

    public int ReserveCount => Volatile.Read(ref _reserveCount);

    public int ReleaseCount => Volatile.Read(ref _releaseCount);

    public int DrainCount => Volatile.Read(ref _drainCount);

    public string[] GetEvents()
    {
        lock (_sync)
        {
            return _events.ToArray();
        }
    }

    public bool TryReserveRemoval(Guid accountId)
    {
        IAccountRefreshDrain? inner;
        bool allowed;

        lock (_sync)
        {
            _reserveCount++;
            _events.Add("reserve");
            allowed = _reserveResult;
            inner = _inner;
        }

        return allowed && (inner?.TryReserveRemoval(accountId) ?? true);
    }

    public void ReleaseRemovalReservation(Guid accountId)
    {
        IAccountRefreshDrain? inner;

        lock (_sync)
        {
            _releaseCount++;
            _events.Add("release");
            inner = _inner;
        }

        inner?.ReleaseRemovalReservation(accountId);
    }

    public Task<bool> DrainAsync(Guid accountId, CancellationToken cancellationToken)
    {
        Func<Guid, CancellationToken, Task<bool>>? drainOverride;
        IAccountRefreshDrain? inner;

        lock (_sync)
        {
            _drainCount++;
            _events.Add("drain");
            drainOverride = DrainOverride;
            inner = _inner;
        }

        if (drainOverride is not null)
        {
            return drainOverride(accountId, cancellationToken);
        }

        return inner?.DrainAsync(accountId, cancellationToken) ?? Task.FromResult(false);
    }
}
