using FastCSharp.Circuit.Breaker;
using FastCSharp.Exceptions;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitSubscriber.Impl;
using FastCSharp.Subscriber;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for adding RabbitMQ subscribers to the service collection.
/// </summary>
public static class RabbitSubscriberServiceExtension
{
    /// <summary>
    /// Registers an <see cref="ISubscriber{TMessage}"/> for a queue. Call it once per queue.
    /// If several queues have the same message type, inject each one with [FromKeyedServices("QUEUE_KEY")].
    /// Each injected subscriber has its own connection, which is closed by the container.
    /// The circuit breaker that the queue names in the configuration, if any, wraps the callback.
    /// The registered <see cref="MessageHandler{TMessage}"/> run before the callback, for all the queues with that message type.
    /// </summary>
    /// <typeparam name="TMessage">The type of the messages of the queue.</typeparam>
    /// <param name="services">Where to register it.</param>
    /// <param name="configuration">The configuration of the application.</param>
    /// <param name="queue">The key of the queue in the Subscribers of the configuration.</param>
    /// <param name="sectionName">The section with the RabbitMQ configuration, which is the same for the whole application.</param>
    /// <exception cref="ArgumentException">The key is null or empty.</exception>
    public static IServiceCollection AddRabbitSubscriber<TMessage>(
        this IServiceCollection services, 
        IConfiguration configuration, 
        string queue,
        string sectionName = nameof(RabbitConfig))
    {
        // Without a key the service would depend on itself, and never be created.
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        services.AddRabbitConfig(configuration, sectionName);

        var registered = services.Where(s => s.ServiceType == typeof(ISubscriber<TMessage>)).ToList();
        if (registered.Any(s => s.IsKeyedService && queue.Equals(s.ServiceKey))) return services;

        // Otherwise a wrong name would only be noticed when the subscriber is injected. These options have no settings: they are only a way to run it when the host starts.
        services.AddOptions<object>($"Check of the circuit breaker of {queue}").Validate<IServiceProvider>((_, sp) =>
        {
            var config = sp.GetRequiredService<IOptions<RabbitConfig>>().Value.Subscribers.Find(s => s.Queues.ContainsKey(queue));
            if (config != null) FindCircuitBreaker(sp, queue, config.Queues[queue]);
            return true;
        }).ValidateOnStart();

        services.AddKeyedTransient<ISubscriber<TMessage>>(queue, (sp, _) => NewSubscriber<TMessage>(sp, queue));
        if (registered.Count == 0)
        {
            services.AddTransient(sp => sp.GetRequiredKeyedService<ISubscriber<TMessage>>(queue));
        }
        else
        {
            // Without a key there is no way to tell which queue is wanted: fail instead of picking one.
            services.RemoveAll<ISubscriber<TMessage>>();
            services.AddTransient<ISubscriber<TMessage>>(_ => throw new InvalidOperationException(
                $"There are several queues registered for {typeof(TMessage).Name}. Choose one with [FromKeyedServices(\"QUEUE_KEY\")]."));
        }
        return services;
    }

    private static RabbitSubscriber<TMessage> NewSubscriber<TMessage>(IServiceProvider services, string queue)
    {
        var config = services.GetRequiredService<IOptions<RabbitConfig>>().Value;
        var subscriber = config.Subscribers.Find(s => s.Queues.ContainsKey(queue)) ?? throw new IncorrectInitializationException(
            $"Could not find the queue '{queue}' in the Subscribers of section {nameof(RabbitConfig)}. " +
            $"The ones there, where the letter case matters, are: {string.Join(", ", config.Subscribers.SelectMany(s => s.Queues.Keys).Select(key => $"'{key}'"))}.");

        var connector = services.GetRequiredService<RabbitConnector>();
        return new RabbitSubscriber<TMessage>(
            () => connector.ConnectAsync(subscriber, subscriber.ClientName ?? "FastCSharp.RabbitMQSubscriber"),
            subscriber.Queues[queue],
            services.GetRequiredService<ILoggerFactory>(),
            services.GetServices<MessageHandler<TMessage>>(),
            queue,
            FindCircuitBreaker(services, queue, subscriber.Queues[queue]));
    }

    private static ICircuitBreaker? FindCircuitBreaker(IServiceProvider services, string queue, QueueConfig config)
    {
        // An empty one removes it, such as in an environment variable.
        if (string.IsNullOrWhiteSpace(config.CircuitBreaker)) return null;
        return services.GetKeyedService<ICircuitBreaker>(config.CircuitBreaker) ?? throw new IncorrectInitializationException(
            $"The circuit breaker '{config.CircuitBreaker}' of the queue '{queue}' isn't registered, or has another letter case. " +
            $"Register it with AddCircuitBreaker(configuration, \"{config.CircuitBreaker}\"), or as a keyed singleton {nameof(ICircuitBreaker)} if it is yours.");
    }
}
