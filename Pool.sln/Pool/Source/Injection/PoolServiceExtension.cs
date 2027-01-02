using FastCSharp.Pool;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for customizing the pools with the service collection.
/// </summary>
public static class PoolServiceExtension
{
    /// <summary>
    /// Adds a strategy to reduce the pools, to be chosen with the setting Shrink:Strategy of a pool.
    /// </summary>
    /// <param name="services">Where to register it.</param>
    /// <param name="name">The name to use in the configuration.</param>
    /// <param name="create">Called once per pool. Must return a new instance each time, unless it has no state.</param>
    public static IServiceCollection AddPoolShrinkStrategy(
        this IServiceCollection services, string name, Func<IServiceProvider, PoolShrinkConfig, IPoolShrinkStrategy> create) =>
        services.AddKeyedSingleton(name, create);
}
