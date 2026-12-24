using FastCSharp.Exceptions;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// Circuit Breaker Configuration.
/// </summary>
public class CircuitBreakerConfig
{
    public const string SectionName = "CircuitBreaker";

    /// <summary>
    /// CircuitBreaker (default), BlockingCircuitBreaker or EventDrivenCircuitBreaker. 
    /// </summary>
    public string Type { get; set; } = CircuitBreaker.TypeName;

    /// <summary>
    /// Set to false to disable the circuit breaker: the circuit never opens. Strategy and Backoff may then be omitted.
    /// </summary>
    public bool Enabled { get; set; } = true;
    public BreakerStrategyConfig? Strategy { get; set; }
    public BackoffStrategyConfig? Backoff { get; set; }

    internal ICircuitBreaker NewCircuitBreaker()
    {
        BreakerStrategy strategy = !Enabled 
            ? new NeverOpenBreakerStrategy() 
            : Required(Strategy, nameof(Strategy)).NewStrategy(Required(Backoff, nameof(Backoff)).NewBackoff());
        return Type switch
        {
            CircuitBreaker.TypeName => new CircuitBreaker(strategy),
            BlockingCircuitBreaker.TypeName => new BlockingCircuitBreaker(strategy),
            EventDrivenCircuitBreaker.TypeName => new EventDrivenCircuitBreaker(strategy),
            _ => throw new IncorrectInitializationException($"Circuit breaker type '{Type}' not found.")
        };
    }

    internal static T Required<T>(T? value, string name) => 
        value ?? throw new IncorrectInitializationException($"Circuit breaker configuration is missing the setting '{name}'.");
}

/// <summary>
/// When to open the circuit.
/// </summary>
public class BreakerStrategyConfig
{
    public const string FailureThreshold = "FailureThresholdStrategy";

    /// <summary>
    /// FailureThresholdStrategy (default).
    /// </summary>
    public string Type { get; set; } = FailureThreshold;

    /// <summary>
    /// The number of consecutive failures to tolerate: the circuit opens on the next one.
    /// </summary>
    public int? Threshold { get; set; }

    /// <summary>
    /// Whether to open the circuit on the first exception that isn't a <see cref="CircuitException"/>.
    /// </summary>
    public bool OpenImmediately { get; set; }

    internal BreakerStrategy NewStrategy(IBackoffStrategy backoff) => Type switch
    {
        FailureThreshold => new FailuresThresholdBreakerStrategy(
            (int)CircuitBreakerConfig.Required(Threshold, "Strategy:Threshold")!, backoff, OpenImmediately),
        _ => throw new IncorrectInitializationException($"Circuit breaker strategy type '{Type}' not found.")
    };
}

/// <summary>
/// For how long to keep the circuit open.
/// </summary>
public class BackoffStrategyConfig
{
    /// <summary>
    /// FixedBackoff, IncrementalBackoff, RandomBackoff or RandomIncrementalBackoff.
    /// </summary>
    public string? Type { get; set; }

    /// <summary>
    /// The duration of a FixedBackoff.
    /// </summary>
    public TimeSpan? Duration { get; set; }

    /// <summary>
    /// The initial duration of all the other types.
    /// </summary>
    public TimeSpan? MinBackoff { get; set; }

    /// <summary>
    /// What to add to MinBackoff. For the random types, it is the maximum to add each time.
    /// </summary>
    public TimeSpan? Increment { get; set; }

    /// <summary>
    /// How many times the incremental types may add the increment.
    /// </summary>
    public long MaxIncrements { get; set; } = 100;

    internal IBackoffStrategy NewBackoff() => Type switch
    {
        nameof(FixedBackoff) => new FixedBackoff(Required(Duration, nameof(Duration))),
        nameof(IncrementalBackoff) => new IncrementalBackoff(Min, Step, MaxIncrements),
        nameof(RandomBackoff) => new RandomBackoff(Min, Step),
        nameof(RandomIncrementalBackoff) => new RandomIncrementalBackoff(Min, Step, MaxIncrements),
        _ => throw new IncorrectInitializationException($"Circuit breaker backoff type '{Type}' not found.")
    };

    private TimeSpan Min => Required(MinBackoff, nameof(MinBackoff));
    private TimeSpan Step => Required(Increment, nameof(Increment));
    private static TimeSpan Required(TimeSpan? value, string name) => (TimeSpan)CircuitBreakerConfig.Required(value, $"Backoff:{name}")!;
}
