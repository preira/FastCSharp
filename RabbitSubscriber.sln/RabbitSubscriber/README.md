# FastCSharp.RabbitSubscriber  
Consume RabbitMQ queues in a .NET background service without handling channels, acknowledgements or reconnections yourself. It is built on the official [RabbitMQ.Client](https://www.nuget.org/packages/RabbitMQ.Client/) library.  

* Acknowledges, returns to the queue or rejects each message, [according to what your callback does](#failures).
* Waits for the broker and the queue when the application starts, and recovers when the connection is lost.
* Pauses while a resource is down, if you choose a [circuit breaker](#adding-a-circuit-breaker).
* Reports its [health](#health), with the reason.

**Requires .NET 10, RabbitMQ 4.3 or later**, and [quorum queues](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology).  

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

Go to the Rabbit Management UI and create a new queue named `test.direct.q`, of the type `quorum`. You may bind it to the `amq.direct` exchange if you want to publish messages with a Publisher.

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

To use a `DbContext`, or any other service with a scope, see [Services with a scope](https://github.com/preira/FastCSharp/blob/main/Subscriber.sln/Subscriber/README.md#services-with-a-scope-such-as-a-dbcontext).  

### Several queues with the same message type
Register each queue and choose one with its key:  
```csharp
public class Worker([FromKeyedServices("DIRECT_QUEUE")] ISubscriber<string> subscriber) : BackgroundService { ... }
```

## Configuration
See [FastCSharp.RabbitCommon](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md) for the whole configuration: several clusters, several virtual hosts and other kinds of credentials, such as OAuth 2 tokens.  

## Failures
| What happens | What the subscriber does |
|---|---|
| The callback returns `true` | The message is removed from the queue |
| The callback returns `false`, or throws | The message returns to the queue and counts towards its delivery limit |
| The callback throws a `ResourceUnavailableException`, including `CircuitException` and `OpenCircuitException` | The message returns to the queue **without** counting towards its delivery limit, and the subscriber stops consuming for the time in its `RetryAfter`, if it is set, as in an `OpenCircuitException` |
| The message can't be read, or the callback throws `InvalidMessageException` or `UnauthorizedAccessException` | The message is rejected for good. **.NET also throws `UnauthorizedAccessException` when a file can't be accessed**: catch it there, or the message is lost |
| The callback succeeds but the message can't be acknowledged, e.g. because the channel was closed | The message is delivered again. A warning tells it |
| The message has a `content-type` that isn't JSON, such as `application/xml` | The message is rejected for good, even if its body is JSON. See [Format](#format) |
| The connection is lost | It is recovered automatically and the subscriber keeps consuming, unless it was unsubscribed. **With `"AutomaticRecoveryEnabled": false` it stops consuming**, and is `Unhealthy`, until your application calls `ResetAsync`. See [Connection loss](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#connection-loss) |
| Only the channel is closed, or the queue is deleted | It tries again every 5 seconds, as when starting, unless it was unsubscribed. The health is unhealthy meanwhile |
| The subscriber is disposed, or the application stops, while the callback is running | It waits for it up to 5 seconds. If the callback is cancelled by its `CancellationToken`, the message returns to the queue **without** counting towards its delivery limit. If it doesn't end in time, the message is delivered again, and counts. See [Stopping](#stopping) |

Except when there is a `RetryAfter`, the subscriber doesn't limit the attempts nor waits between them: that is up to the queue. **Set a delivery limit and a dead letter exchange**, as described in [Topology](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology).  

**Without a circuit breaker, even a short failure exhausts that limit.** The failed messages are delivered again at once, so 20 attempts take a fraction of a second. In our test, with the database down for half a second, the 5 messages in the queue were all given up on and, without a dead letter exchange, lost. To avoid it, choose one or more:  
* **Make the broker wait between attempts**, with `delayed-retry-type` in the queue. In our test, with the resource down for 5 seconds and a wait that grows from 500 ms, the 5 were processed after 25 attempts in all. Only the messages that failed wait.
* Use a [circuit breaker](#adding-a-circuit-breaker), which stops all the messages meanwhile.
* Throw a `ResourceUnavailableException` when the resource is to blame, which doesn't count.

A warning is logged every 5 times that a message is delivered again. To change it set `RedeliveriesPerWarning` in the queue to a number lower than its delivery limit, or to 0 to disable it.  

## Format
**Messages are read as JSON, in UTF-8.** Anyone may publish to a queue, so the `content-type` property is checked first:  

| `content-type` | The message |
|---|---|
| None, as in the previous versions of FastCSharp.RabbitPublisher | Is assumed to be JSON |
| `application/json`, `text/json`, or ending in `+json`, such as `application/cloudevents+json` | Is read |
| `text/plain` | Is read, since some libraries, such as [Spring AMQP](https://docs.spring.io/spring-amqp/reference/amqp/message-converters.html), set it by default when they are given a text, even if it is JSON |
| Any other | Is rejected for good: it goes to the dead letter exchange or, if there is none, **is lost**. An error is logged, with the `content-type` |

A message that is read and isn't valid JSON is also rejected for good.  

**Check what the other publishers of your queues set**, such as `application/octet-stream`.  

## Stopping
**Use the `CancellationToken` that the callback receives**, so that the application stops at once. It is cancelled when the subscriber is disposed:  
```csharp
await subscriber.RegisterAsync(async (order, token) => { await client.SendAsync(order, token); return true; }, stoppingToken);
```
A callback that ignores it is given 5 seconds to end. **The container disposes the subscribers one after another, so those times add up**: 4 busy subscribers took 20 seconds in our test, and less than 1 when the callback used the token. Take it into account in the time that your host gives the application to stop, such as `terminationGracePeriodSeconds` in Kubernetes, 30 seconds by default.  

## Concurrency and `PrefetchCount`
**Each subscriber processes one message at a time.** To process more at the same time, run more subscribers of the same queue, such as more instances of the application.  

**The order of the messages isn't guaranteed.** It changes when a message fails and is delivered again, when the subscriber is paused, when the connection is lost, or with several subscribers. If your application needs an order, it has to ensure it, e.g. with a version or a sequence number in the message, to ignore or postpone the ones out of order.  

`PrefetchCount` isn't the number of messages that are processed at the same time. It is how many the broker delivers in advance, so that the next one is already there when the previous one ends. **It is required**, because the right value depends on how long your callback takes and how far the broker is. Without it the application doesn't start.  

Messages per second in our tests, with a callback that does nothing:  

| Time to reach the broker and back | 1 | 10 | 100 | 0, no limit |
|---|---|---|---|---|
| 1 ms | 128 | 565 | 4569 | 18959 |
| 69 ms | 15 | 133 | 1316 | 21979 |

* Use 1 if the messages take long to process, so that they don't wait in a busy subscriber while another one is free.
* Use more if they take less than the time to reach the broker. Start with that time divided by how long a message takes to process, and measure.
* With 0 there is no limit in the subscriber. In our tests with RabbitMQ 4.4 the broker delivered 2000.

**The broker closes the channel if a message isn't acknowledged in time**, [30 minutes by default](https://www.rabbitmq.com/docs/consumers#acknowledgement-timeout). That includes the time it waits for the previous ones in the subscriber: with 10, each one may take almost 3 minutes. The subscriber recovers, but the message is delivered again. If one message alone may take longer, change that limit in the queue.  

When the subscriber is paused or disposed, the messages that were delivered in advance return to the queue, without counting towards their delivery limit.  

## Adding a Circuit Breaker
**The subscriber has no circuit breaker unless you add one.** Both choices have risks:  
* **Without it**, while a resource is down the same messages are delivered over and over, about 150 times per second in our test. Those that throw a `ResourceUnavailableException` don't count towards the delivery limit, so it only ends when the resource is back.
* **With it**, an intermittent failure may stop all the messages, including the ones that don't need that resource. In our test, 10% of failures with a `Threshold` of 0 and a backoff of 5 seconds left 3 messages per second of about 1000. With a `Threshold` of 5 it made no difference.

Choose the settings with the data of your application. See [Should you use one?](https://github.com/preira/FastCSharp/blob/main/CircuitBreaker.sln/CircuitBreaker/README.md#should-you-use-one)  

Without a circuit breaker, the application may also tell how long to wait, e.g. after an HTTP 429:  
```csharp
throw new ResourceUnavailableException("The orders API is busy") { RetryAfter = TimeSpan.FromSeconds(10) };
```

Add the following package to the project:
```Console
dotnet add package FastCSharp.CircuitBreaker
```

Add the following configuration to `appsettings.json`.  
```json
  "CircuitBreaker": {
    "Strategy": { "Type": "FailureThresholdStrategy", "Threshold": 5 },
    "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:05" }
  }
```
Register the circuit breaker in `Program.cs`.  
```csharp
builder.Services.AddCircuitBreaker(builder.Configuration);
```
Then there are two ways to use it:  

| | In the configuration of the queue | In the code |
|---|---|---|
| The worker | Doesn't change | Wraps the callback |
| What is protected | The whole callback | What you wrap, such as a single HTTP request |
| Several resources in the same callback | A single circuit for all | One for each |
| To add, remove or replace it | Change the configuration, among the ones that are registered | Change the code |

Both pause the subscriber while the circuit is open. They may be used in the same application, in different queues.  

#### In the configuration of the queue
Name the circuit breaker, which is the section given to `AddCircuitBreaker`, `CircuitBreaker` by default:  
```json
"Queues": { "DIRECT_QUEUE": { "Name": "test.direct.q", "PrefetchCount": 1, "CircuitBreaker": "CircuitBreaker" } }
```
* Without it there is none. To remove it in one environment, set it to an empty text, e.g. with `RabbitConfig__Subscribers__0__Queues__DIRECT_QUEUE__CircuitBreaker=`.
* If it isn't registered, the application doesn't start.
* Queues with the same name share the circuit. Do it only if they need the same resource.
* The `MessageHandler<T>` are outside the circuit: if one fails, it doesn't count.
* It may be [the one of another library](https://github.com/preira/FastCSharp/blob/main/CircuitBreaker.sln/CircuitBreaker/README.md#other-libraries).
* Avoid a `BlockingCircuitBreaker`: it waits with the message, instead of pausing the subscriber.
* **The callback still has to tell who is to blame.** Unless it throws a `CircuitException`, a failure counts towards the delivery limit of the message. See [Choosing the exception](#choosing-the-exception).

If the callback was already wrapped, remove it from the code. If you forget, nothing breaks: the same circuit counts each message once.  

#### In the code
Replace the code in `Worker.cs` with the one below.  
```csharp
using FastCSharp.Circuit.Breaker;
using FastCSharp.Subscriber;

public class Worker(ISubscriber<string> subscriber, ICircuitBreaker circuit, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var onMessage = circuit.WrapAsync<bool, string?>((message) =>
        {
            logger.LogInformation("Received {Message}", message);
            return Task.FromResult(true);
        });
        await subscriber.RegisterAsync((message) => onMessage(message), stoppingToken);
    }
}
```

While the circuit is open the subscriber stops consuming, and resumes by itself at the end of the backoff. That only happens if the `OpenCircuitException` leaves the callback.  

**The [events](https://github.com/preira/FastCSharp/blob/main/CircuitBreaker.sln/CircuitBreaker/README.md#events) of the circuit breaker are still there**, for alerts, alternatives or anything else that your application does when the circuit opens and resets. They may also pause and resume the subscriber, as before.  

If only some messages need that resource, catch the `OpenCircuitException` and throw a `ResourceUnavailableException` without `RetryAfter`: the others don't wait, but those are delivered over and over.  

**Don't catch all the exceptions to return `false`.** The subscriber wouldn't know that the circuit is open, and would keep receiving messages that count towards the delivery limit. In our test, 5 messages were lost in 3 seconds. Let the exceptions leave the callback: the subscriber logs them.  

#### Choosing the exception
**If you notice problems by the dead letter queue, a `CircuitException` hides them**: its message never gets there. Both open the circuit, so the choice is yours:  

| The callback throws | Opens the circuit | Counts towards the delivery limit |
|---|---|---|
| `CircuitException`, or another `ResourceUnavailableException` | Yes | No: the message waits in the queue as long as it takes |
| Any other, such as the original `HttpRequestException` | Yes | Yes: after the limit it goes to the dead letter exchange or, if there is none, **is lost** |
| `InvalidMessageException` | No | It is rejected at once |

While the circuit is open the messages aren't tried, so they don't count in any case.  

If you choose `CircuitException`, notice the problem in another way: the health of the circuit, its `OnOpen` event, the number of messages in the queue, or the warnings in the log. The warning about messages that are delivered again doesn't help, since it uses the same count.  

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
* Don't throw it for errors caused by the message: it would be delivered forever. If the message will never be accepted, throw an `InvalidMessageException`, which the circuit ignores.
* A timeout of your own, or of `HttpClient`, counts towards the limit like any other exception, since the message may be the cause.
* Don't return `false` when the resource is to blame. It counts towards the limit, and the circuit breaker takes it as a success, so the circuit doesn't open and the message is delivered again at once. When the limit is exceeded, the message goes to the dead letter exchange or, if there is none, is lost.
* While the circuit is open the messages aren't processed, so they never count.
* See [What counts towards the delivery limit](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#what-counts-towards-the-delivery-limit).

### Breaking down subscriber flux control 

The subscriber can be stopped by calling:
```csharp 
await subscriber.UnSubscribeAsync();
```
This is useful to stop a subscriber that doesn't use the circuit breaker itself, when the ```OnOpen``` event is fired.  

The subscriber stays stopped until `ResetAsync` is called, even if it was still waiting for the queue or recovering the connection. In that case, the pending `RegisterAsync` ends.  

The subscriber can be reset by calling:
```csharp 
await subscriber.ResetAsync();
```
This is useful when the ```OnReset``` event is fired, but not with ```OnClose```, which would never be: the circuit only closes after processing a message. It also ends the wait for a resource.  


Check the FastCSharp.CircuitBreaker package for more information on circuit breakers.  

## Health
`ReportHealthStatusAsync` tells the state and the reason, in a report named after the message and the key of the queue, such as `RabbitSubscriber<Order> [ORDERS_Q]`:  

| Status | When | Description |
|---|---|---|
| `Unhealthy` | `RegisterAsync` wasn't called yet, or was cancelled | `The subscriber wasn't started: ...` |
| `Unhealthy` | `RegisterAsync` is still trying | `Starting since ...`, with what is missing and the last error |
| `Healthy` | It is consuming | `Consuming.` |
| `Healthy` | It was paused with `UnSubscribeAsync`, and is able to resume | `The subscriber is paused.` |
| `Degraded` | It is waiting for a resource, because of a `RetryAfter` or an open circuit | `The subscriber is waiting until ...`, with the message of the exception |
| `Unhealthy` | It lost the connection, the channel or the queue, or the broker doesn't answer in 5 seconds | `Not consuming. ...`, with the reason |

The description also tells since when the current message is being processed, and how many attempts failed in a row. **They don't change the status**: `Healthy` means that it is consuming, and not that the messages are being processed successfully. How long is too long, or how many are too many, depends on your application.  

If you pause the subscriber with the events of a circuit breaker, it is `Healthy` meanwhile. Notice the problem in the health of the circuit breaker.  

`IsHealthy` is `false` only when the status is `Unhealthy`, and blocks the thread meanwhile.  

### Report the subscriber that is consuming
**Each injected `ISubscriber<T>` is a new one.** If you inject it in the health endpoint, it is always `Unhealthy`, because no one called its `RegisterAsync`. Ask the worker instead:  
```csharp
public class Worker(ISubscriber<string> subscriber) : BackgroundService
{
    public Task<IHealthReport> ReportHealthStatusAsync() => subscriber.ReportHealthStatusAsync();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        subscriber.RegisterAsync(message => Task.FromResult(true), stoppingToken);
}
```
```csharp
builder.Services.AddSingleton<Worker>();
builder.Services.AddHostedService(services => services.GetRequiredService<Worker>());
...
app.MapGet("/health", async (Worker worker) => (await worker.ReportHealthStatusAsync()).Summarize());
```

### While the application starts
**The subscriber is `Unhealthy` until it consumes. What your application answers meanwhile to a monitoring system is up to you**, since only you know how long it takes to start and what it can do without the broker. Your code knows when it started: when `RegisterAsync` finishes. See [why](https://github.com/preira/FastCSharp/blob/main/docs/adr/0002-the-application-decides-how-to-answer-a-monitoring-system.md).  

Call `RegisterAsync` in the `ExecuteAsync` of a `BackgroundService`, as above, and not in the `StartAsync` of an `IHostedService`. `StartAsync` keeps the application from starting until the broker and the queue are available, so a web application doesn't answer any request, including the ones of a monitoring system, which may restart it.  

Don't restart the application because the subscriber is `Unhealthy`. See [Using it in a monitoring system](https://github.com/preira/FastCSharp/blob/main/Observability.sln/Observability/README.md#using-it-in-a-monitoring-system).  

## Migrating to 4.0
**RabbitMQ 4.3 or later is required.** Update both at about the same time: with the previous versions of this library and RabbitMQ 4.3, a message that always fails never reaches the delivery limit, and is delivered forever.  

### What counts towards the delivery limit
**Check this if you count on the dead letter queue to notice problems.** What changes depends on the version of RabbitMQ that you had, since 4.3 changed `basic.nack`:  

| What the callback does | Before, RabbitMQ up to 4.2 | Before, RabbitMQ 4.3 or later | Now |
|---|---|---|---|
| Throws a `CircuitException` or an `OpenCircuitException` | Counts | Doesn't count | **Doesn't count** |
| Fails in any other way | Counts | Doesn't count | Counts |

So, when you update the library and RabbitMQ, the messages that fail with a `CircuitException` **no longer get to the dead letter queue**. To keep it, throw another exception. See [Choosing the exception](#choosing-the-exception).  

### From the factory to dependency injection
**Each call to `NewSubscriber<T>("KEY")` becomes `GetRequiredKeyedService<ISubscriber<T>>("KEY")`**, which also creates a new subscriber each time. Before that, register each queue once. Callbacks stay the same.  

| Before | Now |
|---|---|
| `new RabbitSubscriberFactory(configuration, loggerFactory)` | `services.AddRabbitSubscriber<Order>(configuration, "ORDERS_Q")`, once per queue and type of message |
| `factory.NewSubscriber<Order>("ORDERS_Q")` | Inject `ISubscriber<Order>` or, with several queues of the same type, `[FromKeyedServices("ORDERS_Q")] ISubscriber<Order>` |
| The same, several times or with a key only known at run time | `services.GetRequiredKeyedService<ISubscriber<Order>>(key)` |
| `subscriber.Register(callback)` | `await subscriber.RegisterAsync(callback, stoppingToken)` |
| `using`, or `subscriber.Dispose()` | Nothing: the container does it |

**A worker** that created its subscriber:  
```csharp
// Before
public class OrdersWorker(IConfiguration configuration, ILoggerFactory loggerFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new RabbitSubscriberFactory(configuration, loggerFactory);
        using var subscriber = factory.NewSubscriber<Order>("ORDERS_Q");
        subscriber.Register(ProcessAsync);
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}

// Now, with builder.Services.AddRabbitSubscriber<Order>(builder.Configuration, "ORDERS_Q")
public class OrdersWorker(ISubscriber<Order> subscriber) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => subscriber.RegisterAsync(ProcessAsync, stoppingToken);
}
```

**Several subscribers of the same queue**, to process messages at the same time:  
```csharp
// Before
for (var i = 0; i < 4; i++) factory.NewSubscriber<Order>("ORDERS_Q").Register(ProcessAsync);

// Now
public class OrdersWorker(IServiceProvider services) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var i = 0; i < 4; i++)
        {
            await services.GetRequiredKeyedService<ISubscriber<Order>>("ORDERS_Q").RegisterAsync(ProcessAsync, stoppingToken);
        }
    }
}
```

**An application without a host**, such as a console:  
```csharp
// Before
var factory = new RabbitSubscriberFactory(configuration, loggerFactory);
using var subscriber = factory.NewSubscriber<Order>("ORDERS_Q");
subscriber.Register(ProcessAsync);

// Now
await using var services = new ServiceCollection()
    .AddLogging(logging => logging.AddConsole())
    .AddRabbitSubscriber<Order>(configuration, "ORDERS_Q")
    .BuildServiceProvider();
var subscriber = services.GetRequiredService<ISubscriber<Order>>();
await subscriber.RegisterAsync(ProcessAsync);
```

**The configuration** also changes, besides what is described below:  
* Several factories, each with its configuration file, become several entries in `Subscribers`, in the same section. **The keys of the queues must be unique among all of them**: if two virtual hosts have a `DIRECT_QUEUE`, rename one, here and in the code.
* Unknown settings are rejected when the application starts. Remove `PrefetchSize`, and replace `HeartbeatTimeout`, which was ignored, with `Heartbeat` in the connection.
* To keep a circuit breaker in the `Options` of a queue, register it with the whole path: `AddCircuitBreaker(configuration, "RabbitConfig:Subscribers:0:Queues:DIRECT_QUEUE:Options:CircuitBreaker")`.

### Other changes
* `RegisterAsync` accepts a `CancellationToken`, handlers are now `MessageHandler<T>`, and must be added before `RegisterAsync`. See [Migrating FastCSharp.Subscriber](https://github.com/preira/FastCSharp/blob/main/Subscriber.sln/Subscriber/README.md#migrating-to-40).
* `IsHealthy` is `false` when the subscriber isn't paused nor waiting for a resource and isn't consuming, such as after the queue was deleted.
* The health report is named after the message and the queue, instead of ``RabbitSubscriber`1``, and its description tells the reason. Update the alerts that use them.
* The health is `Degraded` while the subscriber waits for a resource.
* **A message with a `content-type` that isn't JSON is rejected for good**, even if its body is JSON. Before, the `content-type` was ignored. Check what the other publishers of your queues set. See [Format](#format).
* **`PrefetchCount` is required.** Set it to 0 to keep the previous behaviour when it was missing. See [how to choose it](#concurrency-and-prefetchcount).
* The subscriber also recovers when only the channel is closed, or the queue is deleted and created again.
* Disposing a subscriber waits up to 5 seconds for the message that is being processed, and acknowledges it. Before, it was delivered again. See [Stopping](#stopping).
* While a circuit is open, the subscriber stops consuming by itself, instead of receiving the same message over and over. **The events of the circuit breaker are still there**, and those that pause the subscriber still work. If you choose to stop pausing it with them, check first that the callback doesn't catch the `OpenCircuitException`, such as in `catch (Exception) { return false; }`: the messages would exceed the delivery limit in seconds, and go to the dead letter exchange or, if there is none, be lost.
* An `InvalidMessageException` rejects the message for good.
* Pausing stops at once: the messages that were delivered in advance return to the queue, instead of being processed. They may be delivered in another order.
* Subscribers are only available through dependency injection and there is no factory. See [From the factory to dependency injection](#from-the-factory-to-dependency-injection).
* The section `RabbitSubscriberConfig` was replaced with `RabbitConfig`. Move the hosts and credentials to `Connections`, `VirtualHost` to `VHost` in `Subscribers`, and the queues to `Subscribers`.
* `ChannelMax` was being ignored when set in the configuration and is now applied.
* The subscriber recovers from a lost connection by itself. If you had a watch dog calling `ResetAsync`, you may remove it, or set `"AutomaticRecoveryEnabled": false` in the connection to keep it in charge.
* Failed messages return to the queue with `basic.reject` instead of `basic.nack`, which stopped counting towards the delivery limit in RabbitMQ 4.3. Only a `ResourceUnavailableException` still uses `basic.nack`. See above what changes.
* A `JsonException` thrown by the callback returns the message to the queue, like any other error. Only a message that can't be read itself is rejected for good.
* Only quorum queues are supported.
* `NetworkRecoveryInterval` defaults to the RabbitMQ.Client value, 5 seconds, instead of 10.
* .NET 10 is required.
