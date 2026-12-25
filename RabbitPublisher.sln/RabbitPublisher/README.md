# FastCSharp's RabbitMQ Publisher  
RabbitPublisher provides a simple approach for publishing messages to a RabbitMQ exchange.  
It is a wrapper around the [RabbitMQ.Client](https://www.nuget.org/packages/RabbitMQ.Client/) library.

## Usage
Create a new minimal API project.
```Console
dotnet new web -o BasicPublisher
cd .\BasicPublisher\
dotnet add package FastCSharp.RabbitPublisher
```
Add the following configuration to `appsettings.json`.  

```json
  "RabbitConfig": {
    "Connections": {
      "MAIN": { "HostName": "localhost" }
    },
    "Publishers": [
      {
        "Connection": "MAIN",
        "Exchanges": { "DIRECT_EXCHANGE": { "Name": "amq.direct", "Type": "direct" } }
      }
    ]
  }
```
Replace the code in `Program.cs` with the one below.  

```csharp
using FastCSharp.Publisher;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRabbitPublisher<string>(builder.Configuration);

var app = builder.Build();

app.MapGet("/", async (string message, IAsyncPublisher<string> publisher) => {
    return await publisher.ForExchange("DIRECT_EXCHANGE").PublishAsync(message);
});

app.Run();
```

Create a queue (e.g. named "test") in RabbitMQ and bind it to the exchange ```amq.direct```.  

Run the code with `dotnet run` and visit the endpoint (replace the 5033 port for the one configured in your API).  
http://localhost:5033/?message=Hello%20World

That's it. You should see the message in the queue.

## Configuration
A publisher publishes to an exchange, optionally with a routing key or directly to a queue. These must be declared in the configuration of the exchange, in `RoutingKeys` and `Queues`:  
```csharp
await publisher.ForExchange("ORDERS").PublishAsync(order);
await publisher.ForExchange("ORDERS").ForRouting("order.new").PublishAsync(order);
await publisher.ForExchange("INVOICES").ForQueue("INVOICES_QUEUE").PublishAsync(invoice);
```
Each entry in `Publishers` has its own connection pool, and may also set `Timeout` (10 seconds by default), `ClientName` and `Pool`.  

Set `"GatherStats": true` in the `Pool` to gather statistics and write them to the log every day. Read them at any time by injecting the pool with the key of an exchange: `[FromKeyedServices("ORDERS")] IRabbitConnectionPool pool`. See [FastCSharp.Pool](https://github.com/preira/FastCSharp/blob/main/Pool.sln/Pool/README.md#statistics).  

See [FastCSharp.RabbitCommon](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md) for the whole configuration: several clusters, several virtual hosts and other kinds of credentials, such as OAuth 2 tokens.  

## What a successful publish means
`PublishAsync` returns `true` when the broker accepts the message, which **doesn't mean that it reached a queue**. If no queue is bound to receive it, e.g. because of a missing binding, the broker discards it.  

This is a decision: having no one interested in an event may be normal, and the publisher doesn't have to know the topology. To keep those messages set an alternate exchange in the broker, and watch its metric of unroutable dropped messages. See [Topology](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology).  

Messages are published as persistent.  

*Future feature:* choosing, for each exchange, to be told when a message has no destination (the `mandatory` flag of RabbitMQ).  

## Batch Publishing
Send an IEnumerable of messages and they will be published in a single batch. This is useful when you need to publish a large number of messages with very high throughput.

## Migrating to 3.0
* Publishers are only available through dependency injection: replace `new AsyncRabbitPublisher<T>(...)` with `services.AddRabbitPublisher<T>(configuration)` and inject `IAsyncPublisher<T>`.
* The section `RabbitPublisherConfig` was replaced with `RabbitConfig`. Move the hosts and credentials to `Connections`, and the exchanges, `Timeout` and `Pool` to `Publishers`.
* `AddRabbitPublisher<T>(file)` was removed. Add the file to the configuration of your host: `builder.Configuration.AddJsonFile(file)`.
* Messages are published as persistent.
* .NET 10 is required.
