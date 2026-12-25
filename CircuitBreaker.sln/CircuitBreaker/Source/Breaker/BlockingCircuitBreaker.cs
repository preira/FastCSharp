namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The BlockingCircuitBreaker blocks the execution for the duration of the backoff,
/// before throwing a OpenCircuitException.
/// </summary>
internal class BlockingCircuitBreaker : AbstractBreaker
{
    public const string TypeName = "BlockingCircuitBreaker";
    public BlockingCircuitBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }

    protected override void OnRejected()
    {
        Delay(RemainingBackoff).Wait();
    }
}
