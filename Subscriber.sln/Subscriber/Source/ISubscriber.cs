using FastCSharp.Observability;
using Microsoft.Extensions.Configuration;

namespace FastCSharp.Subscriber;

/// <summary>
/// Processes a message. 
/// </summary>
/// <param name="message">The message, after the handlers. It is null if that is what was published.</param>
/// <returns>Whether it was processed. If not, or if it throws, the message is delivered again.</returns>
public delegate Task<bool> OnMessageCallback<in T>(T? message);

/// <summary>
/// Processes a message, and may be interrupted when the subscriber is disposed.
/// </summary>
/// <param name="message">The message, after the handlers. It is null if that is what was published.</param>
/// <param name="cancellationToken">Cancelled when the subscriber is disposed, such as when the application stops, but not when it is paused.</param>
/// <returns>Whether it was processed. If not, or if it throws, the message is delivered again.</returns>
public delegate Task<bool> OnCancellableMessageCallback<in T>(T? message, CancellationToken cancellationToken);

/// <summary>
/// Changes or checks a message before it is delivered to the callback. If it throws, it is as if the callback did.
/// </summary>
/// <param name="message">The message, or what the previous handler returned.</param>
/// <param name="cancellationToken">Cancelled when the subscriber is disposed, such as when the application stops, but not when it is paused.</param>
/// <returns>The message for the next handler, or for the callback.</returns>
public delegate Task<T?> MessageHandler<T>(T? message, CancellationToken cancellationToken);

/// <summary>
/// Changes or checks a message before it is delivered to the callback.
/// </summary>
/// <param name="message">The message, or what the previous handler returned.</param>
/// <returns>The message for the next handler, or for the callback.</returns>
[Obsolete("Use MessageHandler, which is asynchronous and may be injected. See the README.")]
public delegate T? Handler<T>(T? message);

/// <summary>
/// The interface to use to receive messages. It doesn't depend on where they come from, which is up to the implementation 
/// and its configuration: for example, a queue in RabbitMQ.
/// </summary>
/// <typeparam name="T">The type of the messages.</typeparam>
/// <example>
/// <code>
/// public class Worker(ISubscriber&lt;MyMessage&gt; subscriber) : BackgroundService
/// {
///     protected override async Task ExecuteAsync(CancellationToken stoppingToken)
///     {
///         await subscriber.RegisterAsync(async (message, cancellationToken) =>
///         {
///             // Do something with the message
///             return true;
///         }, stoppingToken);
///     }
/// }
/// </code>
/// </example>
public interface ISubscriber<T> : IDisposable, IHealthReporter
{
    /// <summary>
    /// Starts receiving messages and delivering them to the callback, after the handlers. Add the handlers before.
    /// It ends when the subscriber starts receiving messages, or when it is paused with UnSubscribeAsync before that.
    /// If it was already registered, the callback is replaced. If it was paused, it is resumed.
    /// </summary>
    /// <param name="callback">Processes each message.</param>
    /// <param name="cancellationToken">Gives up starting. Once the subscriber has started it has no effect: use UnSubscribeAsync, or dispose it.</param>
    /// <returns>This subscriber.</returns>
    /// <exception cref="OperationCanceledException">It was cancelled, and it isn't receiving messages.</exception>
    public Task<ISubscriber<T>> RegisterAsync(OnMessageCallback<T> callback, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="RegisterAsync(OnMessageCallback{T}, CancellationToken)"/>
    public Task<ISubscriber<T>> RegisterAsync(OnCancellableMessageCallback<T> callback, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a handler, to change or check each message before it is delivered to the callback. 
    /// They run in the order in which they were added, after the ones that are injected.
    /// </summary>
    /// <param name="handler">The handler to add.</param>
    /// <returns>This subscriber.</returns>
    /// <exception cref="InvalidOperationException">RegisterAsync was already called, so messages could be delivered without this handler.</exception>
    public ISubscriber<T> AddMsgHandler(MessageHandler<T> handler);

    /// <inheritdoc cref="AddMsgHandler(MessageHandler{T})"/>
    [Obsolete("Use a MessageHandler, which is asynchronous: (message, cancellationToken) => Task.FromResult(message). See the README.")]
    public ISubscriber<T> AddMsgHandler(Handler<T> handler);

    /// <summary>
    /// Resumes a subscriber that was paused with UnSubscribeAsync, with the same callback and handlers, 
    /// or that is waiting for a resource after a ResourceUnavailableException, which otherwise resumes by itself. 
    /// It also starts again a subscriber that stopped receiving messages and didn't recover by itself.
    /// RegisterAsync must be called before.
    /// </summary>
    public Task ResetAsync();

    /// <summary>
    /// Pauses the subscriber: it stops receiving messages. This is useful, for example, while a resource that the callback needs is down.
    /// 
    /// It stays paused until ResetAsync or RegisterAsync is called, even if it was still trying to start 
    /// or recovering the connection.
    /// </summary>
    public Task UnSubscribeAsync();

    /// <summary>
    /// Returns true if the subscriber is receiving messages, or is able to and was paused with UnSubscribeAsync or is waiting for a resource.
    /// It is false until RegisterAsync finishes. 
    /// It asks the broker, blocking the thread meanwhile. Prefer ReportHealthStatusAsync, which doesn't.
    /// </summary>
    public bool IsHealthy { get; }

    /// <summary>
    /// The settings of the application for this subscriber, in the Options of its configuration. The library doesn't use them.
    /// </summary>
    public IConfigurationSection? Options { get;}
}
