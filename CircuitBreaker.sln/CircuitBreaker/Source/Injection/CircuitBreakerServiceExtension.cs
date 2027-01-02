using FastCSharp.Circuit.Breaker;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for adding circuit breakers to the service collection.
/// </summary>
public static class CircuitBreakerServiceExtension
{
    /// <summary>
    /// Registers an <see cref="ICircuitBreaker"/>, which is also available as an <see cref="IEventDrivenCircuitBreaker"/> 
    /// if configured with that type. Call it once per protected resource: each circuit breaker is a singleton, 
    /// shared by everyone using that resource. If there are several, inject each one with [FromKeyedServices("SECTION_NAME")].
    /// </summary>
    /// <param name="services">Where to register it.</param>
    /// <param name="configuration">The configuration of the application.</param>
    /// <param name="sectionName">The configuration section of this circuit breaker.</param>
    public static IServiceCollection AddCircuitBreaker(
        this IServiceCollection services, 
        IConfiguration configuration, 
        string sectionName = CircuitBreakerConfig.SectionName)
    {
        var registered = services.Where(s => s.ServiceType == typeof(ICircuitBreaker)).ToList();
        if (registered.Any(s => s.IsKeyedService && sectionName.Equals(s.ServiceKey))) return services;

        services.AddKeyedSingleton(sectionName, (sp, _) => NewCircuitBreaker(sp, configuration, sectionName));
        services.AddKeyedSingleton(sectionName, (sp, _) => 
            sp.GetRequiredKeyedService<ICircuitBreaker>(sectionName) as IEventDrivenCircuitBreaker 
            ?? throw new IncorrectInitializationException(
                $"The circuit breaker '{sectionName}' has no events. Set its Type to {EventDrivenCircuitBreaker.TypeName}, or inject {nameof(ICircuitBreaker)}."));

        if (registered.Count == 0)
        {
            services.AddSingleton(sp => sp.GetRequiredKeyedService<ICircuitBreaker>(sectionName));
            services.AddSingleton(sp => sp.GetRequiredKeyedService<IEventDrivenCircuitBreaker>(sectionName));
        }
        else
        {
            // Without a key there is no way to tell which one is wanted: fail instead of picking one.
            services.RemoveAll<ICircuitBreaker>();
            services.RemoveAll<IEventDrivenCircuitBreaker>();
            services.AddSingleton<ICircuitBreaker>(_ => throw Ambiguous());
            services.AddSingleton<IEventDrivenCircuitBreaker>(_ => throw Ambiguous());
        }
        return services;
    }

    /// <summary>
    /// Adds a backoff strategy, to be chosen with the setting Backoff:Type.
    /// </summary>
    /// <param name="services">Where to register it.</param>
    /// <param name="type">The name to use in the configuration. Can't be the name of a built-in one.</param>
    /// <param name="create">Called once per circuit breaker. Must return a new instance each time.</param>
    public static IServiceCollection AddBackoffStrategy(
        this IServiceCollection services, string type, Func<IServiceProvider, BackoffStrategyConfig, IBackoffStrategy> create) =>
        services.AddKeyedSingleton(type, create);

    /// <summary>
    /// Adds a breaker strategy, to be chosen with the setting Strategy:Type.
    /// </summary>
    /// <param name="services">Where to register it.</param>
    /// <param name="type">The name to use in the configuration. Can't be the name of a built-in one.</param>
    /// <param name="create">Called once per circuit breaker, with its backoff. Must return a new instance each time.</param>
    public static IServiceCollection AddBreakerStrategy(
        this IServiceCollection services, string type, Func<IServiceProvider, BreakerStrategyConfig, IBackoffStrategy, BreakerStrategy> create) =>
        services.AddKeyedSingleton(type, create);

    /// <summary>
    /// Adds a type of circuit breaker, to be chosen with the setting Type. It must use the given strategy.
    /// </summary>
    /// <param name="services">Where to register it.</param>
    /// <param name="type">The name to use in the configuration. Can't be the name of a built-in one.</param>
    /// <param name="create">Called once per circuit breaker. Must return a new instance each time.</param>
    public static IServiceCollection AddCircuitBreakerType(
        this IServiceCollection services, string type, Func<IServiceProvider, BreakerStrategy, ICircuitBreaker> create) =>
        services.AddKeyedSingleton(type, create);

    private static ICircuitBreaker NewCircuitBreaker(IServiceProvider services, IConfiguration configuration, string sectionName)
    {
        try
        {
            return CircuitBreakerConfig.From(configuration, sectionName).NewCircuitBreaker(services, sectionName);
        }
        catch (IncorrectInitializationException e)
        {
            // Whoever injects it may hide the exception, and the message tells the developer what to correct.
            services.GetService<ILoggerFactory>()?.CreateLogger<CircuitBreakerConfig>()
                .LogError(e, "The circuit breaker '{CircuitBreaker}' could not be created. {Reason}", sectionName, e.Message);
            throw new IncorrectInitializationException($"The circuit breaker '{sectionName}' could not be created. {e.Message}", e);
        }
    }

    private static InvalidOperationException Ambiguous() => 
        new("There are several circuit breakers registered. Choose one with [FromKeyedServices(\"SECTION_NAME\")].");
}
