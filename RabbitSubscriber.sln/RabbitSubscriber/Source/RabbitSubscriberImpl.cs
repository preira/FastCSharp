using FastCSharp.Circuit.Breaker;
using FastCSharp.Subscriber;
using FastCSharp.Exceptions;
using FastCSharp.SDK.Subscriber;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using FastCSharp.Observability;
using RabbitMQ.Client.Exceptions;
using FastCSharp.RabbitCommon;

namespace FastCSharp.RabbitSubscriber.Impl;

internal class RabbitSubscriber<T> : AbstractSubscriber<T>, IAsyncDisposable
{
    private readonly object _lock = new ();
    readonly private Func<Task<IConnection>> connect;
    private QueueConfig QConfig { get; }
    private readonly ushort prefetchCount;
    private IConnection? connection;
    private IChannel? channel;

    readonly private ILogger<RabbitSubscriber<T>> logger;
    private OnMessageCallback<T>? _callback;
    private bool disposedValue;
    readonly private string _consumerTag;
    public string ConsumerTag
    {
        get => _consumerTag;
    }

    public override IConfigurationSection? Options { get; }

    /// <inheritdoc/>
    public override bool IsHealthy { 
        get 
        {
            // In another thread, to avoid a deadlock if the caller has a synchronization context.
            // Waiting for a resource isn't a reason to call ResetAsync, which would end the wait.
            return Task.Run(CheckHealth, CancellationToken.None).GetAwaiter().GetResult().Status != FastHealthStatus.Unhealthy;
        }
    }

    public RabbitSubscriber(
            Func<Task<IConnection>> connect,
            QueueConfig queue,
            ILoggerFactory loggerFactory,
            IEnumerable<MessageHandler<T>>? handlers = null,
            string? key = null,
            ICircuitBreaker? circuitBreaker = null
        ) : base(handlers, circuitBreaker)
    {
        this.connect = connect;
        stopping = disposing.Token;
        QConfig = queue;
        // The configuration already rejects a queue without it.
        prefetchCount = queue.PrefetchCount ?? throw new ArgumentException($"Queue '{key ?? queue.Name}' has no PrefetchCount.", nameof(queue));
        name = $"{nameof(RabbitSubscriber<T>)}<{typeof(T).Name}> [{key ?? queue.Name}]";
        Options = QConfig.Options;

        logger = loggerFactory.CreateLogger<RabbitSubscriber<T>>();

        _consumerTag = Guid.NewGuid().ToString();
    }

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromDays(1);
    // Allows only one thread to connect or register at a time.
    private readonly SemaphoreSlim connectionLock = new(1, 1);
    private readonly CancellationTokenSource disposing = new();
    // Can still be used after the source is disposed.
    private readonly CancellationToken stopping;

    // The requests to the broker are explicitly not cancelled. It may have already accepted them, and then there would be a 
    // consumer that no one knows about, or a processed message that is delivered again. Closing the connection ends them.

    // The channel where the consumer is registered.
    private IChannel? consumingChannel;
    private AsyncEventingBasicConsumer? consumer;
    private volatile bool isConsuming;
    // Ends when the messages that were delivered before the consumer was cancelled have been handled.
    private volatile Task handled = Task.CompletedTask;
    // Set while a resource isn't available. Registering the consumer ends it.
    private volatile Waiting? waiting;
    private int isRecovering;

    // Only to report the health.
    private readonly string name;
    private sealed record Moment(DateTime Time);
    // Set from the first request to consume until the consumer is registered, or the request is cancelled.
    private volatile Moment? starting;
    private volatile bool hasStarted;
    // Why the consumer couldn't be registered.
    private volatile string? lastError;
    private volatile Moment? processing;
    private int failuresInARow;

    private bool IsLost => consumer != null && consumingChannel != null && !(isConsuming && channel?.IsOpen == true);

    // What the application wants, whatever the state of the connection. Cancelled when it is to be paused, 
    // so that no one that is still trying to register the consumer succeeds later.
    private volatile CancellationTokenSource active = new();
    private bool IsPaused => active.IsCancellationRequested;

