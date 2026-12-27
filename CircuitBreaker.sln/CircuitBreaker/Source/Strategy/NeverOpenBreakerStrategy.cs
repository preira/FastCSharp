namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The strategy of a disabled circuit breaker.
/// </summary>
internal class NeverOpenBreakerStrategy : BreakerStrategy
{
    public override void RegisterFailure() { /* disabled */ }
    public override void RegisterUncontrolledFailure() { /* disabled */ }
    public override void RegisterSucess() { /* disabled */ }
}
