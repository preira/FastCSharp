namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The circuit breaker creates an open circuit by not executing the callback
/// and throws a OpenCircuitException if the circuit is open.
/// </summary>
public class CircuitBreaker : AbstractBreaker
{
    /// <summary>The Type to use in the configuration.</summary>
    public const string TypeName = "CircuitBreaker";
    /// <summary>Creates a closed circuit.</summary>
    /// <param name="strategy">Decides when to open and close the circuit. Each circuit breaker must have its own.</param>
    protected internal CircuitBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }
}
