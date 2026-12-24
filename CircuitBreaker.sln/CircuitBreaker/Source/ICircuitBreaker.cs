using FastCSharp.Observability;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// Protects a resource by not executing callbacks while the circuit is open. 
/// Wrap every callback that uses the same resource with the same circuit breaker.
/// </summary>
/// <remarks>
/// Any exception thrown by a callback is registered as a failure and rethrown. 
/// While the circuit is open, the wrapped functions throw an <see cref="OpenCircuitException"/>.
/// </remarks>
public interface ICircuitBreaker : IHealthReporter
{
    bool IsOpen { get; }

    Func<bool> Wrap(Action callback);
    Func<TResult> Wrap<TResult>(Func<TResult> callback);
    Func<Task<TResult>> WrapAsync<TResult>(Func<Task<TResult>> callback);
    Func<TInput, Task<TResult>> WrapAsync<TResult, TInput>(Func<TInput, Task<TResult>> callback);
}

/// <summary>
/// A circuit breaker that notifies when the circuit opens, and when the backoff ends without waiting for the next call. 
/// Suits resources that can be paused, such as a subscriber.
/// </summary>
public interface IEventDrivenCircuitBreaker : ICircuitBreaker
{
    event Action<object> OnOpen;
    event Action<object> OnReset;

    /// <summary>
    /// Cancels the backoff and starts closing the circuit.
    /// </summary>
    /// <returns>False if the circuit was already closed.</returns>
    bool CancelBackoff();
}
