using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// Circuit Breaker Configuration.
/// </summary>
public class CircuitBreakerConfig
{
    public const string SectionName = "CircuitBreaker";

    /// <summary>
    /// CircuitBreaker (default), BlockingCircuitBreaker, EventDrivenCircuitBreaker, or the name given to AddCircuitBreakerType.
    /// </summary>
    public string Type { get; set; } = CircuitBreaker.TypeName;

    /// <summary>
    /// Set to false to disable the circuit breaker: the circuit never opens. Strategy and Backoff may then be omitted.
    /// </summary>
    public bool Enabled { get; set; } = true;
    public BreakerStrategyConfig? Strategy { get; set; }
    public BackoffStrategyConfig? Backoff { get; set; }

    internal ICircuitBreaker NewCircuitBreaker(IServiceProvider? services = null)
    {
        BreakerStrategy strategy = !Enabled 
            ? new NeverOpenBreakerStrategy() 
            : Required(Strategy, nameof(Strategy)).NewStrategy(Required(Backoff, nameof(Backoff)).NewBackoff(services), services);
        ICircuitBreaker breaker = Type switch
        {
            CircuitBreaker.TypeName => new CircuitBreaker(strategy),
            BlockingCircuitBreaker.TypeName => new BlockingCircuitBreaker(strategy),
            EventDrivenCircuitBreaker.TypeName => new EventDrivenCircuitBreaker(strategy),
            _ => Custom<Func<IServiceProvider, BreakerStrategy, ICircuitBreaker>>(services, Type, "type")(services!, strategy)
        };
        if (breaker is AbstractBreaker known && services?.GetService<ILoggerFactory>() is { } loggers) known.Logger = loggers.CreateLogger(breaker.GetType());
        return breaker;
    }

    /// <summary>
    /// The function that creates a type added by the application.
    /// </summary>
    internal static T Custom<T>(IServiceProvider? services, string? type, string kind) where T : class =>
        (type == null ? null : services?.GetKeyedService<T>(type)) 
        ?? throw new IncorrectInitializationException($"Circuit breaker {kind} '{type}' not found. If it is yours, add it to the services.");

    internal static T Required<T>(T? value, string name) => 
        value ?? throw new IncorrectInitializationException($"Circuit breaker configuration is missing the setting '{name}'.");

    internal static T NotNegative<T>(T? value, string name) where T : struct, IComparable<T>
    {
        var given = Required(value, name)!.Value;
        if (given.CompareTo(default) < 0) throw new IncorrectInitializationException($"Circuit breaker setting '{name}' can't be negative: {given}.");
        return given;
    }
}

/// <summary>
/// When to open the circuit.
/// </summary>
public class BreakerStrategyConfig
{
    public const string FailureThreshold = "FailureThresholdStrategy";

    /// <summary>
    /// FailureThresholdStrategy (default), or the name given to AddBreakerStrategy.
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

    /// <summary>
    /// The settings of a custom strategy.
    /// </summary>
    public IConfigurationSection? Options { get; set; }

    internal BreakerStrategy NewStrategy(IBackoffStrategy backoff, IServiceProvider? services = null) => Type switch
    {
        FailureThreshold => new FailuresThresholdBreakerStrategy(
            CircuitBreakerConfig.NotNegative(Threshold, "Strategy:Threshold"), backoff, OpenImmediately),
        _ => CircuitBreakerConfig.Custom<Func<IServiceProvider, BreakerStrategyConfig, IBackoffStrategy, BreakerStrategy>>(services, Type, "strategy type")(services!, this, backoff)
    };
}

/// <summary>
/// For how long to keep the circuit open.
/// </summary>
public class BackoffStrategyConfig
{
    /// <summary>
    /// FixedBackoff, IncrementalBackoff, RandomBackoff, RandomIncrementalBackoff, or the name given to AddBackoffStrategy.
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

    /// <summary>
    /// The settings of a custom backoff.
    /// </summary>
    public IConfigurationSection? Options { get; set; }

    internal IBackoffStrategy NewBackoff(IServiceProvider? services = null) => Type switch
    {
        nameof(FixedBackoff) => new FixedBackoff(NotNegative(Duration, nameof(Duration))),
        nameof(IncrementalBackoff) => new IncrementalBackoff(Min, Step, Max),
        nameof(RandomBackoff) => new RandomBackoff(Min, Step),
        nameof(RandomIncrementalBackoff) => new RandomIncrementalBackoff(Min, Step, Max),
        _ => CircuitBreakerConfig.Custom<Func<IServiceProvider, BackoffStrategyConfig, IBackoffStrategy>>(services, Type, "backoff type")(services!, this)
    };

    private TimeSpan Min => NotNegative(MinBackoff, nameof(MinBackoff));
    private TimeSpan Step => NotNegative(Increment, nameof(Increment));
    private long Max => NotNegative<long>(MaxIncrements, nameof(MaxIncrements));
    private static T NotNegative<T>(T? value, string name) where T : struct, IComparable<T> => 
        CircuitBreakerConfig.NotNegative(value, $"Backoff:{name}");
}
