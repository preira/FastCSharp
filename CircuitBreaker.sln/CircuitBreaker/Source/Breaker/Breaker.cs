namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// Circuit breaker implementations need to extend from this class in order to profit from BreakerStrategy implementations.
/// </summary>
public abstract class Breaker
{
    /// <summary>Decides when to open and close the circuit.</summary>
    protected BreakerStrategy Strategy { get; private set; }
    /// <summary>Opens the circuit, or extends the backoff if it is already open.</summary>
    /// <param name="duration">How long to wait until the resource is tested.</param>
    /// <returns>False if it was already open.</returns>
    abstract public bool Open(TimeSpan duration);
    /// <summary>Closes the circuit: the calls are executed again.</summary>
    /// <returns>False if it was already closed.</returns>
    abstract public bool Close();
    /// <summary>Half closes the circuit: the next call tests the resource.</summary>
    /// <returns>False if it was already half closed.</returns>
    abstract public bool Closing();

    /// <summary>Associates the strategy with this circuit breaker.</summary>
    /// <param name="strategy">Decides when to open and close the circuit. Each circuit breaker must have its own.</param>
    protected Breaker(BreakerStrategy strategy)
    {
        Strategy = strategy;
        Strategy.Breaker = this;
    }
}

