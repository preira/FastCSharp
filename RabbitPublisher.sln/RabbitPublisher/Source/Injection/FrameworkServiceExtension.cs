using FastCSharp.Publisher;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitPublisher.Common;
using FastCSharp.RabbitPublisher.Impl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for adding dependencies to the service collection.
/// </summary>
public static class FrameworkServiceExtension
{
    /// <summary>
    /// Registers an <see cref="IAsyncPublisher{TMessage}"/>. Call it once per message type. It may be injected anywhere, including in a singleton.
    /// The configuration is checked when the host starts.
    /// </summary>
    /// <exception cref="FastCSharp.Exceptions.IncorrectInitializationException">Another section was already registered.</exception>
    public static IServiceCollection AddRabbitPublisher<TMessage>(
        this IServiceCollection services, 
        IConfiguration configuration, 
        string sectionName = nameof(RabbitConfig))
    {
        services.AddRabbitConfig(configuration, sectionName);
        if (services.All(s => s.ServiceType != typeof(RabbitExchanges)))
        {
            services.AddSingleton<RabbitExchanges>();
            // Creating it checks the settings of the pools, but doesn't wait for the broker.
            // These options have no settings: they are only a way to run a check when the host starts.
            services.AddOptions<object>($"Check of {nameof(RabbitExchanges)}").Validate<RabbitExchanges>((_, _) => true).ValidateOnStart();
        }
        // Gives access to the connection pool of a destination, e.g. for reading its stats.
        services.TryAddKeyedSingleton<IRabbitConnectionPool>(KeyedService.AnyKey, 
            (sp, destination) => sp.GetRequiredService<RabbitExchanges>().GetPool(destination));

        // It is light and never changes. As a singleton, it couldn't have handlers that depend on the scope. As scoped, it couldn't be injected in a singleton.
        services.AddTransient<IAsyncPublisher<TMessage>, AsyncRabbitPublisher<TMessage>>();
        return services;
    }
}
