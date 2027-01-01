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
/// A circuit breaker that notifies when the circuit opens, when the backoff ends without waiting for the next call, and when the circuit closes. 
/// Suits resources that can be paused, such as a subscriber.
/// </summary>
/// <remarks>
/// The listeners are called in the order of the changes, without waiting for the tasks they return: 
/// the ones of OnReset may be called before the ones of OnOpen end. 
/// One that fails is logged, and doesn't affect the others nor the circuit. 
/// </remarks>
public interface IEventDrivenCircuitBreaker : ICircuitBreaker
{
    /// <summary>
    /// The circuit opened, or opened again because a test after the backoff failed. The argument tells which.
    /// </summary>
    event Func<CircuitOpened, Task> OnOpen;
    /// <summary>The backoff is over and the resource may be tested, so it may still be down. The argument is the circuit breaker.</summary>
    event Func<object, Task> OnReset;
    /// <summary>
    /// The resource is back: a call succeeded after the backoff, and the circuit closed. 
    /// Don't wait for it to resume what makes the calls, since without calls nothing is tested. Use OnReset.
    /// </summary>
    event Func<CircuitClosed, Task> OnClose;

    /// <summary>
    /// Cancels the backoff and starts closing the circuit.
    /// </summary>
    /// <returns>False if the circuit was already closed.</returns>
    bool CancelBackoff();
}
