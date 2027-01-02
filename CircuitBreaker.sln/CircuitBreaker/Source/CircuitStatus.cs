namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// Whether the calls are being executed.
/// </summary>
public enum CircuitStatus
{
    /// <summary>The resource is down: the calls aren't executed until the end of the backoff.</summary>
    OPEN,
    /// <summary>The calls are executed normally.</summary>
    CLOSED,
    /// <summary>The backoff is over: one call is executed to test the resource, which closes the circuit or opens it again.</summary>
    HALF_CLOSED,
}
