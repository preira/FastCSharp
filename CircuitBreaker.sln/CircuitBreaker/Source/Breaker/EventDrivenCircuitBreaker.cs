using Microsoft.Extensions.Logging;

namespace FastCSharp.Circuit.Breaker;

// create a circuit breaker that is Event driven, based on the AbstractBreaker class. 
// It should be able to be used as a decorator for any method that returns a value or void.
public class EventDrivenCircuitBreaker : AbstractBreaker, IEventDrivenCircuitBreaker
{
    public const string TypeName = "EventDrivenCircuitBreaker";
    private volatile CancellationTokenSource? currentBackoff;

    private event Func<object, Task>? OnResetListenners;
    /// <inheritdoc/>
    public event Func<object, Task> OnReset
    {
        add { OnResetListenners += value; }
        remove { OnResetListenners -= value; }
    }

    private event Func<object, Task>? OnOpenListenners;
    /// <inheritdoc/>
    public event Func<object, Task> OnOpen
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

        // Doesn't wait for the listeners, which may take longer than the backoff.
        var cancellation = new CancellationTokenSource();
        currentBackoff = cancellation;
        _ = HalfCloseAfterBackoffAsync(cancellation.Token);
        return true;
    }

    protected override Task OnOpenedAsync()
    {
        CallAll(OnOpenListenners, nameof(OnOpen));
        return Task.CompletedTask;
    }

    protected override Task OnHalfClosedAsync()
    {
        CallAll(OnResetListenners, nameof(OnReset));
        return Task.CompletedTask;
    }

    // By order, but without waiting for them to end: resetting a subscriber may take as long as its queue is missing, 
    // and meanwhile the other listeners must be called, and all of them must know if the circuit opens again.
    private void CallAll(Func<object, Task>? listeners, string name)
    {
        foreach (var listener in listeners?.GetInvocationList().Cast<Func<object, Task>>() ?? [])
        {
            _ = CallAsync(listener, name);
        }
    }

    private async Task CallAsync(Func<object, Task> listener, string name)
    {
        try
        {
            await listener(this).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.LogError(e, "A listener of {Event} failed.", name);
        }
    }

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
