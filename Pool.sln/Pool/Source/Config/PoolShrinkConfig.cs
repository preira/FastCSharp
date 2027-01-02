using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FastCSharp.Pool;

/// <summary>
/// When to reduce a pool that grew beyond its minimum size.
/// </summary>
public class PoolShrinkConfig
{
    /// <summary>The Strategy that is a <see cref="LowLoadShrinkStrategy"/>.</summary>
    public const string LowLoad = "LowLoad";
    /// <summary>The Strategy that is an <see cref="UnusedShrinkStrategy"/>.</summary>
    public const string Unused = "Unused";
    /// <summary>The Strategy that is a <see cref="CombinedShrinkStrategy"/>.</summary>
    public const string Combined = "Combined";

    /// <summary>
    /// Combined (default), LowLoad, Unused, or the name given to AddPoolShrinkStrategy.
    /// </summary>
    public string Strategy { get; set; } = Combined;

    /// <summary>
    /// How long to observe the pool before each decision.
    /// </summary>
    public TimeSpan Period { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// For LowLoad and Combined, the fraction of the minimum size below which the load is low.
    /// </summary>
    public double LoadThreshold { get; set; } = 0.8;

    /// <summary>
    /// For Combined, how many periods in a row an individual must be unnecessary to be closed, when the load isn't low.
    /// </summary>
    public int UnusedPeriods { get; set; } = 10;

    /// <summary>
    /// The settings of a custom strategy.
    /// </summary>
    public IConfigurationSection? Options { get; set; }

    /// <summary>
    /// Creates the configured strategy. Each pool must have its own.
    /// </summary>
    /// <param name="services">Where to find the custom strategies.</param>
    public IPoolShrinkStrategy NewStrategy(IServiceProvider? services = null)
    {
        Ensure(Period > TimeSpan.Zero && Period.TotalMilliseconds < int.MaxValue, $"the {nameof(Period)} '{Period}' must be positive and less than 24 days");
        Ensure(LoadThreshold is > 0 and <= 1, $"the {nameof(LoadThreshold)} '{LoadThreshold}' must be greater than 0 and up to 1");
        Ensure(UnusedPeriods > 0, $"{nameof(UnusedPeriods)} '{UnusedPeriods}' must be greater than 0");
        var custom = services?.GetKeyedService<Func<IServiceProvider, PoolShrinkConfig, IPoolShrinkStrategy>>(Strategy);
        if (custom != null && Strategy is LowLoad or Unused or Combined) throw new IncorrectInitializationException(
            $"'{Strategy}' was added with {nameof(PoolServiceExtension.AddPoolShrinkStrategy)}, but it is the name of a built-in strategy, which would be used instead of yours. " +
            "Give yours another name, and use that name as the Strategy in the configuration.");
        return Strategy switch
        {
            LowLoad => new LowLoadShrinkStrategy(LoadThreshold),
            Unused => new UnusedShrinkStrategy(),
            Combined => new CombinedShrinkStrategy(LoadThreshold, UnusedPeriods),
            _ => custom?.Invoke(services!, this)
                ?? throw new IncorrectInitializationException($"Pool shrink strategy '{Strategy}' not found. Use {Combined}, {LowLoad} or {Unused}, with the same capitals, " +
                    $"or the name given to {nameof(PoolServiceExtension.AddPoolShrinkStrategy)} if it is yours.")
        };
    }

    private static void Ensure(bool condition, string error)
    {
        if (!condition) throw new IncorrectInitializationException($"Incorrect configuration to shrink the pool: {error}.");
    }
}
