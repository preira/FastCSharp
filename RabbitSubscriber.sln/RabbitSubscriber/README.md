# FastCSharp's RabbitMQ Subscriber  
RabbitSubscriber provides a simple approach for subscribing to a RabbitMQ queue.  
It is a wrapper around the [RabbitMQ.Client](https://www.nuget.org/packages/RabbitMQ.Client/) library.

## Usage  
Create a new worker project.
```Console
dotnet new worker -o BasicSubscriber
cd .\BasicSubscriber\
dotnet add package FastCSharp.RabbitSubscriber
```

Add the following configuration to `appsettings.json`.  
```json
  "RabbitConfig": {
    "Connections": {
      "MAIN": { "HostName": "localhost", "UserName": "guest", "Password": "guest" }
    },
    "Subscribers": [
      {
        "Connection": "MAIN",
        "Queues": { "DIRECT_QUEUE": { "Name": "test.direct.q", "PrefetchCount": 1 } }
      }
    ]
  }
```

Go to the Rabbit Management UI and create a new queue named `test.direct.q`. You may bind it to the `amq.direct` exchange if you want to publish messages with a Publisher.

Replace the code in `Program.cs` with the one below.  
```csharp   
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddRabbitSubscriber<string>(builder.Configuration, "DIRECT_QUEUE");
builder.Services.AddHostedService<Worker>();
builder.Build().Run();
```
Replace the code in `Worker.cs` with the one below.  
```csharp
using FastCSharp.Subscriber;

public class Worker(ISubscriber<string> subscriber, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await subscriber.RegisterAsync((message) =>
        {
            logger.LogInformation("Received {Message}", message);
            return Task.FromResult(true);
        }, stoppingToken);
    }
}
```
`RegisterAsync` keeps trying until the broker and the queue are available, whatever the error, including wrong credentials. Each attempt that fails is logged as an error. The `stoppingToken` makes it give up when the application stops.  

The callback may also receive a `CancellationToken`, and the messages may be changed or checked before by a `MessageHandler<T>`. See [FastCSharp.Subscriber](https://github.com/preira/FastCSharp/blob/main/Subscriber.sln/Subscriber/README.md).  

All set. Run the project with `dotnet run`.  

Now you can go to the Rabbit Management UI and publish a message to the `test.direct.q` queue. Remember to enclose the message in double quotes (e.g. `"Hello World"`).

### Several queues with the same message type
Register each queue and choose one with its key:  
```csharp
public class Worker([FromKeyedServices("DIRECT_QUEUE")] ISubscriber<string> subscriber) : BackgroundService
```

## Configuration
See [FastCSharp.RabbitCommon](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md) for the whole configuration: several clusters, several virtual hosts and other kinds of credentials, such as OAuth 2 tokens.  

## Failures
| What happens | What the subscriber does |
|---|---|
| The callback returns `true` | The message is removed from the queue |
| The callback returns `false`, or throws | The message returns to the queue and counts towards its delivery limit |
| The callback throws a `ResourceUnavailableException`, including `CircuitException` and `OpenCircuitException` | The message returns to the queue **without** counting towards its delivery limit |
| The message can't be read, or the callback throws `UnauthorizedAccessException` | The message is rejected for good |
| The connection is lost | It is recovered automatically and the subscriber keeps consuming, unless it was unsubscribed |
| Only the channel is closed, or the queue is deleted | It tries again every 5 seconds, as when starting, unless it was unsubscribed. The health is unhealthy meanwhile |
| The subscriber is disposed, or the application stops, while the callback is running | It waits for it up to 5 seconds. If the callback is cancelled by its `CancellationToken`, the message returns to the queue **without** counting towards its delivery limit. If it doesn't end in time, the message is delivered again, and counts |

The subscriber doesn't limit the attempts nor waits between them: that is up to the queue. **Set a delivery limit and a dead letter exchange**, as described in [Topology](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology).  

A warning is logged every 5 times that a message is delivered again. To change it set `RedeliveriesPerWarning` in the queue to a number lower than its delivery limit, or to 0 to disable it.  

## Concurrency and `PrefetchCount`
**Each subscriber processes one message at a time**, in the order in which they are delivered. To process more at the same time, run more subscribers of the same queue, such as more instances of the application. The order between them isn't guaranteed.  

`PrefetchCount` isn't the number of messages that are processed at the same time. It is how many the broker delivers in advance, so that the next one is already there when the previous one ends. It is 10 by default.  
* Use 1 if the messages take long to process, so that they don't wait in a busy subscriber while another one is free.
* Use more if they take less than the time to reach the broker.
* With 0 there is no limit in the subscriber. In our tests with RabbitMQ 4.4 the broker delivered 2000.

**The broker closes the channel if a message isn't acknowledged in time**, [30 minutes by default](https://www.rabbitmq.com/docs/consumers#acknowledgement-timeout). That includes the time it waits for the previous ones in the subscriber: with 10, each one may take almost 3 minutes. The subscriber recovers, but the message is delivered again. If one message alone may take longer, change that limit in the queue.  

When the subscriber is paused or disposed, the messages that were delivered in advance return to the queue, without counting towards their delivery limit.  

## Adding a Circuit Breaker

Add the following package to the project:
```Console
dotnet add package FastCSharp.CircuitBreaker
```

Add the following configuration to `appsettings.json`.  
```json
  "CircuitBreaker": {
    "Type": "EventDrivenCircuitBreaker",
    "Strategy": { "Type": "FailureThresholdStrategy", "Threshold": 5 },
    "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:05" }
  }
```
Register the circuit breaker in `Program.cs`.  
```csharp
builder.Services.AddCircuitBreaker(builder.Configuration);
```
Replace the code in `Worker.cs` with the one below.  
```csharp
using FastCSharp.Circuit.Breaker;
using FastCSharp.Subscriber;

public class Worker(ISubscriber<string> subscriber, IEventDrivenCircuitBreaker circuit, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        circuit.OnOpen += async (sender) => await subscriber.UnSubscribeAsync();
        circuit.OnReset += async (sender) => await subscriber.ResetAsync();

        var onMessage = circuit.WrapAsync<bool, string?>((message) =>
        {
            logger.LogInformation("Received {Message}", message);
            return Task.FromResult(true);
        });
        await subscriber.RegisterAsync((message) => onMessage(message), stoppingToken);
    }
}
```

#### Don't lose messages while the resource is down
Every time that the circuit tests the resource, a message is delivered and, if the resource is still down, returns to the queue. Throw a `CircuitException` when the resource is to blame, so that a long failure doesn't exhaust the delivery limit of that message:  
```csharp
var onMessage = circuit.WrapAsync<bool, Order?>(async (order) =>
{
    try
    {
        await client.SendAsync(order);
        return true;
    }
    catch (HttpRequestException e)
    {
        throw new CircuitException("The orders API is down", e);
    }
});
```
* Any other exception counts towards the limit, since the message itself may be the cause. With a limit of 20 and a backoff of 5 seconds, that is less than 2 minutes.
* Don't throw it for errors caused by the message: it would be delivered forever.
* Don't return `false` when the resource is to blame. It counts towards the limit, and the circuit breaker takes it as a success, so the circuit doesn't open and the message is delivered again at once. When the limit is exceeded, the message goes to the dead letter exchange or, if there is none, is lost.
* While the circuit is open the messages aren't processed, so they never count.
* This needs RabbitMQ 4.3 or later. See [What counts towards the delivery limit](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#what-counts-towards-the-delivery-limit).

### Breaking down subscriber flux control 

The subscriber can be stopped by calling:
```csharp 
await subscriber.UnSubscribeAsync();
```
This is a useful callback when a circuit breaker is triggered and the ```OnOpen``` event is fired.  

The subscriber stays stopped until `ResetAsync` is called, even if it was still waiting for the queue or recovering the connection. In that case, the pending `RegisterAsync` ends.  

The subscriber can be reset by calling:
```csharp 
await subscriber.ResetAsync();
```
This is a useful callback when a circuit breaker is triggered and the ```OnReset``` event is fired.  


Check the FastCSharp.CircuitBreaker package for more information on circuit breakers.  

## Health
`ReportHealthStatusAsync` is healthy while the subscriber is consuming, or paused with `UnSubscribeAsync`, which is told in the description. It is unhealthy without a connection, without the queue, or if the broker cancelled the consumer, until the subscriber recovers. It waits 5 seconds at most for the broker.  

`IsHealthy` does the same but blocks the thread meanwhile.  

## Migrating to 4.0
* `RegisterAsync` accepts a `CancellationToken`, handlers are now `MessageHandler<T>`, and must be added before `RegisterAsync`. See [Migrating FastCSharp.Subscriber](https://github.com/preira/FastCSharp/blob/main/Subscriber.sln/Subscriber/README.md#migrating-to-40).
* `IsHealthy` is `false` when the subscriber isn't paused and isn't consuming, such as after the queue was deleted.
* **`PrefetchCount` is 10 by default, instead of unlimited.** Set it to 0 to keep the previous behaviour.
* The subscriber also recovers when only the channel is closed, or the queue is deleted and created again.
* Disposing a subscriber waits up to 5 seconds for the message that is being processed, and acknowledges it. Before, it was delivered again.
* Pausing stops at once: the messages that were delivered in advance return to the queue, instead of being processed.
* Subscribers are only available through dependency injection and there is no factory: replace `new RabbitSubscriberFactory(...)` and `NewSubscriber<T>("QUEUE")` with `services.AddRabbitSubscriber<T>(configuration, "QUEUE")`, and inject `ISubscriber<T>`. The container disposes it.
* The section `RabbitSubscriberConfig` was replaced with `RabbitConfig`. Move the hosts and credentials to `Connections`, `VirtualHost` to `VHost` in `Subscribers`, and the queues to `Subscribers`.
* `ChannelMax` was being ignored when set in the configuration and is now applied.
* The subscriber recovers from a lost connection by itself. If you had a watch dog calling `ResetAsync`, you may remove it, or set `"AutomaticRecoveryEnabled": false` in the connection to keep it in charge.
* Failed messages return to the queue with `basic.reject` instead of `basic.nack`, which stopped counting towards the delivery limit in RabbitMQ 4.3. Only a `ResourceUnavailableException` still uses `basic.nack`.
* A `JsonException` thrown by the callback returns the message to the queue, like any other error. Only a message that can't be read itself is rejected for good.
* Only quorum queues are supported.
* `NetworkRecoveryInterval` defaults to the RabbitMQ.Client value, 5 seconds, instead of 10.
* .NET 10 is required.
