namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// While the circuit is open, the calls wait for the end of the backoff before throwing an OpenCircuitException.
/// </summary>
/// <remarks>
/// Wrap blocks the thread. WrapAsync doesn't, and also waits while the resource is being tested, 
/// proceeding if the test succeeds.
/// </remarks>
public class BlockingCircuitBreaker : AbstractBreaker
{
    public const string TypeName = "BlockingCircuitBreaker";
    protected internal BlockingCircuitBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }

    protected override void OnRejected()
    {
        Delay(RemainingBackoff).Wait();
    }

    protected override Task OnRejectedAsync() => Delay(RemainingBackoff);

    /// <summary>
    /// Failing would make the callers try again and again until the end of the test, since there is no backoff to wait for.
    /// </summary>
    private protected override ValueTask<Call?> EnterAsync() => EnterAfterProbeAsync();
}
