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
    /// Registers an <see cref="IAsyncPublisher{TMessage}"/>. Call it once per message type.
    /// </summary>
    public static void AddRabbitPublisher<TMessage>(
        this IServiceCollection services, 
        IConfiguration configuration, 
        string sectionName = nameof(RabbitConfig))
    {
        services.AddRabbitConfig(configuration, sectionName);
        services.TryAddSingleton<RabbitExchanges>();
        // Gives access to the connection pool of a destination, e.g. for reading its stats.
        services.TryAddKeyedSingleton<IRabbitConnectionPool>(KeyedService.AnyKey, 
            (sp, destination) => sp.GetRequiredService<RabbitExchanges>().GetPool((string)destination!));

        services.AddScoped<IAsyncPublisher<TMessage>, AsyncRabbitPublisher<TMessage>>();
    }
}
