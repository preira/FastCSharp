namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The circuit breaker creates an open circuit by not executing the callback
/// and throws a OpenCircuitException if the circuit is open.
/// </summary>
public class CircuitBreaker : AbstractBreaker
{
    public const string TypeName = "CircuitBreaker";
    protected internal CircuitBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }
}
