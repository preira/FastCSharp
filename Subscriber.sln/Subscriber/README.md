# FastCSharp.Subscriber  
Process messages in code that doesn't depend on a message broker. This package has the interface, `ISubscriber<T>`, and is all that your libraries need. The application also needs the package that implements it:  

| Broker | Package |
|---|---|
| RabbitMQ | [FastCSharp.RabbitSubscriber](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md) |

Requires .NET 10.  

## Usage
In the library that processes the messages:  
```Console
dotnet add package FastCSharp.Subscriber
dotnet add package Microsoft.Extensions.Hosting.Abstractions
```
```csharp
using FastCSharp.Subscriber;
using Microsoft.Extensions.Hosting;

public record Order(int Id);

public interface IOrders
{
    Task SaveAsync(Order order, CancellationToken cancellationToken);
}

public class Worker(ISubscriber<Order> subscriber, IOrders orders) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await subscriber.RegisterAsync(async (order, cancellationToken) =>
        {
            if (order == null) return true;
            await orders.SaveAsync(order, cancellationToken);
            return true;
        }, stoppingToken);
    }
}
```
In the application, with `FastCSharp.RabbitSubscriber` and [its configuration](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#usage):  
```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddRabbitSubscriber<Order>(builder.Configuration, "ORDERS_Q");
builder.Services.AddSingleton<IOrders, LoggedOrders>();
builder.Services.AddHostedService<Worker>();
builder.Build().Run();

public class LoggedOrders(ILogger<LoggedOrders> logger) : IOrders
{
    public Task SaveAsync(Order order, CancellationToken cancellationToken)
    {
        logger.LogInformation("Received {Order}", order);
        return Task.CompletedTask;
    }
}
```
Where the messages come from, such as a queue in RabbitMQ, is only known by the configuration.  

**The callback** tells whether the message was processed. If it returns `false`, or throws, the message is delivered again. How many times a message is delivered depends on the broker: see the package that implements it. These exceptions, of `FastCSharp.Exceptions`, tell more:  

| Exception | What the subscriber does |
|---|---|
| `InvalidMessageException` | Rejects the message for good. Throw it when a message will never be accepted, e.g. because it fails a validation |
| `UnauthorizedAccessException`, of .NET | The same, for a message that isn't authorized. **.NET also throws it when a file can't be accessed**: catch it there, or the message is lost |
| `ResourceUnavailableException` | Returns the message without counting it as a failure, and stops receiving messages for the time in `RetryAfter`, if it is set. Throw it when a resource is to blame, and not the message |

* The same message may be delivered more than once, even after being processed. Processing it again must be harmless.
* It receives `null` if that is what was published.
* The `CancellationToken` is optional: `subscriber.RegisterAsync(order => ...)` also works. It is cancelled when the subscriber is disposed, such as when the application stops, but not when the subscriber is paused.

**`RegisterAsync`** ends when the subscriber starts receiving messages.  
* Cancelling it gives up starting, and throws an `OperationCanceledException`. After it has started, that token has no effect.
* Calling it again replaces the callback, and resumes the subscriber if it was paused.

## Handlers
To change or check the messages before they reach the callback, e.g. to decrypt them, register one or more `MessageHandler<T>`. Each one gets what the previous one returned:  
```csharp
builder.Services.AddSingleton<MessageHandler<Order>>(services =>
{
    var keys = services.GetRequiredService<IKeys>();
    return async (order, cancellationToken) => order?.Decrypt(await keys.GetAsync(cancellationToken));
});
```
* They run in the order in which they were registered, for all the subscribers of that type of message. If one throws, it is as if the callback did.
* To add one only to a subscriber, use `subscriber.AddMsgHandler(...)`. It runs after the ones that are registered. **Add it before calling `RegisterAsync`**: afterwards it throws an `InvalidOperationException`, because messages could already have been delivered without it.
* They are not the `Handler<T>` of `FastCSharp.Publisher`: one encrypts and the other decrypts.

## Services with a scope, such as a `DbContext`
A subscriber outlives each message, so a scoped service can't be injected in the worker: in development the application doesn't start, and in production the same instance would be used for all the messages. Create a scope for each message:  
```csharp
public class OrdersWorker(ISubscriber<Order> subscriber, IServiceScopeFactory scopes) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        subscriber.RegisterAsync(async (order, cancellationToken) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var orders = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            orders.Add(order!);
            await orders.SaveChangesAsync(cancellationToken);
            return true;
        }, stoppingToken);
}
```
The same applies to a `MessageHandler<T>`: register it as a singleton and create a scope inside it.  

## Pausing
`UnSubscribeAsync` stops receiving messages, e.g. while a database is down, and `ResetAsync` resumes, with the same callback and handlers. It stays paused until then, even if the connection is lost and recovered.  

After a `ResourceUnavailableException` with a `RetryAfter`, such as the one of an open circuit breaker, the subscriber pauses and resumes by itself. `UnSubscribeAsync` still pauses it until you call `ResetAsync`, and `ResetAsync` resumes at once.  

## Health
`ReportHealthStatusAsync` tells whether it is receiving messages, and why if it isn't. It is `Healthy` when paused with `UnSubscribeAsync` and able to resume, `Degraded` while it waits for a resource, and `Unhealthy` until `RegisterAsync` finishes. `IsHealthy` is `false` only when it is `Unhealthy`, and blocks the thread meanwhile.  

## Options
`Options` has the settings that you add to the subscriber in the configuration. The library doesn't use them.  

## Migrating to 4.0
* `Register`, `Reset` and `UnSubscribe` are now `RegisterAsync`, `ResetAsync` and `UnSubscribeAsync`, and `ReportHealthStatus` is `ReportHealthStatusAsync`.
* `ISubscriberFactory` was removed. Inject `ISubscriber<T>`.
* `RegisterAsync` accepts a `CancellationToken`. Replace `RegisterAsync(callback).WaitAsync(stoppingToken)`, which only stopped waiting, with `RegisterAsync(callback, stoppingToken)`.
* `AddMsgHandler` throws after `RegisterAsync`. Replace `(await subscriber.RegisterAsync(callback)).AddMsgHandler(handler)` with `await subscriber.AddMsgHandler(handler).RegisterAsync(callback)`.
* `Handler<T>` is obsolete, but still works. Use `MessageHandler<T>`, which is asynchronous: `(message, cancellationToken) => Task.FromResult(message)`. If you also use the `Handler<T>` of `FastCSharp.Publisher` in the same file, the compiler can't tell them apart: add `using PublisherHandler = FastCSharp.Publisher.Handler<Order>;`.
* The package depends on FastCSharp.CircuitBreaker, so that `AbstractSubscriber<T>` may wrap the callback with an `ICircuitBreaker`. It is only used if one is given.
* Mocks and other implementations of the interface need the new `RegisterAsync` and `AddMsgHandler`. Those that extend `AbstractSubscriber<T>` need the new `_RegisterAsync`.
