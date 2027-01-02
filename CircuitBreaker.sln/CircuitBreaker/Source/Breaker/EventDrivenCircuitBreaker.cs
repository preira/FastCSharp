using Microsoft.Extensions.Logging;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// A circuit breaker with events. The end of the backoff is noticed at once, and not only in the next call.
/// </summary>
/// <remarks>
/// While the resource is being tested, the other calls of WrapAsync wait for the result instead of failing.
/// </remarks>
public class EventDrivenCircuitBreaker : AbstractBreaker, IEventDrivenCircuitBreaker
{
    /// <summary>The Type to use in the configuration.</summary>
    public const string TypeName = "EventDrivenCircuitBreaker";
    private volatile CancellationTokenSource? currentBackoff;

    private readonly Listeners<object> resetListeners = new();
    /// <inheritdoc/>
    public event Func<object, Task> OnReset
    {
        add { resetListeners.Add(value); }
        remove { resetListeners.Remove(value); }
    }

    private readonly Listeners<CircuitOpened> openListeners = new();
    /// <inheritdoc/>
    public event Func<CircuitOpened, Task> OnOpen
    {
        add { openListeners.Add(value); }
        remove { openListeners.Remove(value); }
    }

    private readonly Listeners<CircuitClosed> closeListeners = new();
    /// <inheritdoc/>
    public event Func<CircuitClosed, Task> OnClose
    {
        add { closeListeners.Add(value); }
        remove { closeListeners.Remove(value); }
    }

    /// <summary>
    /// A listener may accept a less specific argument, such as a Func&lt;object, Task&gt;. 
    /// Combining it with the others in a delegate would throw an exception, because their types are different.
    /// </summary>
    private sealed class Listeners<T>
    {
        private readonly Lock listLock = new();
        private readonly List<Func<T, Task>> list = new();

        public void Add(Func<T, Task> listener)
        {
            lock (listLock) list.Add(listener);
        }

        public void Remove(Func<T, Task> listener)
        {
            // The last one, as in any event.
            lock (listLock)
            {
                var index = list.LastIndexOf(listener);
                if (index >= 0) list.RemoveAt(index);
            }
        }

        public List<Func<T, Task>> ToList()
        {
            lock (listLock) return list.SelectMany(l => l.GetInvocationList()).Cast<Func<T, Task>>().ToList();
        }
    }

    /// <summary>Creates a closed circuit.</summary>
    /// <param name="strategy">Decides when to open and close the circuit. Each circuit breaker must have its own.</param>
    protected internal EventDrivenCircuitBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }

    /// <inheritdoc/>
    public override bool Open(TimeSpan duration)
    {
        var hasChanged = base.Open(duration);

        // Even if it was already open. The previous wait may be ending right now, or be longer than this one.
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref currentBackoff, cancellation);
        // Doesn't wait for the listeners, which may take longer than the backoff.
        _ = HalfCloseAfterBackoffAsync(cancellation.Token);
        previous?.Cancel();
        return hasChanged;
    }

    /// <inheritdoc/>
    protected override Task OnOpenedAsync(CircuitOpened opened)
    {
        CallAll(openListeners, opened, nameof(OnOpen));
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    protected override Task OnHalfClosedAsync()
    {
        CallAll<object>(resetListeners, this, nameof(OnReset));
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    protected override Task OnClosedAsync(CircuitClosed closed)
    {
        CallAll(closeListeners, closed, nameof(OnClose));
        return Task.CompletedTask;
    }

    // By order, but without waiting for them to end: resetting a subscriber may take as long as its queue is missing, 
    // and meanwhile the other listeners must be called, and all of them must know if the circuit opens again.
    private void CallAll<T>(Listeners<T> listeners, T argument, string name)
    {
        foreach (var listener in listeners.ToList())
        {
            _ = CallAsync(listener, argument, name);
        }
    }

    private async Task CallAsync<T>(Func<T, Task> listener, T argument, string eventName)
    {
        try
        {
            await listener(argument).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.LogError(e, "A listener of {Event} of the circuit {CircuitBreaker} failed.", eventName, Name);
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
    private protected override ValueTask<Call?> EnterAsync() => EnterAfterProbeAsync();
}
