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
        // Since Sleep truncates the interval value at milliseconds, we need to round up
        // to make sure the elapse time is greater than the remaing interval.
        // The backoff may have ended meanwhile: a negative value would throw or, if -1, sleep forever.
        var interval = (closeTimestamp - DateTime.Now).TotalMilliseconds;
        Thread.Sleep((int)Math.Max(0, Math.Round(interval, MidpointRounding.AwayFromZero)));
    }
}
