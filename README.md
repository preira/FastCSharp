# FastCSharp
[![Build and tests](https://github.com/preira/FastCSharp/actions/workflows/sonar.yml/badge.svg?branch=main)](https://github.com/preira/FastCSharp/actions/workflows/sonar.yml)
[![Quality gate](https://sonarcloud.io/api/project_badges/measure?project=preira_FastCSharp&metric=alert_status)](https://sonarcloud.io/summary/new_code?id=preira_FastCSharp)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=preira_FastCSharp&metric=coverage)](https://sonarcloud.io/summary/new_code?id=preira_FastCSharp)

FastCSharp is a set of .NET libraries for services that depend on things that fail: a message broker, an HTTP API, a database. They publish and consume RabbitMQ messages, stop calling what is down, share expensive connections and report what isn't healthy. Each one is a NuGet package that works on its own, is set up with dependency injection and, except for the smallest ones, is configured in `appsettings.json`.  

## Which package do I need?
| I want to | Install |
|---|---|
| Publish messages to RabbitMQ, and know whether the broker accepted them | [FastCSharp.RabbitPublisher](RabbitPublisher.sln/RabbitPublisher/README.md) |
| Process the messages of a RabbitMQ queue in a background service | [FastCSharp.RabbitSubscriber](RabbitSubscriber.sln/RabbitSubscriber/README.md) |
| Stop calling an API or a database that is down, and try again later | [FastCSharp.CircuitBreaker](CircuitBreaker.sln/CircuitBreaker/README.md) |
| Reuse connections, or other objects that are expensive to create | [FastCSharp.Pool](Pool.sln/Pool/README.md) |
| Show the health of all of these in the health checks of ASP.NET Core | [FastCSharp.HealthChecks](HealthChecks.sln/HealthChecks/README.md) |
| Report the health of my own components in the same way | [FastCSharp.Observability](Observability.sln/Observability/README.md) |
| Publish or process messages in a library that doesn't depend on RabbitMQ | [FastCSharp.Publisher](Publisher.sln/Publisher/README.md) or [FastCSharp.Subscriber](Subscriber.sln/Subscriber/README.md) |

## Quick start
An API that publishes orders to RabbitMQ, and a background service that processes them. You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Docker.  

Start RabbitMQ, wait for it, create a queue and bind it to an exchange:  
```Console
docker run -d --name rabbitmq -p 127.0.0.1:5672:5672 rabbitmq:4-management
docker exec rabbitmq bash -c "until (echo > /dev/tcp/localhost/15672) 2> /dev/null; do sleep 1; done"
docker exec rabbitmq rabbitmqadmin declare queue --name orders.q --type quorum
docker exec rabbitmq rabbitmqadmin declare binding --source amq.direct --destination-type queue --destination orders.q --routing-key orders.q
```
Create the application:  
```Console
dotnet new web -o Orders
cd Orders
dotnet add package FastCSharp.RabbitPublisher
dotnet add package FastCSharp.RabbitSubscriber
```
Add the configuration to `appsettings.json`:  
```json
"RabbitConfig": {
  "Connections": {
    "MAIN": { "HostName": "127.0.0.1" }
  },
  "Publishers": [
    { "Connection": "MAIN", "Destinations": { "NEW_ORDERS": { "Exchange": "amq.direct", "Queue": "orders.q" } } }
  ],
  "Subscribers": [
    { "Connection": "MAIN", "Queues": { "ORDERS_Q": { "Name": "orders.q", "PrefetchCount": 1 } } }
  ]
}
```
Replace the code in `Program.cs`:  
```csharp
using FastCSharp.Publisher;
using FastCSharp.Subscriber;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRabbitPublisher<Order>(builder.Configuration);
builder.Services.AddRabbitSubscriber<Order>(builder.Configuration, "ORDERS_Q");
builder.Services.AddHostedService<OrdersWorker>();

var app = builder.Build();
app.MapGet("/order/{id}", async (int id, IAsyncPublisher<Order> publisher) =>
{
    var result = await publisher.To("NEW_ORDERS").PublishAsync(new Order(id));
    return result ? "Published" : $"Not published: {result.Status}";
});
app.Run();

public record Order(int Id);

public class OrdersWorker(ISubscriber<Order> subscriber, ILogger<OrdersWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => subscriber.RegisterAsync(order =>
    {
        logger.LogInformation("Received {Order}", order);
        // true removes the message from the queue. With false, or an exception, it is delivered again.
        return Task.FromResult(true);
    }, stoppingToken);
}
```
Run it with `dotnet run --urls http://localhost:5000` and visit http://localhost:5000/order/1. The browser shows `Published`, and the console `Received Order { Id = 1 }`. To remove RabbitMQ, run `docker rm -f -v rabbitmq`.  

**Next, see [FastCSharp by example](https://github.com/preira/FastCSharp.TestRabbitImpl)**: 15 small applications that answer one question each, such as how to use several servers, a topic exchange or a circuit breaker, and what happens when something fails.  

## Packages
### Messaging
| Package | What for | NuGet | Downloads |
|---|---|---|---|
| [FastCSharp.RabbitPublisher](RabbitPublisher.sln/RabbitPublisher/README.md) | Publishes messages to RabbitMQ, one by one or in batches, and tells what happened to them | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.RabbitPublisher?label=)](https://www.nuget.org/packages/FastCSharp.RabbitPublisher) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.RabbitPublisher?label=)](https://www.nuget.org/packages/FastCSharp.RabbitPublisher) |
| [FastCSharp.RabbitSubscriber](RabbitSubscriber.sln/RabbitSubscriber/README.md) | Processes the messages of a RabbitMQ queue, and recovers by itself | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.RabbitSubscriber?label=)](https://www.nuget.org/packages/FastCSharp.RabbitSubscriber) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.RabbitSubscriber?label=)](https://www.nuget.org/packages/FastCSharp.RabbitSubscriber) |
| [FastCSharp.Publisher](Publisher.sln/Publisher/README.md) | The interface of the publishers, for code that doesn't depend on RabbitMQ | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.Publisher?label=)](https://www.nuget.org/packages/FastCSharp.Publisher) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.Publisher?label=)](https://www.nuget.org/packages/FastCSharp.Publisher) |
| [FastCSharp.Subscriber](Subscriber.sln/Subscriber/README.md) | The interface of the subscribers, for code that doesn't depend on RabbitMQ | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.Subscriber?label=)](https://www.nuget.org/packages/FastCSharp.Subscriber) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.Subscriber?label=)](https://www.nuget.org/packages/FastCSharp.Subscriber) |
| [FastCSharp.RabbitCommon](RabbitCommon.sln/RabbitCommon/README.md) | The configuration of RabbitMQ: connections, credentials, TLS and topology. Installed by the first two | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.RabbitCommon?label=)](https://www.nuget.org/packages/FastCSharp.RabbitCommon) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.RabbitCommon?label=)](https://www.nuget.org/packages/FastCSharp.RabbitCommon) |

### Resilience
| Package | What for | NuGet | Downloads |
|---|---|---|---|
| [FastCSharp.CircuitBreaker](CircuitBreaker.sln/CircuitBreaker/README.md) | Stops calling a resource that is down, with several strategies and backoffs | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.CircuitBreaker?label=)](https://www.nuget.org/packages/FastCSharp.CircuitBreaker) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.CircuitBreaker?label=)](https://www.nuget.org/packages/FastCSharp.CircuitBreaker) |
| [FastCSharp.Pool](Pool.sln/Pool/README.md) | Shares objects that are expensive to create, such as connections | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.Pool?label=)](https://www.nuget.org/packages/FastCSharp.Pool) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.Pool?label=)](https://www.nuget.org/packages/FastCSharp.Pool) |

### Health
| Package | What for | NuGet | Downloads |
|---|---|---|---|
| [FastCSharp.HealthChecks](HealthChecks.sln/HealthChecks/README.md) | Uses the health reports in the health checks of .NET and ASP.NET Core | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.HealthChecks?label=)](https://www.nuget.org/packages/FastCSharp.HealthChecks) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.HealthChecks?label=)](https://www.nuget.org/packages/FastCSharp.HealthChecks) |
| [FastCSharp.Observability](Observability.sln/Observability/README.md) | The health reports. Installed by all the others, except Common | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.Observability?label=)](https://www.nuget.org/packages/FastCSharp.Observability) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.Observability?label=)](https://www.nuget.org/packages/FastCSharp.Observability) |

### Shared
| Package | What for | NuGet | Downloads |
|---|---|---|---|
| [FastCSharp.Common](Common.sln/Common/README.md) | The exceptions that tell what to do about a failure. Installed by most of the others | [![NuGet version](https://img.shields.io/nuget/v/FastCSharp.Common?label=)](https://www.nuget.org/packages/FastCSharp.Common) | [![Downloads](https://img.shields.io/nuget/dt/FastCSharp.Common?label=)](https://www.nuget.org/packages/FastCSharp.Common) |

### Better together
* **RabbitSubscriber and CircuitBreaker**: a subscriber [pauses while a resource is down](RabbitSubscriber.sln/RabbitSubscriber/README.md#adding-a-circuit-breaker), instead of giving up on its messages.
* **RabbitPublisher, RabbitSubscriber and HealthChecks**: know when the application [can't publish or isn't consuming](HealthChecks.sln/HealthChecks/README.md#usage).
* **Publisher and RabbitPublisher**: the libraries know the interface, and [only the application knows the broker](Publisher.sln/Publisher/README.md#usage).

## Requirements and limitations
* **.NET 10** is required by all the packages.
* **RabbitMQ 4.3 or later** is required by the ones of RabbitMQ, with quorum queues. See [why](RabbitCommon.sln/RabbitCommon/README.md#topology).
* RabbitMQ is the only broker with an implementation of `IAsyncPublisher<T>` and `ISubscriber<T>`.
* Exchanges, queues and bindings must already exist: the packages don't declare them.
* Messages are [JSON](RabbitSubscriber.sln/RabbitSubscriber/README.md#format).
* A message may be delivered more than once, and [the order isn't guaranteed](RabbitSubscriber.sln/RabbitSubscriber/README.md#concurrency-and-prefetchcount).
* Each subscriber processes one message at a time. To process more, run more subscribers.
* There is [no circuit breaker unless you add one](docs/adr/0001-circuit-breakers-are-chosen-by-the-application.md), and the publisher doesn't try again by itself.

## More
* [Examples](https://github.com/preira/FastCSharp.TestRabbitImpl), ready to run with a RabbitMQ in a container.
* [Changelog](CHANGELOG.md): what changes in each version. The README of each package tells how to migrate.
* [Main decisions](docs/adr), and the reasons for them.
* [Integration tests](Integration.Tests/README.md), with a real RabbitMQ in a container.
* [Issues](https://github.com/preira/FastCSharp/issues), for questions and problems.

Released to the public domain with [CC0 1.0](LICENSE).
