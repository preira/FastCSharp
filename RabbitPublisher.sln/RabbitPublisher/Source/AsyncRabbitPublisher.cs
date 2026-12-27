using Microsoft.Extensions.Logging;
using FastCSharp.Publisher;
using System.Text.Json;
using FastCSharp.RabbitPublisher.Common;
using RabbitMQ.Client.Exceptions;
using FastCSharp.RabbitCommon;
using FastCSharp.Observability;

namespace FastCSharp.RabbitPublisher.Impl;

/// <summary>
/// RabbitPublisher represents a publisher that can publish messages to a RabbitMQ broker.
/// The destination never changes: choosing another one returns another publisher. So it may be shared by several threads.
/// </summary>
/// <typeparam name="T">The Type of the message object to send.</typeparam>
internal class AsyncRabbitPublisher<T> : IAsyncPublisher<T>
{
    /// <summary>How many messages of a batch may be waiting for the broker to confirm them.</summary>
    private const int MaxUnconfirmed = 1000;
    private readonly string? routingKey;
    private readonly string? queue;
    private readonly RabbitExchange? exchange;
    // The one that was injected, which the container disposes.
    private readonly AsyncRabbitPublisher<T>? injected;
    private readonly RabbitExchanges exchanges;
    private readonly IList<Handler<T>>? handlers;
    private readonly ILogger logger;
    private bool disposed = false;

    public AsyncRabbitPublisher(
        RabbitExchanges exchanges,
        ILoggerFactory loggerFactory,
        IList<Handler<T>>? handlers = null)
    {
        logger = loggerFactory.CreateLogger<AsyncRabbitPublisher<T>>();
        this.exchanges = exchanges;
        this.handlers = handlers;
    }

    private AsyncRabbitPublisher(AsyncRabbitPublisher<T> source, RabbitExchange exchange, string? queue = null, string? routingKey = null)
    {
        injected = source.injected ?? source;
        exchanges = source.exchanges;
        logger = source.logger;
        handlers = source.handlers;
        this.exchange = exchange;
        this.queue = queue;
        this.routingKey = routingKey;
    }

    /// <inheritdoc/>
    public IAsyncPublisher<T> ForExchange(string exchange) => new AsyncRabbitPublisher<T>(this, exchanges.Get(exchange));

    /// <inheritdoc/>
    public IAsyncPublisher<T> ForQueue(string queue)
    {
        var name = Exchange.Config.Queues?[queue] 
            ?? throw new ArgumentException($"Could not find the queue for '{queue}' in the Queues of section {nameof(RabbitConfig)}. Please check your configuration.");
        return new AsyncRabbitPublisher<T>(this, Exchange, queue: name);
    }

    /// <inheritdoc/>

