namespace FastCSharp.Publisher;

/// <summary>
/// The values that decide where a message goes, such as the country and the store of an order. 
/// Implement it with a type of the application that only accepts what is valid, and give it to To. 
/// What is done with the values is up to the configuration of the destination: for example, a routing key such as order.{country}.{store} in RabbitMQ.
/// </summary>
/// <example>
/// <code>
/// public record OrderRoute(Country Country, int Store) : IRoutingValues
/// {
///     public Dictionary&lt;string, string&gt; Values => new() { ["country"] = $"{Country}", ["store"] = $"{Store}" };
/// }
/// 
/// await publisher.To("ORDER_EVENTS", new OrderRoute(Country.Portugal, 7)).PublishAsync(order);
/// </code>
/// </example>
public interface IRoutingValues
{
    /// <summary>
    /// The value of each name in the configuration of the destination. It must have all the names, and no others.
    /// </summary>
    Dictionary<string, string> Values { get; }
}

/// <summary>
/// A message and the values that decide where it goes, to publish several with PublishWithRoutingAsync.
/// </summary>
/// <param name="Routing">The values of this message only.</param>
/// <param name="Message">The object to publish.</param>
public sealed record Routed<T>(IRoutingValues Routing, T Message);

/// <summary>
/// Other ways of using an <see cref="IAsyncPublisher{T}"/>, whatever its implementation is.
/// </summary>
public static class AsyncPublisherExtension
{
    // It isn't in the interface because it would make To("X", new() { ["a"] = "b" }) ambiguous, and that code wouldn't compile anymore.
    /// <summary>
    /// Chooses a destination that depends on values that are only known when publishing. It is the same as giving the dictionary to To.
    /// </summary>
    /// <param name="publisher">It doesn't change: publish with the one that is returned, which may be kept and shared.</param>
    /// <param name="destination">The key of the destination in the configuration.</param>
    /// <param name="values">They are read now, and not when publishing.</param>
    /// <returns>A publisher for that destination, with those values.</returns>
    /// <exception cref="ArgumentException">The destination isn't in the configuration, or the values aren't valid. The message tells everything that is wrong.</exception>
    /// <exception cref="NotSupportedException">This implementation of the publisher doesn't support it.</exception>
    public static IAsyncPublisher<T> To<T>(this IAsyncPublisher<T> publisher, string destination, IRoutingValues values)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(values);
        return publisher.To(destination, values.Values);
    }
}
