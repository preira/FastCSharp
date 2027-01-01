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
    /// The registered <see cref="MessageHandler{TMessage}"/> run before the callback, for all the queues with that message type.
    /// </summary>
    /// <param name="queue">The key of the queue in the Subscribers of the configuration.</param>
    public static void AddRabbitSubscriber<TMessage>(
        this IServiceCollection services, 
        IConfiguration configuration, 
        string queue,
        string sectionName = nameof(RabbitConfig))
    {
        services.AddRabbitConfig(configuration, sectionName);

        var registered = services.Where(s => s.ServiceType == typeof(ISubscriber<TMessage>)).ToList();
        if (registered.Any(s => s.IsKeyedService && queue.Equals(s.ServiceKey))) return;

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
    }

    private static RabbitSubscriber<TMessage> NewSubscriber<TMessage>(IServiceProvider services, string queue)
    {
        var config = services.GetRequiredService<IOptions<RabbitConfig>>().Value;
        var subscriber = config.Subscribers.Find(s => s.Queues.ContainsKey(queue)) ?? throw new IncorrectInitializationException(
            $"Could not find the queue '{queue}' in the Subscribers of section {nameof(RabbitConfig)}. Please check your configuration.");

        var connector = services.GetRequiredService<RabbitConnector>();
        return new RabbitSubscriber<TMessage>(
            () => connector.ConnectAsync(subscriber, subscriber.ClientName ?? "FastCSharp.RabbitMQSubscriber"),
            subscriber.Queues[queue],
            services.GetRequiredService<ILoggerFactory>(),
            services.GetServices<MessageHandler<TMessage>>(),
            queue);
    }
}
