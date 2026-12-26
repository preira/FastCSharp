using FastCSharp.Observability;
using Microsoft.Extensions.Configuration;

namespace FastCSharp.Subscriber;

public delegate Task<bool> OnMessageCallback<in T>(T? message);
public delegate T? Handler<T>(T? message);

/// <summary>
/// Serves as independent interface for publishing messages. Usually, implementation uses a
/// Message Queue. In that case, subscriber will connect to the message queue broker and each
/// Subscriber will connect to a specific queue.
/// See the Subscriber implementation for further configuration options.
/// </summary>
/// <typeparam name="T">The type of the message object transmited.</typeparam>
/// <example>
/// <code>
/// public class Worker(ISubscriber&lt;MyMessage&gt; subscriber) : BackgroundService
/// {
///     protected override async Task ExecuteAsync(CancellationToken stoppingToken)
///     {
///         await subscriber.RegisterAsync(async (message) =>
///         {
///             // Do something with the message
///             return true;
///         });
///     }
/// }
/// </code>
/// </example>
public interface ISubscriber<T> : IDisposable, IHealthReporter
{
    /// <summary>
    /// Registers the callback function as a message listenner.
    /// Returns self to chain the addition of message handlers
    /// It ends when the subscriber starts receiving messages, or when it is paused with UnSubscribeAsync before that.
    /// </summary>
    /// <param name="callback">the function to register as message listenner.</param>
    /// <returns></returns>
    public Task<ISubscriber<T>> RegisterAsync(OnMessageCallback<T> callback);

    /// <summary>
    /// Registers handler function to handle message before deelivering to the callback
    /// Returns self to chain the addition of message handlers
    /// </summary>
    /// <param name="handler"></param>
    /// <returns></returns>
    public ISubscriber<T> AddMsgHandler(Handler<T> handler);

    /// <summary>
    /// Resets the subscriber to its initial state. This will register a new consumer and, 
    /// if needed, a new connection and channel.
    /// 
    /// You may use this method to reset the subscriber after unsubscribing. For example, if you
    /// want to stop the subscriber for a while and then start it again, you should call this
    /// method to reset the subscriber.
    /// 
    /// This method is useful when the connection to the message broker is lost and the
    /// subscriber is not able to recover the connection.
    /// </summary>
    public Task ResetAsync();

    /// <summary>
    /// Unsubscribes the consumer from the message queue. This will stop the subscriber from
    /// receiving messages.
    /// 
    /// You may use this method to stop the subscriber for a while and then start it again using 
    /// the Reset method. This is useful to implement a pause/resume functionality such as a
    /// backoff mechanism.
    /// 
    /// It stays stopped until ResetAsync is called, even if it was still trying to register the consumer 
    /// or recovering the connection.
    /// </summary>
    public Task UnSubscribeAsync();

    /// <summary>
    /// Returns true if the subscriber is healthy and receiving messages, or paused with UnSubscribeAsync and able to.
    /// It asks the broker, blocking the thread meanwhile. Prefer ReportHealthStatusAsync, which doesn't.
    /// </summary>
    public bool IsHealthy { get; }

    public IConfigurationSection? Options { get;}
}
