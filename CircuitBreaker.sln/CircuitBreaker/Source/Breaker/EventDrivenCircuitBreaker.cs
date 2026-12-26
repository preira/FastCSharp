namespace FastCSharp.Circuit.Breaker;

// create a circuit breaker that is Event driven, based on the AbstractBreaker class. 
// It should be able to be used as a decorator for any method that returns a value or void.
public class EventDrivenCircuitBreaker : AbstractBreaker, IEventDrivenCircuitBreaker
{
    public const string TypeName = "EventDrivenCircuitBreaker";
    private volatile CancellationTokenSource? currentBackoff;

    private event Action<object>? OnResetListenners;
    public event Action<object> OnReset
    {
        add { OnResetListenners += value; }
        remove { OnResetListenners -= value; }
    }

    private event Action<object>? OnOpenListenners;
    public event Action<object> OnOpen
    {
        add { OnOpenListenners += value; }
        remove { OnOpenListenners -= value; }
    }

    protected internal EventDrivenCircuitBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }

    public override bool Open(TimeSpan duration)
    {
        if (!base.Open(duration)) return false;

        var cancellation = new CancellationTokenSource();
        currentBackoff = cancellation;
        OnOpenListenners?.Invoke(this);
        _ = HalfCloseAfterBackoffAsync(cancellation.Token);
        return true;
    }

    protected override void OnHalfClosed() => OnResetListenners?.Invoke(this);

    /// <inheritdoc/>
    public bool CancelBackoff()
    {
        if (Status == CircuitStatus.CLOSED) return false;
        // The listeners may open the circuit again, starting another backoff that must not be cancelled.
        var cancelled = currentBackoff;
        EndBackoff();
        HalfCloseIfBackoffIsOver();
        cancelled?.Cancel();
        return true;
    }

    private async Task HalfCloseAfterBackoffAsync(CancellationToken cancellation)
    {
        try
        {
            // The backoff may be extended meanwhile.
            for (var remaining = RemainingBackoff; remaining > TimeSpan.Zero; remaining = RemainingBackoff)
            {
                await Delay(remaining, cancellation);
            }
        }
        catch (OperationCanceledException)
        {
            // backoff was cancelled
        }
        // It isn't over if the circuit opened again meanwhile.
        HalfCloseIfBackoffIsOver();
    }

    /// <summary>
    /// While a half closed circuit is being tested, the other calls wait for the result instead of failing. 
    /// When resuming a subscriber, failing would keep returning its messages to the queue.
    /// </summary>
    private protected override async ValueTask<Call?> EnterAsync()
    {
        Call? call;
        while ((call = Enter()) == null && await WaitForProbeAsync()) { /* try again */ }
        return call;
    }
}
