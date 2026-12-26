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
Each entry in `Publishers` has its own connections, and may also set `Timeout` (10 seconds by default), `ClientName` and `Pool`. See [Connections and channels](#connections-and-channels).  

Set `"GatherStats": true` in the `Pool` to gather statistics of the channels and write them to the log every day. Read them at any time by injecting the pool with the key of an exchange: `[FromKeyedServices("ORDERS")] IRabbitConnectionPool pool`. See [FastCSharp.Pool](https://github.com/preira/FastCSharp/blob/main/Pool.sln/Pool/README.md#statistics).  

See [FastCSharp.RabbitCommon](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md) for the whole configuration: several clusters, several virtual hosts and other kinds of credentials, such as OAuth 2 tokens.  

## Connections and channels
A connection is shared by several channels. Each channel publishes one message, or one batch, at a time, to any exchange of the same entry in `Publishers`. All the settings are optional:  
```json
"Pool": { "MinSize": 1, "MaxSize": 5, "MaxChannels": 10 }
```
| Setting | |
|---|---|
| `MinSize`, `MaxSize` | How many connections to keep, 1 by default, and how many there may be at most, 5 by default |
| `MaxChannels` | How many channels each connection may have, 10 by default. It must not be higher than the `channel_max` of the broker |
| `DefaultWaitTimeout`, `CloseTimeout`, `Initialize`, `Shrink`, `GatherStats`, `StatsLog` | See [FastCSharp.Pool](https://github.com/preira/FastCSharp/blob/main/Pool.sln/Pool/README.md#configuration) |

So by default up to 50 messages, or batches, are published at the same time.  

**Growing.** A message uses an available channel. If there is none, a channel is created in a connection that has room for it. Another connection is only opened when all of them are full.  

**Balancing.** Both are chosen from the open connection with fewer channels in use, rotating among equals. A connection that is down is the last choice. To balance from the first message, open the connections when the publisher is first used, with `"Initialize": true`. Otherwise they are only opened when the others are full.  

**Shrinking.** The strategy in `Shrink` decides how many connections would have been enough for the channels that were in use. The newest ones in excess stop being used: their available channels are closed at once, the others when they finish publishing, and the connection after its last channel. **A connection is never closed while one of its channels is publishing.** If the load increases meanwhile, it is used again instead of opening another. Channels aren't closed on their own, since an idle one costs little.  

**Stopping.** When the application stops, the channels in use have up to `CloseTimeout` (10 seconds by default) to finish. Then the connections are closed anyway, and a warning is logged.  

**Large batches** can use the whole capacity of a connection. To publish several at the same time, open several connections from the start:  
```json
"Pool": { "MinSize": 5, "MaxSize": 5, "Initialize": true }
```

## What a successful publish means
`PublishAsync` returns `true` when the broker accepts the message, which **doesn't mean that it reached a queue**. If no queue is bound to receive it, e.g. because of a missing binding, the broker discards it.  

This is a decision: having no one interested in an event may be normal, and the publisher doesn't have to know the topology. To keep those messages set an alternate exchange in the broker, and watch its metric of unroutable dropped messages. See [Topology](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology).  

Messages are published as persistent.  

*Future feature:* choosing, for each exchange, to be told when a message has no destination (the `mandatory` flag of RabbitMQ).  

## When publishing fails
| What happens | `PublishAsync` | What to do |
|---|---|---|
| The broker can't be reached, the connection is lost, or the broker reached its limit of connections | Returns `false` | Try again later |
| No channel was available within the `DefaultWaitTimeout` of the pool, 1 second by default. A slow connection is still opened, for the next messages | Returns `false` | Try again later |
| The broker refused the message, e.g. because a queue with `reject-publish` is full | Returns `false` | Try again later |
| The broker didn't confirm within `Timeout` | Returns `false` | Try again later. The message may have been published, so it may be duplicated |
| The exchange or the queue doesn't exist | Throws `PermanentFailureException` | Fix the topology or the configuration |
| Wrong credentials, unknown virtual host or no permission | Throws `PermanentFailureException` | Fix the configuration or the broker |
| The message is larger than the broker accepts | Throws `PermanentFailureException` | Fix the message |
| The message can't be serialized, or a handler throws | Throws that exception | Fix the code |

Everything that returns `false` is also logged. `PermanentFailureException` is in `FastCSharp.Exceptions` and has the original error in `InnerException`.  

The publisher doesn't try again by itself. Limit the attempts and wait between them, for example with a [circuit breaker](https://github.com/preira/FastCSharp/blob/main/CircuitBreaker.sln/CircuitBreaker/README.md).  

## Batch Publishing
Send an IEnumerable of messages and they will be published in a single batch, in order. The publisher doesn't wait for the confirmation of each message before sending the next one, up to 1000 unconfirmed, so it is much faster than publishing one by one.  

* It returns `true` when the broker has confirmed all the messages.
* If it returns `false`, or throws, **some may have been published**. Publishing the batch again duplicates them, so consumers must be able to handle duplicates.
* `Timeout` is how long to wait for the broker since the last message was sent, and not for the whole batch.
* All the messages are serialized before sending the first one, so the whole batch is in memory.

## Migrating to 3.0
* `PublishAsync` throws when trying again is useless, instead of returning `false`. See [When publishing fails](#when-publishing-fails).
* Publishers are only available through dependency injection: replace `new AsyncRabbitPublisher<T>(...)` with `services.AddRabbitPublisher<T>(configuration)` and inject `IAsyncPublisher<T>`.
* A `Pool` section that sets only some of the settings uses the default value for the others, instead of 0.
* Connections are shared: `MaxSize` is still the number of connections, but each one now publishes up to `MaxChannels` messages at the same time. See [Connections and channels](#connections-and-channels).
* `IRabbitConnectionPool` lends channels, with `GetChannelAsync`, instead of connections. `IRabbitConnection` was removed. The statistics are of the channels.
* The default `DefaultWaitTimeout` of the connection pool is now 1 second, instead of 100 ms.
* The section `RabbitPublisherConfig` was replaced with `RabbitConfig`. Move the hosts and credentials to `Connections`, and the exchanges, `Timeout` and `Pool` to `Publishers`.
* `AddRabbitPublisher<T>(file)` was removed. Add the file to the configuration of your host: `builder.Configuration.AddJsonFile(file)`.
* Messages are published as persistent.
* .NET 10 is required.
