using FastCSharp.Circuit.Breaker;
using FastCSharp.Observability;
using FastCSharp.Subscriber;
using Microsoft.Extensions.Configuration;

namespace FastCSharp.SDK.Subscriber;

/// <summary>
/// The base of the subscribers of each broker: it runs the handlers and the circuit breaker before delivering a message to the callback.
/// </summary>
/// <typeparam name="T">The type of the messages.</typeparam>
public abstract class AbstractSubscriber<T>: ISubscriber<T>
{
    readonly List<MessageHandler<T>> handlers;
    private readonly ICircuitBreaker? circuitBreaker;
    private bool isRegistered;

    /// <inheritdoc/>
    public abstract IConfigurationSection? Options { get; }

    /// <inheritdoc/>
    public abstract bool IsHealthy { get; } 

    /// <param name="handlers">The handlers that are injected. They run before the ones added with AddMsgHandler.</param>
    /// <param name="circuitBreaker">Wraps the callback, but not the handlers. By default there is none.</param>
    protected AbstractSubscriber(IEnumerable<MessageHandler<T>>? handlers = null, ICircuitBreaker? circuitBreaker = null)
    {
        this.circuitBreaker = circuitBreaker;
        this.handlers = [.. handlers ?? []];
    }

    /// <inheritdoc/>
    public ISubscriber<T> AddMsgHandler(MessageHandler<T> handler)
    {
        if (isRegistered) throw new InvalidOperationException(
            "Add the handlers before calling RegisterAsync. Otherwise, messages could be delivered to the callback without this handler.");
        handlers.Add(handler);
        return this;
    }

    /// <inheritdoc/>
    [Obsolete("Use a MessageHandler, which is asynchronous: (message, cancellationToken) => Task.FromResult(message). See the README.")]
    public ISubscriber<T> AddMsgHandler(Handler<T> handler) => AddMsgHandler((message, _) => Task.FromResult(handler(message)));

    /// <inheritdoc/>
    public Task<ISubscriber<T>> RegisterAsync(OnMessageCallback<T> callback, CancellationToken cancellationToken = default)
        => RegisterAsync((message, _) => callback(message), cancellationToken);

    /// <inheritdoc/>
    public async Task<ISubscriber<T>> RegisterAsync(OnCancellableMessageCallback<T> callback, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        isRegistered = true;
        // The same as wrapping it in the code of the application.
        var wrapped = circuitBreaker?.WrapAsync<bool, (T? Message, CancellationToken Stopping)>(input => callback(input.Message, input.Stopping));
        await _RegisterAsync(async (message, stopping) => 
            {
                foreach (var handler in handlers)
                {
                    message = await handler(message, stopping);
                }
                return await (wrapped == null ? callback(message, stopping) : wrapped((message, stopping)));
            }, cancellationToken);
        return this;
    }

    /// <summary>
    /// Subscriber implementations should implement this method, handling all connection management
    /// at this point. The message callback should be invoked once the message has been deserialized to 
    /// the message Type.
    /// </summary>
    /// <param name="callback">The callback to process the message. Its token must be cancelled when the subscriber is disposed.</param>
    /// <param name="cancellationToken">Gives up registering. After it throws an OperationCanceledException no message may be delivered.</param>
    protected abstract Task _RegisterAsync(OnCancellableMessageCallback<T> callback, CancellationToken cancellationToken);


    /// <summary>
    /// Should dispose of any managed and unmanaged resources.
    /// </summary>
    protected abstract void Dispose(bool disposing);

    /// <summary>Stops receiving messages and releases the resources.</summary>
    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The subscriber should implement this method to reset the subscriber to its initial state.
    /// This will register a new consumer and, if needed, a new connection and channel.
    /// </summary>
    public abstract Task ResetAsync();

    /// <summary>
    /// The subscriber should implement this method to unsubscribe the consumer from the message queue.
    /// This will stop the subscriber from receiving messages.
    /// </summary>
    public abstract Task UnSubscribeAsync();

    /// <inheritdoc/>
    public abstract Task<IHealthReport> ReportHealthStatusAsync();
}    
