# FastCSharp.Publisher
Publish messages from code that doesn't depend on a message broker. This package has the interface, `IAsyncPublisher<T>`, and is all that your libraries need. The application also needs the package that implements it:  

| Broker | Package |
|---|---|
| RabbitMQ | [FastCSharp.RabbitPublisher](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md) |

Requires .NET 10.  

## Usage
In the library that publishes:  
```Console
dotnet add package FastCSharp.Publisher
```
```csharp
using FastCSharp.Publisher;

public record Order(int Id);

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
In the application, with `FastCSharp.RabbitPublisher` and [its configuration](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md#usage):  
```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRabbitPublisher<Order>(builder.Configuration);
builder.Services.AddScoped<Orders>();

var app = builder.Build();
app.MapPost("/orders", (Order order, Orders orders, CancellationToken cancellationToken) => orders.CreateAsync(order, cancellationToken));
app.Run();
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

### Destinations with values
When the destination depends on a value, such as the country of an order, give it to `To`. The configuration has its name, and decides what to do with it, such as [in RabbitMQ](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md#routing-keys-with-values):  
```csharp
await publisher.To("ORDER_EVENTS", new() { ["what"] = "paid", ["country"] = "pt" }).PublishAsync(order, cancellationToken);
```
The values are checked by `To`, which throws an `ArgumentException` that tells everything that is wrong.  

`To` can't know that a value is wrong if it is valid, such as a country that doesn't exist. For that, give it a type of your application, with `IRoutingValues`:  
```csharp
public enum Country { Pt, Es }

public record OrderRoute(Country Country, int Store) : IRoutingValues
{
    public Dictionary<string, string> Values => new() { ["country"] = Country.ToString().ToLowerInvariant(), ["store"] = $"{Store}" };
}
```
```csharp
await publisher.To("STORE_ORDERS", new OrderRoute(Country.Pt, 7)).PublishAsync(order, cancellationToken);
```

#### Values with each message
`To` with values is for several messages that go to the same place. When each one has its own, choose the destination without values, and use `PublishWithRoutingAsync`:  
```csharp
var storeOrders = publisher.To("STORE_ORDERS");
await storeOrders.PublishWithRoutingAsync(new OrderRoute(Country.Pt, 7), order, cancellationToken);
```
It returns the same as `PublishAsync`. To publish many, see [Batches with values](#batches-with-values).  

| The values are in | Publish with | Otherwise |
|---|---|---|
| `To` | `PublishAsync`, `PublishBatchAsync` | `PublishWithRoutingAsync` throws an `InvalidOperationException` |
| Each message | `PublishWithRoutingAsync` | `PublishAsync` and `PublishBatchAsync` throw an `ArgumentException` that tells the names without value |

## Batches
`PublishAsync(messages)` is enough if the whole batch may be published again when it fails. To know what happened to each message, use `PublishBatchAsync`:  
```csharp
var result = await publisher.To("NEW_ORDERS").PublishBatchAsync(orders, BatchMode.OneByOne, cancellationToken);
if (!result)
{
    foreach (var failed in result.Failed) logger.LogWarning(failed.Error, "{Order}: {Status}", failed.Message, failed.Status);
    // Goes on without the ones that failed.
    result = await publisher.To("NEW_ORDERS").PublishBatchAsync(result.NotSent, BatchMode.OneByOne, cancellationToken);
}
```
| `BatchMode` | |
|---|---|
| `Fast`, by default | Sends the messages without waiting for the confirmation of the previous ones. When one fails, others were already sent, and it may not be possible to tell which one caused it |
| `OneByOne` | Waits for the confirmation of each one, and stops at the first that fails, which is known. **It is much slower** |

| `BatchResult` | |
|---|---|
| `Messages` | All of them, in order, with `Index`, `Message`, `Status` and `Error` |
| `Failed` | The ones that were refused or not confirmed |
| `NotSent` | The ones that weren't sent. Publish them to **skip** the ones that failed |
| `NotPublished` | The ones that failed and the ones that weren't sent. Publish them to **resume** |
| `Error` | Why the batch stopped |

* **It doesn't throw when a message or the destination fails**, not even a `PermanentFailureException`: it is in `Error`. Otherwise you wouldn't know which ones were published. Don't resume if `Error` is one: correct the problem or skip the message.
* A message whose own `Error` is a `PermanentFailureException` will fail again.
* Only the `Unconfirmed` ones may be duplicated when published again: at most one with `OneByOne`.
* If it is cancelled after sending the first message, it returns what happened to each one. Before that, it throws an `OperationCanceledException`.
* It still throws, before sending anything, if a message can't be serialized or a handler fails. The handlers run again for the messages that are published again.
* `Message` is the object that you gave, and not what the handlers returned.

### Batches with values
When the messages of a batch go to different places, give `PublishWithRoutingAsync` the values of each one:  
```csharp
var result = await publisher.To("STORE_ORDERS").PublishWithRoutingAsync(
[
    new(new OrderRoute(Country.Pt, 7), order1),
    new(new OrderRoute(Country.Es, 3), order2)
]);
```
Or from a list: `PublishWithRoutingAsync(orders.Select(order => new Routed<Order>(new OrderRoute(order.Country, order.Store), order)))`.  

It is the same as `PublishBatchAsync`, with the same modes and the same result, and keeps the order:  
* `Message`, in the result, has the values and the message. So `NotSent` and `NotPublished` may be published as they are.
* If some values aren't valid, it throws an `ArgumentException` that tells the index of the message, and nothing is published.

## Migrating to 4.2
* `IRoutingValues` is new, to give the [values of a destination](#destinations-with-values) with a type of the application.
* `PublishWithRoutingAsync` is new, to give them [with each message](#values-with-each-message).
* Nothing has to change. Other implementations of the interface still compile, and throw a `NotSupportedException` in the new methods until they implement them.

## Migrating to 4.1
* `To` with values is new. Other implementations of the interface still compile, and throw a `NotSupportedException` until they implement it.

## Migrating to 4.0
* `PublishBatchAsync` is new. Mocks and other implementations of the interface need it.
* `IPublisher` is now `IAsyncPublisher`, and `Publish` is `PublishAsync`.
* `ForExchange`, `ForQueue` and `ForRouting` are obsolete, but still work. Use `To`. See [how to migrate](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md#from-exchanges-to-destinations). Mocks and other implementations of the interface need it.
* `PublishAsync` returns a `PublishResult` instead of a `bool`. Code such as `if (await publisher.PublishAsync(message))` doesn't change. What must change:
  * An endpoint that returns the result directly writes a JSON object instead of `true`, **and the compiler doesn't tell**. Convert it first: `bool isPublished = await publisher.PublishAsync(message);`.
  * `Task<bool> task = publisher.PublishAsync(message);` doesn't compile. Use `Task<PublishResult>`, or `async` and `await`.
  * Mocks and other implementations of the interface must return a `PublishResult`, and accept the optional `CancellationToken`.
* This package no longer brings `FastCSharp.Pool`. Reference it if you use it.
