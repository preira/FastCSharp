namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// BreakerStrategy implements the strategy for a given circuit breaker: it decides when to open and close it.
/// Each circuit breaker has its own instance, whose methods are called by one thread at a time and with the circuit locked.
/// </summary>
public abstract class BreakerStrategy
{
    /// <summary>
    /// The circuit breaker that uses this strategy. Only available after both were created.
    /// </summary>
    protected internal Breaker? Breaker { get; internal set; }
    /// <summary>A call threw a <see cref="CircuitException"/>.</summary>
    abstract public void RegisterFailure();
    /// <summary>A call threw any other exception. Cancelled calls are ignored, unless they timed out.</summary>
    abstract public void RegisterUncontrolledFailure();
    /// <summary>A call succeeded. It must close the circuit, which may be half closed.</summary>
    abstract public void RegisterSucess();
}

