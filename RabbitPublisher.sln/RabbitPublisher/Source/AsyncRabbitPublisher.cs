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
/// The RabbitPublisher is not thread safe, so it is recommended to create a new instance
/// for each thread.
/// </summary>
/// <typeparam name="T">The Type of the message object to send.</typeparam>
internal class AsyncRabbitPublisher<T> : IAsyncPublisher<T>
{
    private string? routingKey;
    private string? queue;
    private RabbitExchange? exchange;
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

    public IAsyncPublisher<T> ForExchange(string exchange)
    {
        this.exchange = exchanges.Get(exchange);

        // reset previous configuration
        queue = null;
        routingKey = null;        

        return this;
    }

    public IAsyncPublisher<T> ForQueue(string queue)
    {
        this.queue = exchange?.Config.Queues?[queue];
        if (this.queue == null)
        {
            throw new ArgumentException($"Could not find the queue for '{queue}' in the Queues of section {nameof(RabbitConfig)}. Please check your configuration.");
        }
        return this;
    }

    public IAsyncPublisher<T> ForRouting(string key)
    {
        if(exchange?.Config.RoutingKeys?.Contains(key) ?? false)
        {
            routingKey = key;
            return this;
        }
        throw new ArgumentException($"Could not find the routing key for '{key}' in the RoutingKeys of section {nameof(RabbitConfig)}. Please check your configuration.");
    }

    /// <summary>
    /// Will publish the object passed as argument in JSon format, according to
    /// the underlaying implementation.
    /// </summary>
    /// <param name="message">The object to publish.</param>
    /// <returns>A Boolean future.</returns>
    public async Task<bool> PublishAsync(T? message)
    {
        return await PublishAsync(
            async () => {
                if(handlers != null)
                    foreach (var handler in handlers) message = await handler(message);
            },
            async (IRabbitChannel channel, CancellationToken cancellationToken) => {
                byte[] jsonUtf8Bytes = JsonSerializer.SerializeToUtf8Bytes(message);
                await channel.BasicPublishAsync(this, jsonUtf8Bytes, cancellationToken);
            }
        );
    }

    /// <summary>
    /// Will publish the whole list of messages passed as argument and await for confirmation at the
    /// end of the batch.
    /// </summary>
    /// <param name="messages">The list of messages to publish.</param>
    /// <returns>A Boolean future that indicates if the whole batch has been published
    /// or if a problem occured.</returns>
    public async Task<bool> PublishAsync(IEnumerable<T> messages)
    {
        var msgList = new List<T?>();
        return await PublishAsync(
            async () => {
                foreach (var message in messages)
                {
                    var msg = message;
                    if (handlers != null)
                        foreach (var handler in handlers) msg = await handler(msg);
                    
                    msgList.Add(msg);
                }
                
            },
            async (IRabbitChannel channel, CancellationToken cancellationToken) => {
                foreach (var message in msgList)
                {
                    byte[] jsonUtf8Bytes = JsonSerializer.SerializeToUtf8Bytes(message);

                    ulong? sequenceNumber = await channel.NextPublishSeqNoAsync(this);
                    await channel.BasicPublishAsync(this, jsonUtf8Bytes, cancellationToken);

                    if (logger.IsEnabled(LogLevel.Trace))
                    {
                        logger.LogTrace("Exchange='{exchange}', SequenceNumber='{seqNr}'",
                                        exchange?.Config.Name, sequenceNumber);
                    }

                }
            }
        );
    }

    private async Task<bool> PublishAsync(Func<Task> PreProcess, Func<IRabbitChannel, CancellationToken, Task> Send)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (exchange == null) throw new InvalidOperationException($"Choose an exchange with {nameof(ForExchange)} before publishing.");

        await PreProcess();
        
        try
        {
            await using var connection = await exchange.Pool.GetConnectionAsync(this);
            await using var channel = await connection.GetChannelAsync(this, exchange.Config.Name!, queue, routingKey);
            try
            {
                var cancellationToken = new CancellationTokenSource(exchange.Timeout).Token;
                await Send(channel, cancellationToken);

                return true;
            }
            catch (AlreadyClosedException ace)
            {
                if (logger.IsEnabled(LogLevel.Error))
                {
                    // Log the error with the exception type and message
                    logger.LogError(ace, "[ERROR PUBLISHING: CHANNEL IS CLOSED] {Exception}: {Message}", ace.GetType().FullName, ace.Message);
                }
                channel.IsStalled = true;
            }
        }
        catch (Exception ex)
        {
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(ex, "[ERROR PUBLISHING] {Exception}: {Message}", ex.GetType().FullName, ex.Message);
            }
        }
        return false;
    }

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
            await using var connection = await connectionPool.GetConnectionAsync(this);
            report = connection.IsOpen 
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
