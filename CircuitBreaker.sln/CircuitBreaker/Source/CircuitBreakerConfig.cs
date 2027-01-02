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
    /// <summary>The section to read when AddCircuitBreaker isn't given another one.</summary>
    public const string SectionName = "CircuitBreaker";

    /// <summary>
    /// CircuitBreaker (default), BlockingCircuitBreaker, EventDrivenCircuitBreaker, or the name given to AddCircuitBreakerType.
    /// </summary>
    public string Type { get; set; } = CircuitBreaker.TypeName;

    /// <summary>
    /// Set to false to disable the circuit breaker: the circuit never opens. Strategy and Backoff may then be omitted.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Set to true to count as a failure any call that throws an <see cref="OperationCanceledException"/>, such as a timeout made with CancelAfter. 
    /// By default they don't count, because whoever made the call may have given up, and the resource may be fine.
    /// </summary>
    public bool CountCancellations { get; set; }
    /// <summary>When to open the circuit.</summary>
    public BreakerStrategyConfig? Strategy { get; set; }
    /// <summary>How long to wait before testing the resource.</summary>
    public BackoffStrategyConfig? Backoff { get; set; }

    /// <summary>
    /// Reads the configuration, which must not have settings that would be ignored, such as a misspelled one.
    /// </summary>
    internal static CircuitBreakerConfig From(IConfiguration configuration, string sectionName)
    {
        var section = configuration.GetSection(sectionName);
        RejectUnknownSettings<CircuitBreakerConfig>(section);
        RejectUnknownSettings<BreakerStrategyConfig>(section.GetSection(nameof(Strategy)));
        RejectUnknownSettings<BackoffStrategyConfig>(section.GetSection(nameof(Backoff)));
        try
        {
            return section.Get<CircuitBreakerConfig>() 
                ?? throw new IncorrectInitializationException($"Could not find the circuit breaker section '{sectionName}'. Please check your configuration.");
        }
        catch (InvalidOperationException e)
        {
            throw new IncorrectInitializationException(
                $"A setting of the circuit breaker '{sectionName}' has an invalid value. {e.Message} Write the durations as hh:mm:ss, e.g. 00:00:05 for 5 seconds.", e);
        }
    }

    private static void RejectUnknownSettings<T>(IConfigurationSection section)
    {
        var known = typeof(T).GetProperties().Select(p => p.Name).ToList();
        var unknown = section.GetChildren().Where(s => !known.Contains(s.Key, StringComparer.OrdinalIgnoreCase)).Select(s => $"'{s.Path}'").ToList();
        if (unknown.Count == 0) return;
        throw new IncorrectInitializationException(
            $"Unknown circuit breaker setting {string.Join(", ", unknown)}. Check the spelling: the settings of '{section.Path}' are {string.Join(", ", known)}."
            + (known.Contains("Options") ? " The ones of your own types go inside Options." : ""));
    }

    internal ICircuitBreaker NewCircuitBreaker(IServiceProvider? services = null, string? name = null)
    {
        const string add = nameof(CircuitBreakerServiceExtension.AddCircuitBreakerType);
        string[] builtIn = [CircuitBreaker.TypeName, BlockingCircuitBreaker.TypeName, EventDrivenCircuitBreaker.TypeName];
        RejectRepeated<Func<IServiceProvider, BreakerStrategy, ICircuitBreaker>>(services, Type, add, builtIn);
        BreakerStrategy strategy = !Enabled 
            ? new NeverOpenBreakerStrategy() 
            : Required(Strategy, nameof(Strategy)).NewStrategy(Required(Backoff, nameof(Backoff)).NewBackoff(services), services);
        ICircuitBreaker breaker = Type switch
        {
            CircuitBreaker.TypeName => new CircuitBreaker(strategy),
            BlockingCircuitBreaker.TypeName => new BlockingCircuitBreaker(strategy),
            EventDrivenCircuitBreaker.TypeName => new EventDrivenCircuitBreaker(strategy),
            _ => Custom<Func<IServiceProvider, BreakerStrategy, ICircuitBreaker>>(services, Type, "type", add, builtIn)(services!, strategy)
        };
        if (breaker is AbstractBreaker known)
        {
            known.CountCancellations = CountCancellations;
            if (name != null) known.Name = name;
            if (services?.GetService<ILoggerFactory>() is { } loggers) known.Logger = loggers.CreateLogger(breaker.GetType());
        }
        return breaker;
    }

    /// <summary>
    /// The function that creates a type added by the application.
    /// </summary>
    internal static T Custom<T>(IServiceProvider? services, string? type, string kind, string method, params string[] builtIn) where T : class =>
        (type == null ? null : services?.GetKeyedService<T>(type)) 
        ?? throw new IncorrectInitializationException(
            $"Circuit breaker {kind} '{type}' not found. Use {string.Join(", ", builtIn)}, with the same capitals, or the name given to {method} if it is yours.");

    /// <summary>
    /// A type added by the application with the name of a built-in one would never be used.
    /// </summary>
    internal static void RejectRepeated<T>(IServiceProvider? services, string? type, string method, params string[] builtIn) where T : class
    {
        if (!builtIn.Contains(type) || services?.GetKeyedService<T>(type) == null) return;
        throw new IncorrectInitializationException(
            $"'{type}' was added with {method}, but it is the name of a built-in type, which would be used instead of yours. " 
            + "Give yours another name, and use that name as the Type in the configuration.");
    }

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
    /// <summary>The Type of the strategy that opens the circuit after a number of consecutive failures.</summary>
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

    internal BreakerStrategy NewStrategy(IBackoffStrategy backoff, IServiceProvider? services = null)
    {
        const string add = nameof(CircuitBreakerServiceExtension.AddBreakerStrategy);
        CircuitBreakerConfig.RejectRepeated<Func<IServiceProvider, BreakerStrategyConfig, IBackoffStrategy, BreakerStrategy>>(services, Type, add, FailureThreshold);
        return Type switch
        {
            FailureThreshold => new FailuresThresholdBreakerStrategy(
                CircuitBreakerConfig.NotNegative(Threshold, "Strategy:Threshold"), backoff, OpenImmediately),
            _ => CircuitBreakerConfig.Custom<Func<IServiceProvider, BreakerStrategyConfig, IBackoffStrategy, BreakerStrategy>>(services, Type, "strategy type", add, FailureThreshold)(services!, this, backoff)
        };
    }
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

    internal IBackoffStrategy NewBackoff(IServiceProvider? services = null)
    {
        const string add = nameof(CircuitBreakerServiceExtension.AddBackoffStrategy);
        string[] builtIn = [nameof(FixedBackoff), nameof(IncrementalBackoff), nameof(RandomBackoff), nameof(RandomIncrementalBackoff)];
        CircuitBreakerConfig.RejectRepeated<Func<IServiceProvider, BackoffStrategyConfig, IBackoffStrategy>>(services, Type, add, builtIn);
        return Type switch
        {
            nameof(FixedBackoff) => new FixedBackoff(NotNegative(Duration, nameof(Duration))),
            nameof(IncrementalBackoff) => new IncrementalBackoff(Min, Step, Max),
            nameof(RandomBackoff) => new RandomBackoff(Min, Step),
            nameof(RandomIncrementalBackoff) => new RandomIncrementalBackoff(Min, Step, Max),
            _ => CircuitBreakerConfig.Custom<Func<IServiceProvider, BackoffStrategyConfig, IBackoffStrategy>>(services, Type, "backoff type", add, builtIn)(services!, this)
        };
    }

    private TimeSpan Min => NotNegative(MinBackoff, nameof(MinBackoff));
    private TimeSpan Step => NotNegative(Increment, nameof(Increment));
    private long Max => NotNegative<long>(MaxIncrements, nameof(MaxIncrements));
    private static T NotNegative<T>(T? value, string name) where T : struct, IComparable<T> => 
        CircuitBreakerConfig.NotNegative(value, $"Backoff:{name}");
}