    public IAsyncPublisher<T> ForRouting(string key)
    {
        if (Exchange.Config.RoutingKeys?.Contains(key) ?? false) return new AsyncRabbitPublisher<T>(this, Exchange, routingKey: key);

        throw new ArgumentException($"Could not find the routing key for '{key}' in the RoutingKeys of section {nameof(RabbitConfig)}. Please check your configuration.");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Will publish the object passed as argument in JSon format, according to
    /// the underlaying implementation.
    /// </remarks>
    public async Task<bool> PublishAsync(T? message)
    {
        byte[] body = [];
        return await PublishAsync(
            async () => {
                if(handlers != null)
                    foreach (var handler in handlers) message = await handler(message);
                body = JsonSerializer.SerializeToUtf8Bytes(message);
            },
            (channel, timeout) => channel.BasicPublishAsync(this, body, timeout.Token)
        );
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Will publish the whole list of messages passed as argument and await for confirmation at the
    /// end of the batch.
    /// </remarks>
    public async Task<bool> PublishAsync(IEnumerable<T> messages)
    {
        // All are serialized before publishing the first one, so that an invalid message does not leave the batch half way.
        var bodies = new List<byte[]>();
        return await PublishAsync(
            async () => {
                foreach (var message in messages)
                {
                    var msg = message;
                    if (handlers != null)
                        foreach (var handler in handlers) msg = await handler(msg);
                    
                    bodies.Add(JsonSerializer.SerializeToUtf8Bytes(msg));
                }
                
            },
            (channel, timeout) => SendBatchAsync(channel, bodies, timeout)
        );
    }

    /// <summary>
    /// Sends the messages, in order, without waiting for the confirmation of each one, and then waits for all.
    /// </summary>
    private async Task SendBatchAsync(IRabbitChannel channel, List<byte[]> bodies, CancellationTokenSource timeout)
    {
        // Each task ends when the broker confirms its message.
        var unconfirmed = new Queue<Task>();
        try
        {
            foreach (var body in bodies)
            {
                if (unconfirmed.Count == MaxUnconfirmed) await unconfirmed.Dequeue();
                // The timeout is for the broker to confirm, however long the batch is.
                timeout.CancelAfter(Exchange.Timeout);
                unconfirmed.Enqueue(channel.BasicPublishAsync(this, body, timeout.Token));
            }
        }
        finally
        {
            // Even if one failed, none may still be using the channel when it is returned.
            await Task.WhenAll(unconfirmed);
        }
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Exchange='{Exchange}', {Count} messages confirmed.", Exchange.Config.Name, bodies.Count);
        }
    }

    private async Task<bool> PublishAsync(Func<Task> PreProcess, Func<IRabbitChannel, CancellationTokenSource, Task> Send)
    {
        ObjectDisposedException.ThrowIf(disposed || injected?.disposed == true, this);
        var destination = Exchange;

        await PreProcess();
        
        try
        {
            await using var channel = await destination.Pool.GetChannelAsync(this, destination.Config.Name!, queue, routingKey);
            try
            {
                using var timeout = new CancellationTokenSource(destination.Timeout);
                await Send(channel, timeout);

                return true;
            }
            catch (OperationInterruptedException)
            {
                // The channel was closed.
                channel.IsStalled = true;
                throw;
            }
        }
        catch (Exception ex)
        {
            var failure = RabbitErrors.AsPermanent(ex, $"Could not publish to exchange '{destination.Config.Name}'{(queue == null ? "" : $", queue '{queue}'")}");
            if (failure != null) throw failure;

            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(ex, "[ERROR PUBLISHING] {Exception}: {Message}", ex.GetType().FullName, ex.Message);
            }
        }
        return false;
    }

    private RabbitExchange Exchange => exchange 
        ?? throw new InvalidOperationException($"Choose an exchange with {nameof(ForExchange)}, and use the publisher that it returns.");

    protected virtual void Dispose(bool disposing)
    {
        if(!disposed)
        {
            if (disposing)
            {
                // Dispose managed resources
                // DO NOT DISPOSE pool here, it is managed by the DI container
            }
            disposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Reports the health of the connection used by the selected exchange. If no exchange was selected, 
    /// reports the health of the connections of all the configured exchanges.
    /// </summary>
    public async Task<IHealthReport> ReportHealthStatusAsync()
    {
        string name = GetType().Name;
        if (exchange != null) return await ReportHealthStatusAsync(name, exchange.Pool);

        HealthReport report = new(name, HealthStatus.Healthy);
        foreach (var (poolName, pool) in exchanges.All.Select(e => (e.PoolName, e.Pool)).Distinct())
        {
            var dependency = await ReportHealthStatusAsync(poolName, pool);
            if (dependency.Status != HealthStatus.Healthy)
            {
                report.Status = HealthStatus.Unhealthy;
                report.Description = $"{name} has unhealthy connections.";
            }
            report.AddDependency(dependency);
        }
        return report;
    }

    private async Task<HealthReport> ReportHealthStatusAsync(string name, IRabbitConnectionPool connectionPool)
    {
        HealthReport report;
        try
        {
            report = await connectionPool.IsConnectedAsync()
                ? new(name, HealthStatus.Healthy)
                : new(name, HealthStatus.Unhealthy, $"{name} could not connect to the broker.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not get a connection from the pool while reporting health status.");
            report = new(name, HealthStatus.Unhealthy, $"{name} could not get a connection from the pool.");
        }

        report.AddDependency(await connectionPool.ReportHealthStatusAsync());
        return report;
    }
}
