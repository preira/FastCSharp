using Microsoft.Extensions.Logging;
using FastCSharp.Exceptions;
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
    // Null if the exchange was chosen instead.
    private readonly string? destinationKey;
    // Otherwise the routing key is the one in the configuration, and the key of the destination is enough to find it.
    private readonly bool isRoutingKeyBuilt;
    // Null if the routing key was already chosen. Otherwise it may have names, whose values come with each message.
    private readonly RoutingKeyTemplate? template;
    // The one that was injected, which the container disposes.
    private readonly AsyncRabbitPublisher<T>? injected;
    private readonly RabbitExchanges exchanges;
    private readonly IReadOnlyList<Handler<T>> handlers;
    private readonly ILogger logger;
    private bool disposed = false;

    /// <param name="exchanges">The destinations in the configuration, and their connections.</param>
    /// <param name="loggerFactory">Creates the log.</param>
    /// <param name="handlerList">The ones registered as a list, which was the only way. They run after the others.</param>
    /// <param name="handlers">The ones registered one by one, in the order in which they were registered.</param>
    public AsyncRabbitPublisher(
        RabbitExchanges exchanges,
        ILoggerFactory loggerFactory,
        IList<Handler<T>>? handlerList = null,
        IEnumerable<Handler<T>>? handlers = null)
    {
        logger = loggerFactory.CreateLogger<AsyncRabbitPublisher<T>>();
        this.exchanges = exchanges;
        this.handlers = [.. handlers ?? [], .. handlerList ?? []];
    }

    private AsyncRabbitPublisher(AsyncRabbitPublisher<T> source, RabbitExchange exchange, string? queue = null, string? routingKey = null, string? destinationKey = null, bool isRoutingKeyBuilt = false, RoutingKeyTemplate? template = null)
    {
        injected = source.injected ?? source;
        exchanges = source.exchanges;
        logger = source.logger;
        handlers = source.handlers;
        this.exchange = exchange;
        this.queue = queue;
        this.routingKey = routingKey;
        this.destinationKey = destinationKey;
        this.isRoutingKeyBuilt = isRoutingKeyBuilt;
        this.template = template;
    }

    /// <inheritdoc/>
    public IAsyncPublisher<T> To(string destination)
    {
        var chosen = exchanges.GetDestination(destination);
        return new AsyncRabbitPublisher<T>(this, chosen.Exchange, chosen.Queue, destinationKey: destination, template: chosen.RoutingKey);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The values replace the names in braces of the RoutingKey in the configuration, such as order.{country}.
    /// </remarks>
    public IAsyncPublisher<T> To(string destination, Dictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var chosen = exchanges.GetDestination(destination);
        return new AsyncRabbitPublisher<T>(this, chosen.Exchange, chosen.Queue, chosen.RoutingKey.Build(values), destination, chosen.RoutingKey.HasNames);
    }

    /// <inheritdoc/>
    public IAsyncPublisher<T> ForExchange(string exchange) => new AsyncRabbitPublisher<T>(this, exchanges.Get(exchange));

    /// <inheritdoc/>
    public IAsyncPublisher<T> ForQueue(string queue)
    {
        // The indexer would throw an exception that doesn't tell what to correct.
        string? name = null;
        Exchange.Config.Queues?.TryGetValue(queue, out name);
        if (name == null) throw new ArgumentException($"Could not find the queue for '{queue}' in the Queues of section {nameof(RabbitConfig)}. Please check your configuration.");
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
    public async Task<PublishResult> PublishAsync(T? message, CancellationToken cancellationToken = default)
    {
        var destination = Destination();
        var key = RoutingKey();
        cancellationToken.ThrowIfCancellationRequested();
        return await SendAsync(destination, [new(key, await SerializeAsync(message))], cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The values replace the names in braces of the RoutingKey in the configuration, such as order.{country}.
    /// </remarks>
    public async Task<PublishResult> PublishWithRoutingAsync(IRoutingValues routing, T? message, CancellationToken cancellationToken = default)
    {
        var destination = Destination();
        var names = Template();
        ArgumentNullException.ThrowIfNull(routing);
        var key = RoutingKey(names, routing);
        cancellationToken.ThrowIfCancellationRequested();
        return await SendAsync(destination, [new(key, await SerializeAsync(message))], cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Will publish the whole list of messages passed as argument and await for confirmation at the
    /// end of the batch.
    /// </remarks>
    public async Task<PublishResult> PublishAsync(IEnumerable<T> messages, CancellationToken cancellationToken = default)
    {
        var destination = Destination();
        var key = RoutingKey();
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();

        var outgoing = await SerializeAsync(messages.Select(message => (key, message)));
        return outgoing.Count == 0 ? new(PublishStatus.Published) : await SendAsync(destination, outgoing, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<BatchResult<T>> PublishBatchAsync(IEnumerable<T> messages, BatchMode mode = BatchMode.Fast, CancellationToken cancellationToken = default)
    {
        var destination = Destination();
        var key = RoutingKey();
        var originals = Check(messages, mode, cancellationToken);
        return await SendBatchAsync(destination, originals, await SerializeAsync(originals.Select(message => (key, message))), mode, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// All the messages use the same channel, whatever their routing keys are.
    /// </remarks>
    public async Task<BatchResult<Routed<T>>> PublishWithRoutingAsync(IEnumerable<Routed<T>> messages, BatchMode mode = BatchMode.Fast, CancellationToken cancellationToken = default)
    {
        var destination = Destination();
        var names = Template();
        var originals = Check(messages, mode, cancellationToken);
        var outgoing = await SerializeAsync(originals.Select((routed, i) => (RoutingKey(names, routed, i), routed.Message)).ToList());
        return await SendBatchAsync(destination, originals, outgoing, mode, cancellationToken);
    }

    private static List<M> Check<M>(IEnumerable<M> messages, BatchMode mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown mode.");
        cancellationToken.ThrowIfCancellationRequested();
        return [.. messages];
    }

    private string RoutingKey(RoutingKeyTemplate names, IRoutingValues? routing)
    {
        var key = names.Build(routing?.Values ?? throw new ArgumentException("It has no routing values."));
        return queue ?? key ?? "";
    }

    private string RoutingKey(RoutingKeyTemplate names, Routed<T>? routed, int index)
    {
        try
        {
            return RoutingKey(names, routed?.Routing);
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException($"Nothing was published, because of the message with the index {index}. {e.Message}", e);
        }
    }

    private async Task<BatchResult<M>> SendBatchAsync<M>(
        RabbitExchange destination, List<M> originals, List<Outgoing> outgoing, BatchMode mode, CancellationToken cancellationToken)
    {
        if (outgoing.Count == 0) return new([]);

        IRabbitChannel channel;
        try
        {
            channel = await GetChannelAsync(destination, cancellationToken);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return BatchResult(originals, new PublishResult[originals.Count], ex, destination);
        }

        PublishResult[] results;
        await using (channel) results = await SendAsync(channel, destination, outgoing, mode == BatchMode.OneByOne ? 1 : MaxUnconfirmed, cancellationToken);

        for (var i = 0; i < results.Length; i++)
        {
            // When the broker closes the channel, it tells why but not because of which message. It is only known if there was a single one.
            var isKnown = results[i].Status == PublishStatus.Refused || mode == BatchMode.OneByOne || results.Length == 1;
            if (isKnown && results[i].Error is { } error && Permanent(error, destination) is { } permanent) results[i] = new(PublishStatus.Refused, permanent);
        }
        return BatchResult(originals, results, results.FirstOrDefault(r => r.Error != null).Error, destination);
    }

    private BatchResult<M> BatchResult<M>(List<M> messages, PublishResult[] results, Exception? error, RabbitExchange destination)
    {
        // It isn't thrown, as when publishing without the result of each message, because that information would be lost.
        if (error is not (null or PermanentFailureException)) error = Permanent(error, destination) ?? error;
        if (error is not (null or OperationCanceledException) && logger.IsEnabled(LogLevel.Error))
        {
            logger.LogError(error, "[ERROR PUBLISHING] {Published} of {Count} messages published, {Target}. {Exception}: {Message}", 
                results.Count(r => r), results.Length, Target(destination), error.GetType().FullName, error.Message);
        }
        return new([.. messages.Select((message, i) => new MessageResult<M>(i, message, results[i].Status, results[i].Error))], error);
    }

    /// <summary>
    /// A message ready to be sent.
    /// </summary>
    private readonly record struct Outgoing(string RoutingKey, byte[] Body);

    private RabbitExchange Destination()
    {
        ObjectDisposedException.ThrowIf(disposed || injected?.disposed == true, this);
        return Exchange;
    }

    /// <summary>
    /// The one of all the messages that have no values of their own. To publish to a queue, it is its name.
    /// </summary>
    /// <exception cref="ArgumentException">It has names, and no values were given.</exception>
    private string RoutingKey() => queue ?? routingKey ?? template?.Build([]) ?? "";

    private RoutingKeyTemplate Template() => template ?? throw new InvalidOperationException(
        $"The destination already has a routing key. To give values with each message, choose it with {nameof(To)}, without values.");

    private async Task<byte[]> SerializeAsync(T? message)
    {
        foreach (var handler in handlers) message = await handler(message);

        return JsonSerializer.SerializeToUtf8Bytes(message);
    }

    /// <summary>
    /// All are serialized before publishing the first one, so that an invalid message does not leave the batch half way.
    /// </summary>
    private async Task<List<Outgoing>> SerializeAsync(IEnumerable<(string RoutingKey, T Message)> messages)
    {
        var outgoing = new List<Outgoing>();
        foreach (var (key, message) in messages) outgoing.Add(new(key, await SerializeAsync(message)));
        return outgoing;
    }

    private Task<IRabbitChannel> GetChannelAsync(RabbitExchange destination, CancellationToken cancellationToken) =>
        destination.Pool.GetChannelAsync(this, destination.Config.Name!, queue, cancellationToken: cancellationToken);

    private async Task<PublishResult> SendAsync(RabbitExchange destination, List<Outgoing> outgoing, CancellationToken cancellationToken)
    {
        IRabbitChannel channel;
        try
        {
            channel = await GetChannelAsync(destination, cancellationToken);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(PublishStatus.Unavailable, ex, destination);
        }

        PublishResult[] results;
        await using (channel) results = await SendAsync(channel, destination, outgoing, MaxUnconfirmed, cancellationToken);

        var error = results.FirstOrDefault(r => r.Error != null).Error;
        if (error == null) return new(PublishStatus.Published);
        if (error is OperationCanceledException) cancellationToken.ThrowIfCancellationRequested();
        // Only when the broker refused all of them it is sure that none was published.
        var mayBePublished = results.Any(r => r.Status is PublishStatus.Published or PublishStatus.Unconfirmed);
        return Failure(mayBePublished ? PublishStatus.Unconfirmed : PublishStatus.Refused, error, destination);
    }

    /// <summary>
    /// Sends the messages, in order, with up to a maximum waiting for the broker to confirm them. Stops when it notices that one failed.
    /// </summary>
    /// <returns>The result of each one. The ones that weren't sent have no error.</returns>
    private async Task<PublishResult[]> SendAsync(IRabbitChannel channel, RabbitExchange destination, List<Outgoing> outgoing, int maxUnconfirmed, CancellationToken cancellationToken)
    {
        // By default they weren't sent.
        var results = new PublishResult[outgoing.Count];
        var answered = 0;
        // Each task ends when the broker confirms its message.
        var unconfirmed = new Queue<Task>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        foreach (var (key, body) in outgoing)
        {
            if (unconfirmed.Count == maxUnconfirmed && !await IsOldestConfirmedAsync()) break;
            timeout.CancelAfter(destination.Timeout);
            unconfirmed.Enqueue(channel.BasicPublishAsync(this, key, body, timeout.Token));
        }
        // Even if one failed, none may still be using the channel when it is returned.
        while (unconfirmed.Count > 0) await IsOldestConfirmedAsync();

        // The channel was closed, or may still be: the answer that is missing can't go to the next messages.
        if (results.Any(r => r.MayHaveBeenPublished)) channel.IsStalled = true;

        if (logger.IsEnabled(LogLevel.Trace) && results.All(r => r))
        {
            logger.LogTrace("Exchange='{Exchange}', {Count} messages confirmed.", destination.Config.Name, results.Length);
        }
        return results;

        async Task<bool> IsOldestConfirmedAsync()
        {
            try
            {
                await unconfirmed.Dequeue();
                results[answered] = new(PublishStatus.Published);
            }
            catch (Exception ex)
            {
                results[answered] = NotConfirmed(ex, destination, cancellationToken);
            }
            // The messages are still being sent after the last one was queued. While there are answers, the broker isn't late.
            timeout.CancelAfter(destination.Timeout);
            return results[answered++];
        }
    }

    private static PublishResult NotConfirmed(Exception error, RabbitExchange destination, CancellationToken cancellationToken)
    {
        if (error is PublishException) return new(PublishStatus.Refused, error);
        // Nobody cancelled it, so the time is over.
        if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            error = new TimeoutException($"The broker did not confirm any message within {destination.Timeout}.", error);
        return new(PublishStatus.Unconfirmed, error);
    }

    /// <summary>
    /// The key is what the code knows, and the others are what the broker knows.
    /// </summary>
    private string Target(RabbitExchange destination) =>
        $"{(destinationKey == null ? "" : $"destination '{destinationKey}', ")}exchange '{destination.Config.Name}'{(queue == null ? "" : $", queue '{queue}'")}{(isRoutingKeyBuilt ? $", routing key '{routingKey}'" : "")}";

    /// <summary>
    /// Null if publishing again may work.
    /// </summary>
    private PermanentFailureException? Permanent(Exception error, RabbitExchange destination) => RabbitErrors.AsPermanent(error, $"Could not publish to {Target(destination)}");

    /// <summary>
    /// Throws if publishing again is useless.
    /// </summary>
    private PublishResult Failure(PublishStatus status, Exception error, RabbitExchange destination)
    {
        if (Permanent(error, destination) is { } permanent) throw permanent;

        if (logger.IsEnabled(LogLevel.Error))
        {
            logger.LogError(error, "[ERROR PUBLISHING] {Status}, {Target}. {Exception}: {Message}", status, Target(destination), error.GetType().FullName, error.Message);
        }
        return new(status, error);
    }

    private RabbitExchange Exchange => exchange 
        ?? throw new InvalidOperationException($"Choose a destination with {nameof(To)}, and use the publisher that it returns.");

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
    /// Reports the health of the connection used by the selected destination. If none was selected, 
    /// reports the health of the connections of all the configured destinations.
    /// </summary>
    public async Task<IHealthReport> ReportHealthStatusAsync()
    {
        var name = $"{nameof(AsyncRabbitPublisher<T>)}<{typeof(T).Name}>";
        if (exchange != null) return await ReportHealthStatusAsync($"{name} [{destinationKey ?? exchange.Config.Name}]", exchange.Pool);

        FastHealthReport report = new(name, FastHealthStatus.Healthy);
        // At the same time, since each one may wait for a broker that doesn't answer.
        var pools = exchanges.All.Select(e => (e.PoolName, e.Pool)).Distinct();
        foreach (var dependency in await Task.WhenAll(pools.Select(p => ReportHealthStatusAsync(p.PoolName, p.Pool))))
        {
            report.AddDependency(dependency);
            if (dependency.Status == FastHealthStatus.Healthy || report.Status == FastHealthStatus.Unhealthy) continue;
            report.Status = dependency.Status;
            report.Description = $"{name} has {dependency.Status.ToString().ToLowerInvariant()} connections.";
        }
        return report;
    }

    private async Task<FastHealthReport> ReportHealthStatusAsync(string name, IRabbitConnectionPool connectionPool)
    {
        FastHealthReport report;
        try
        {
            report = await connectionPool.IsConnectedAsync()
                ? new(name, FastHealthStatus.Healthy)
                : new(name, FastHealthStatus.Unhealthy, $"{name} could not connect to the broker.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not get a connection from the pool while reporting health status.");
            report = new(name, FastHealthStatus.Unhealthy, $"{name} could not get a connection from the pool.");
        }

        var pool = await connectionPool.ReportHealthStatusAsync();
        // The broker isn't accepting messages. A saturated pool is just busy.
        if (report.Status == FastHealthStatus.Healthy && pool.Status == FastHealthStatus.Degraded) report = new(name, pool.Status, pool.Description);
        report.AddDependency(pool);
        return report;
    }
}
