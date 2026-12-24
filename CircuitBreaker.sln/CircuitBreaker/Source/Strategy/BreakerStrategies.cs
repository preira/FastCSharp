namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// BreakerStrategy implements the strategy for a given circuit breaker.
/// </summary>
internal abstract class BreakerStrategy
{
    internal Breaker? Breaker { set; get; }
    abstract public void RegisterFailure();
    abstract public void RegisterUncontrolledFailure();
    abstract public void RegisterSucess();
}

