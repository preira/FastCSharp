# FastCSharp's Publisher
This package has the interface to publish messages, `IAsyncPublisher<T>`, which doesn't depend on the broker. Your code only needs this package. The application also needs the one that implements it:  

| Broker | Package |
|---|---|
| RabbitMQ | [FastCSharp.RabbitPublisher](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md) |

## Usage
```csharp
public class Orders(IAsyncPublisher<Order> publisher)
{
    public async Task<bool> CreateAsync(Order order, CancellationToken cancellationToken)
    {
        var result = await publisher.To("NEW_ORDERS").PublishAsync(order, cancellationToken);
        if (!result && result.MayHaveBeenPublished)
        {
            // Publishing it again may duplicate it.
        }
        return result;
    }
}
```
**`To` chooses a destination of the configuration**, by its key. What it is, such as an exchange and a routing key in RabbitMQ, is only known by the configuration. So your code doesn't change if the topology or the broker does.  

`To` doesn't change the publisher: it returns another one, always for the same destination. Use the one that is returned.  

`PublishAsync` accepts one message, or several to publish as a batch, and returns a `PublishResult`. **Always check it.** It may be used as a `bool`, which is only `true` when the message was published, and tells more if you need it:  

| `Status` | What happened | Publishing it again |
|---|---|---|
| `Published` | The broker accepted it | |
| `Unavailable` | It wasn't sent, e.g. because the broker can't be reached | Doesn't duplicate it |
| `Refused` | The broker refused it, e.g. because a queue is full | Doesn't duplicate it |
| `Unconfirmed` | It may have been published, but there was no confirmation. Or only some messages of a batch were published | May duplicate it. `MayHaveBeenPublished` is `true` |

* `Error` has the exception, for the log. Its type depends on the broker, so your code shouldn't depend on it.
* When trying again is useless, e.g. because the destination doesn't exist, it throws a `PermanentFailureException`, of `FastCSharp.Exceptions`.
* Cancelling throws an `OperationCanceledException`. If the message was already sent, **it may have been published**.
* An empty batch is `Published`, without contacting the broker.
* Return a `bool` from an endpoint, and not the `PublishResult`, which would be written as a JSON object.

## Migrating to 4.0
* `IPublisher` is now `IAsyncPublisher`, and `Publish` is `PublishAsync`.
* `ForExchange`, `ForQueue` and `ForRouting` are obsolete, but still work. Use `To`. See [how to migrate](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md#from-exchanges-to-destinations). Mocks and other implementations of the interface need it.
* `PublishAsync` returns a `PublishResult` instead of a `bool`. Code such as `if (await publisher.PublishAsync(message))` doesn't change. What must change:
  * An endpoint that returns the result directly writes a JSON object instead of `true`, **and the compiler doesn't tell**. Convert it first: `bool isPublished = await publisher.PublishAsync(message);`.
  * `Task<bool> task = publisher.PublishAsync(message);` doesn't compile. Use `Task<PublishResult>`, or `async` and `await`.
  * Mocks and other implementations of the interface must return a `PublishResult`, and accept the optional `CancellationToken`.
* This package no longer brings `FastCSharp.Pool`. Reference it if you use it.