    private async Task WithLock(Func<Task> action, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposedValue, this);
        await connectionLock.WaitAsync(cancellation);
        try
        {
            await action();
        }
        finally
        {
            connectionLock.Release();
        }
    }

    private async Task ReConnect(CancellationToken cancellation)
    {
        while (!await Connect())
        {
            await Task.Delay(RetryInterval, cancellation);
        }
    }

    private async Task<bool> Connect()
    {
        bool isConnected = false;
        try
        {
            if (connection == null || !connection.IsOpen)
            {
                channel?.Dispose();
                connection?.Dispose();

                connection = await connect();
                if (disposedValue) connection.Dispose();
                connection.ConnectionShutdownAsync += ShutdownEventHandler("Connection");
                connection.RecoverySucceededAsync += (_, _) =>
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("The connection was recovered. Consumer '{Tag}', queue '{Queue}'.", ConsumerTag, QConfig.Name);
                    }
                    return Task.CompletedTask;
                };

                channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);
                channel.ChannelShutdownAsync += ShutdownEventHandler("channel");
            }
            else if (channel == null || channel.IsClosed)
            {
                channel?.Dispose();
                channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);
                channel.ChannelShutdownAsync += ShutdownEventHandler("channel");
            }

            isConnected = connection.IsOpen && channel.IsOpen;
        }
        catch (Exception e)
        {
            lastError = e.GetBaseException().Message;
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(e, "Error connecting to Rabbit MQ. Retrying in 5 seconds.");
            }
        }

        return isConnected;
    }

    private AsyncEventHandler<ShutdownEventArgs> ShutdownEventHandler(string subcjet)
    {
        return async (sender, args) =>
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning("RabbitMQ {Subject} shutdown: {Message}. A lost connection is recovered automatically, unless AutomaticRecoveryEnabled is false.", subcjet, args.ReplyText);
            }
            // The consumer only knows after handling the messages that it already has.
            if (sender == consumingChannel) _ = Recover();
            await Task.Yield();
        };
    }

    /// <inheritdoc/>
    public override async Task ResetAsync()
    {
        // This is usually called by events, such as the ones of a circuit breaker, which may outlive the subscriber 
        // when the application is stopping. There is nothing to reset then, and throwing could crash the application.
        if (disposedValue) return;
        try
        {
            await RegisterConsumer(CancellationToken.None);
        }
        catch (Exception e) when (stopping.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(e, "Reset of consumer '{Tag}' interrupted: the subscriber was disposed.", ConsumerTag);
            }
        }
    }

    private async Task RegisterConsumer(CancellationToken cancellationToken)
    {
        var callback = _callback ?? throw new IncorrectInitializationException("Callback not registered. Call RegisterAsync before ResetAsync.");

        if (!hasStarted) starting ??= new Moment(DateTime.UtcNow);
        var current = Resume();
        var registration = RetryRegisterConsumer(callback, current.Token, cancellationToken);
        try
        {
            // Connecting isn't cancelled and may take long, but the caller doesn't have to wait.
            await registration.WaitAsync(cancellationToken);
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested)
        {
            starting = null;
            _ = Withdraw(registration);
            throw new OperationCanceledException($"Registration of consumer '{ConsumerTag}' cancelled.", e, cancellationToken);
        }
        catch (Exception e) when (current.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(e, "Registration of consumer '{Tag}' interrupted: the subscriber was paused.", ConsumerTag);
            }
            return;
        }
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Waiting for messages from queue {Queue}.", QConfig.Name);
        }
    }

    private async Task<AsyncEventingBasicConsumer?> RetryRegisterConsumer(OnMessageCallback<T> callback, CancellationToken paused, CancellationToken cancellationToken, Func<bool>? isNeeded = null)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(paused, stopping, cancellationToken);
        AsyncEventingBasicConsumer? registered = null;
        await WithLock(async () =>
        {
            if (isNeeded?.Invoke() == false) return;
            while (!await TryRegisterConsumer(callback, cancellation.Token))
            {
                await Task.Delay(RetryInterval, cancellation.Token);
            }
            registered = consumer;
        }, cancellation.Token);
        return registered;
    }

    /// <summary>
    /// The broker may close only the channel, such as when a message takes too long to be acknowledged, or cancel the consumer, 
    /// such as when the queue is deleted. A lost connection is recovered by the client, unless AutomaticRecoveryEnabled is false.
    /// </summary>
    private async Task Recover()
    {
        if (Interlocked.Exchange(ref isRecovering, 1) == 1) return;
        try
        {
            var wasOpen = connection?.IsOpen == true;
            while (IsLost)
            {
                await Task.Delay(RetryInterval, stopping);
                var isOpen = connection?.IsOpen == true;
                // When the connection has just been recovered, the client is still registering the consumer.
                if (isOpen && wasOpen && IsLost)
                {
                    await RetryRegisterConsumer(_callback!, active.Token, CancellationToken.None, () => IsLost);
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("Consumer '{Tag}' is registered again. Waiting for messages from queue {Queue}.", ConsumerTag, QConfig.Name);
                    }
                }
                wasOpen = isOpen;
            }
        }
        catch (Exception e)
        {
            // As expected: the subscriber was paused or disposed.
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(e, "Recovery of consumer '{Tag}' interrupted.", ConsumerTag);
        }
        finally
        {
            Interlocked.Exchange(ref isRecovering, 0);
        }
    }

    /// <summary>
    /// The broker may have accepted the consumer while the registration was being cancelled.
    /// </summary>
    private async Task Withdraw(Task<AsyncEventingBasicConsumer?> registration)
    {
        try
        {
            var registered = await registration;
            // Unless it was replaced meanwhile.
            await WithLock(() => registered != null && consumer == registered ? StopConsuming() : Task.CompletedTask, stopping);
        }
        catch (Exception e)
        {
            // As expected: the registration gave up, or the subscriber was disposed.
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(e, "Registration of consumer '{Tag}' cancelled.", ConsumerTag);
        }
    }

    private CancellationTokenSource Resume()
    {
        lock (_lock)
        {
            if (IsPaused) active = new();
            return active;
        }
    }

    private async Task<bool> TryRegisterConsumer(OnMessageCallback<T> callback, CancellationToken cancellation)
    {
        try
        {
            await ReConnect(cancellation);

            // RabbitMQ doesn't accept the same consumer twice.
            if (consumingChannel == channel) await CancelConsumer();

            // don't declare, just check if exists
            await channel!.QueueDeclarePassiveAsync(queue: QConfig.Name!, CancellationToken.None);

            // BasicQos configuration setting from config read.
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount, global: false, CancellationToken.None);

            // It may have been paused meanwhile.
            cancellation.ThrowIfCancellationRequested();
            consumer = NewConsumer(channel, callback);
            isConsuming = true;
            if (logger.IsEnabled(LogLevel.Trace))
            {
                logger.LogTrace("Subscribing consumer '{Tag}' from queue '{Queue}'.", ConsumerTag, QConfig.Name);
            }
            await channel.BasicConsumeAsync(queue: QConfig.Name!,
                                    autoAck: false,
                                    consumer: consumer,
                                    consumerTag: ConsumerTag,
                                    cancellationToken: CancellationToken.None);
            consumingChannel = channel;
            waiting = null;
            hasStarted = true;
            starting = null;
            lastError = null;
            return true;
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            isConsuming = false;
            lastError = e.GetBaseException().Message;
            logger.LogError(e, "Error registering consumer '{Tag}' for queue '{Queue}'. Retrying in 5 seconds.", ConsumerTag, QConfig.Name);
            return false;
        }
    }

    private AsyncEventingBasicConsumer NewConsumer(IChannel channel, OnMessageCallback<T> callback)
    {
        var created = new AsyncEventingBasicConsumer(channel);
        created.ReceivedAsync += GetAsyncListener(callback);
        // These events wait for the previous messages to be handled.
        var ended = new TaskCompletionSource();
        // Also after recovering from a connection loss.
        created.RegisteredAsync += (_, _) =>
        {
            ended = new();
            handled = ended.Task;
            if (consumer == created) isConsuming = true;
            return Task.CompletedTask;
        };
        created.UnregisteredAsync += (_, _) =>
        {
            ended.TrySetResult();
            if (consumer != created) return Task.CompletedTask;
            isConsuming = false;
            // Otherwise the connection was lost, which is recovered.
            if (channel.IsOpen) logger.LogWarning("The broker cancelled consumer '{Tag}'. Queue '{Queue}' may have been deleted. Trying to register it again every 5 seconds.", ConsumerTag, QConfig.Name);
            _ = Recover();
            return Task.CompletedTask;
        };
        return created;
    }

    private async Task CancelConsumer()
    {
        // From now on, it isn't expected to be registered.
        consumer = null;
        isConsuming = false;
        await channel!.BasicCancelAsync(ConsumerTag, cancellationToken: CancellationToken.None);
        consumingChannel = null;
    }

    protected override async Task _RegisterAsync(OnCancellableMessageCallback<T> callback, CancellationToken cancellationToken)
    {
        _callback = message => callback(message, stopping);
        await RegisterConsumer(cancellationToken);
    }

    /// <inheritdoc/>
    public override async Task UnSubscribeAsync()
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Unsubscribing consumer '{Tag}' from queue '{Queue}'.", ConsumerTag, QConfig.Name);
        }
        // It is usually called by events, which may outlive the subscriber.
        if (disposedValue) return;
        await active.CancelAsync();
        try
        {
            // Waits for a registration in progress, which now gives up.
            // It may have been resumed meanwhile.
            await WithLock(() =>
            {
                if (!IsPaused) return Task.CompletedTask;
                waiting = null;
                return StopConsuming();
            }, stopping);
        }
        catch (Exception e) when (stopping.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(e, "Unsubscription of consumer '{Tag}' interrupted: the subscriber was disposed.", ConsumerTag);
            }
        }
    }

    private async Task StopConsuming()
    {
        // It was already stopped.
        if (consumer == null && consumingChannel == null) return;
        if (channel?.IsOpen == true)
        {
            try
            {
                await CancelConsumer();
                return;
            }
            catch (Exception e) when (!stopping.IsCancellationRequested)
            {
                logger.LogWarning(e, "Could not cancel consumer '{Tag}' of queue '{Queue}'. The connection will be closed.", ConsumerTag, QConfig.Name);
            }
        }
        // Otherwise the automatic recovery would bring the consumer back. ResetAsync opens another connection.
        consumer = null;
        consumingChannel = null;
        isConsuming = false;
        connection?.Dispose();
    }

    /// <summary>
    /// Limiting the redeliveries is up to the topology. This only makes them noticed.
    /// </summary>
    private void WarnAboutRedeliveries(BasicDeliverEventArgs ea)
    {
        if (QConfig.RedeliveriesPerWarning <= 0) return;
        if (ea.BasicProperties.Headers?.TryGetValue("x-delivery-count", out var header) != true || header is not IConvertible) return;

        var redeliveries = Convert.ToInt64(header);
        if (redeliveries > 0 && redeliveries % QConfig.RedeliveriesPerWarning == 0)
        {
            logger.LogWarning("Message {Tag} of queue '{Queue}' was delivered again {Redeliveries} times.", ea.DeliveryTag, QConfig.Name, redeliveries);
        }
    }

    private enum Outcome
    {
        Processed,
        /// <summary>It returns to the queue, and counts towards its delivery limit.</summary>
        Failed,
        /// <summary>It returns to the queue without counting, because the message isn't to blame.</summary>
        Returned,
        /// <summary>It is never delivered again.</summary>
        Rejected
    }

    public AsyncEventHandler<BasicDeliverEventArgs> GetAsyncListener(OnMessageCallback<T> callback)
    {
        return async (consumer, ea) =>
        {
            // Delivery tags are only valid in the channel that delivered the message, which may have been replaced meanwhile.
            var source = (consumer as IAsyncBasicConsumer)?.Channel ?? channel!;
            // It can't be acknowledged, and the broker already delivers it again.
            if (!source.IsOpen) return;

            // Otherwise it was only delivered in advance.
            var isToProcess = !IsPaused && waiting == null && !stopping.IsCancellationRequested;
            var outcome = isToProcess ? await ProcessAndNotice(ea, callback) : Outcome.Returned;
            await Settle(source, ea.DeliveryTag, outcome);
        };
    }

    private async Task<Outcome> ProcessAndNotice(BasicDeliverEventArgs ea, OnMessageCallback<T> callback)
    {
        var current = new Moment(DateTime.UtcNow);
        // After the channel is replaced, the previous message may still be in progress. That is the one to notice.
        Interlocked.CompareExchange(ref processing, current, null);
        try
        {
            var outcome = await Process(ea, callback);
            if (outcome == Outcome.Processed) Interlocked.Exchange(ref failuresInARow, 0);
            else Interlocked.Increment(ref failuresInARow);
            return outcome;
        }
        finally
        {
            Interlocked.CompareExchange(ref processing, null, current);
        }
    }

    private async Task<Outcome> Process(BasicDeliverEventArgs ea, OnMessageCallback<T> callback)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Received message {Tag} of queue '{Queue}' in thread {ThreadID}.", ea.DeliveryTag, QConfig.Name, Environment.CurrentManagedThreadId);
        }
        WarnAboutRedeliveries(ea);

        try
        {
            if (!MayBeJson(ea.BasicProperties.ContentType))
            {
                logger.LogError("Message {Tag} of queue '{Queue}' has an unsupported format: its content-type is '{ContentType}', and only JSON is supported. " + RejectedForGood, 
                    ea.DeliveryTag, QConfig.Name, ea.BasicProperties.ContentType);
                return Outcome.Rejected;
            }

            T? message;
            try
            {
                message = JsonSerializer.Deserialize<T>(ea.Body.Span);
            }
            catch (JsonException e)
            {
                logger.LogError(e, "Message {Tag} of queue '{Queue}' can't be read. " + RejectedForGood, ea.DeliveryTag, QConfig.Name);
                return Outcome.Rejected;
            }

            if (await callback(message)) return Outcome.Processed;

            logger.LogWarning("The callback returned false for message {Tag} of queue '{Queue}'. It returns to the queue and counts towards its delivery limit.", ea.DeliveryTag, QConfig.Name);
            return Outcome.Failed;
        }
        catch (Exception e) when (e is InvalidMessageException or UnauthorizedAccessException)
        {
            logger.LogError(e, "Message {Tag} of queue '{Queue}' was refused by the callback. " + RejectedForGood, ea.DeliveryTag, QConfig.Name);
            return Outcome.Rejected;
        }
        catch (OperationCanceledException e) when (stopping.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation(e, "Message {Tag} returns to queue '{Queue}', without counting as a failure: the subscriber was disposed.", ea.DeliveryTag, QConfig.Name);
            return Outcome.Returned;
        }
        catch (ResourceUnavailableException e)
        {
            // Such as an open circuit.
            await Wait(e, ea.DeliveryTag);
            return Outcome.Returned;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to process message {Tag} of queue '{Queue}'. It returns to the queue and counts towards its delivery limit.", ea.DeliveryTag, QConfig.Name);
            return Outcome.Failed;
        }
    }

    /// <summary>
    /// Anyone may publish to the queue. Without a content-type it is assumed to be JSON, as it always was.
    /// </summary>
    private static bool MayBeJson(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return true;
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type)) return false;
        // Some libraries set text/plain when they are given a text, even if it is JSON. The last one is for types such as application/cloudevents+json.
        string[] accepted = ["application/json", "text/json", "text/plain"];
        return type.MediaType is { } name && (accepted.Contains(name, StringComparer.OrdinalIgnoreCase) || name.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    private const string RejectedForGood = "It is rejected for good: it goes to the dead letter exchange of the queue or, if there is none, is lost.";

    /// <summary>
    /// Since RabbitMQ 4.3 a nack doesn't count towards the delivery limit of the queue, and a reject does.
    /// </summary>
    private async Task Settle(IChannel source, ulong tag, Outcome outcome)
    {
        try
        {
            await (outcome switch
            {
                Outcome.Processed => source.BasicAckAsync(tag, multiple: false, CancellationToken.None),
                Outcome.Returned => source.BasicNackAsync(tag, multiple: false, requeue: true, CancellationToken.None),
                _ => source.BasicRejectAsync(tag, requeue: outcome == Outcome.Failed, CancellationToken.None)
            });
        }
        catch (Exception e)
        {
            // Usually, the channel was closed meanwhile.
            logger.LogWarning(e, "Could not tell the broker the outcome of message {Tag} of queue '{Queue}', which will be delivered again. Outcome: {Outcome}.", tag, QConfig.Name, outcome);
        }
    }

    /// <summary>
    /// A pause that the subscriber decided by itself, and that ends by itself.
    /// </summary>
    private sealed record Waiting(string Reason, DateTime Until);

    /// <summary>
    /// Stops consuming for the time in RetryAfter, which comes from the circuit breaker or from the application. 
    /// Without it doesn't wait: how many failures justify it, and for how long, isn't for the library to guess. See docs/adr/0001.
    /// </summary>
    private async Task Wait(ResourceUnavailableException reason, ulong tag)
    {
        var delay = reason.RetryAfter ?? TimeSpan.Zero;
        if (delay <= TimeSpan.Zero)
        {
            logger.LogWarning(reason, "Message {Tag} returns to queue '{Queue}', without counting as a failure: a resource isn't available.", tag, QConfig.Name);
            return;
        }
        if (delay > MaxRetryAfter) delay = MaxRetryAfter;
        try
        {
            await WithLock(async () =>
            {
                // Someone else already paused it.
                if (IsPaused || waiting != null)
                {
                    logger.LogWarning(reason, "Message {Tag} returns to queue '{Queue}', without counting as a failure: a resource isn't available.", tag, QConfig.Name);
                    return;
                }
                logger.LogWarning(reason, "Message {Tag} returns to queue '{Queue}', without counting as a failure: a resource isn't available. Consuming again in {Delay}.", tag, QConfig.Name, delay);
                // Before returning the message, so that it isn't delivered here again.
                var current = new Waiting(reason.Message, DateTime.UtcNow + delay);
                waiting = current;
                await StopConsuming();
                _ = ResumeAfter(current, delay);
            }, stopping);
        }
        catch (Exception e)
        {
            // As expected: the subscriber was disposed.
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(e, "Consumer '{Tag}' wasn't paused.", ConsumerTag);
        }
    }

    private async Task ResumeAfter(Waiting current, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, stopping);
            await RetryRegisterConsumer(_callback!, active.Token, CancellationToken.None, () => waiting == current);
        }
        catch (Exception e)
        {
            // As expected: the subscriber was paused or disposed.
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(e, "Consumer '{Tag}' wasn't resumed.", ConsumerTag);
        }
    }

    protected override void Dispose(bool disposing)
    {
        // In another thread, to avoid a deadlock if the caller has a synchronization context.
        if (disposing) Task.Run(CloseAsync, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Stops receiving messages, waits up to 5 seconds for the one that is being processed, so that it is acknowledged, and closes the connection.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        GC.SuppressFinalize(this);
    }

    private async Task CloseAsync()
    {
        lock (_lock)
        {
            if (disposedValue) return;
            disposedValue = true;
        }
        // The messages that weren't started return to the queue.
        await disposing.CancelAsync();
        var isFinished = false;
        try
        {
            await FinishMessages().WaitAsync(CloseTimeout, CancellationToken.None);
            isFinished = true;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The message being processed by consumer '{Tag}' did not finish before closing, and will be delivered again.", ConsumerTag);
        }

        var closing = Task.Run(CloseConnection, CancellationToken.None);
        // Closing also waits for the message being processed, or for the broker. If one of them already took too long, 
        // it ends in the background, or with the application.
        if (isFinished)
        {
            try
            {
                // An unresponsive broker must not prevent the application from stopping.
                await closing.WaitAsync(CloseTimeout, CancellationToken.None);
            }
            catch (TimeoutException e)
            {
                logger.LogWarning(e, "Could not close the connection gracefully.");
            }
        }
        disposing.Dispose();
    }

    private void CloseConnection()
    {
        try
        {
            channel?.Dispose();
            connection?.Dispose();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not close the connection gracefully.");
        }
    }

    private async Task FinishMessages()
    {
        // Otherwise there is nothing to acknowledge with.
        if (channel?.IsOpen != true) return;
        if (isConsuming) await CancelConsumer();
        await handled;
    }

    /// <inheritdoc/>
    public override async Task<IHealthReport> ReportHealthStatusAsync()
    {
        var (status, description) = await CheckHealth();
        return new FastHealthReport(name, status, description);
    }

    private async Task<(FastHealthStatus Status, string Description)> CheckHealth()
    {
        if (disposedValue) return (FastHealthStatus.Unhealthy, "The subscriber was disposed.");
        var start = starting;
        if (!hasStarted && start == null) return (FastHealthStatus.Unhealthy, "The subscriber wasn't started: RegisterAsync wasn't called yet, or was cancelled.");

        var problem = await FindProblem();
        var wait = waiting;
        var (status, state) = (problem, IsPaused, wait) switch
        {
            (null, true, _) => (FastHealthStatus.Healthy, "The subscriber is paused."),
            (null, _, not null) => (FastHealthStatus.Degraded, $"The subscriber is waiting until {wait.Until:u} to try again: {wait.Reason}"),
            (null, _, _) => (FastHealthStatus.Healthy, "Consuming."),
            (_, true, _) => (FastHealthStatus.Unhealthy, $"The subscriber is paused. {problem}"),
            _ when !hasStarted && start != null => (FastHealthStatus.Unhealthy, $"Starting since {start.Time:u}. {problem}"),
            _ => (FastHealthStatus.Unhealthy, $"Not consuming. {problem}")
        };

        // Only told: what is too long, or too many, is up to the application.
        var message = processing is { } current ? $" Processing a message since {current.Time:u}." : "";
        var failures = Volatile.Read(ref failuresInARow);
        return (status, state + message + (failures > 0 ? $" Failures in a row: {failures}." : ""));
    }

    /// <summary>
    /// Returns what prevents the subscriber from consuming, or null.
    /// </summary>
    private async Task<string?> FindProblem()
    {
        var error = lastError is { } last ? $" Last error: {last}" : "";
        var current = channel;
        if (connection?.IsOpen != true) return "There is no connection to the broker." + error;
        if (current?.IsOpen != true) return "The channel is closed." + error;
        try
        {
            // The answer isn't cancelled, only ignored, since the channel is also used to consume.
            await current.QueueDeclarePassiveAsync(QConfig.Name!, CancellationToken.None).WaitAsync(HealthTimeout, stopping);
        }
        catch (TimeoutException e)
        {
            logger.LogWarning(e, "The broker didn't answer whether queue '{Queue}' exists.", QConfig.Name);
            return $"The broker didn't answer in {HealthTimeout.TotalSeconds} seconds.";
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not check queue '{Queue}'. It may not exist, or the connection was lost.", QConfig.Name);
            return $"Could not check queue '{QConfig.Name}': {e.GetBaseException().Message}";
        }
        // When the queue is deleted the consumer is gone, even if the queue is created again.
        return IsPaused || waiting != null || isConsuming ? null : "The consumer isn't registered." + error;
    }
}
