using FastCSharp.Circuit.Breaker;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
    /// <param name="sectionName">The configuration section of this circuit breaker.</param>
    public static void AddCircuitBreaker(
        this IServiceCollection services, 
        IConfiguration configuration, 
        string sectionName = CircuitBreakerConfig.SectionName)
    {
        var registered = services.Where(s => s.ServiceType == typeof(ICircuitBreaker)).ToList();
        if (registered.Any(s => s.IsKeyedService && sectionName.Equals(s.ServiceKey))) return;

        services.AddKeyedSingleton(sectionName, (_, _) => NewCircuitBreaker(configuration, sectionName));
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
    }

    private static ICircuitBreaker NewCircuitBreaker(IConfiguration configuration, string sectionName)
    {
        var config = configuration.GetSection(sectionName).Get<CircuitBreakerConfig>() 
            ?? throw new IncorrectInitializationException($"Could not find the circuit breaker section '{sectionName}'. Please check your configuration.");
        return config.NewCircuitBreaker();
    }

    private static InvalidOperationException Ambiguous() => 
        new("There are several circuit breakers registered. Choose one with [FromKeyedServices(\"SECTION_NAME\")].");
}
