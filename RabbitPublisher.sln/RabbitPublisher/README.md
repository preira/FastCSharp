# FastCSharp.RabbitPublisher  
Publish messages to RabbitMQ from .NET without managing connections, channels or publisher confirms yourself. It is built on the official [RabbitMQ.Client](https://www.nuget.org/packages/RabbitMQ.Client/) library.  

* [Tells what happened](#when-publishing-fails) to each message: published, refused, unconfirmed or not sent.
* [Shares connections and channels](#connections-and-channels) safely among threads, and recovers when the connection is lost.
* Publishes [batches](#batch-publishing) without waiting for each confirmation.
* Your code chooses a [destination](#destinations) by its key. The exchange and the routing key are in the configuration.

**Requires .NET 10 and RabbitMQ 4.3 or later.** The exchanges and queues must already exist: it doesn't declare them.  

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
        "Destinations": { "GREETINGS": { "Exchange": "amq.direct" } }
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
    bool isPublished = await publisher.To("GREETINGS").PublishAsync(message);
    return isPublished;
});

app.Run();
```

Create a queue (e.g. named "test") in RabbitMQ and bind it to the exchange ```amq.direct```.  

Run the code with `dotnet run` and visit the endpoint (replace the 5033 port for the one configured in your API).  
http://localhost:5033/?message=Hello%20World

That's it. You should see the message in the queue.

## Destinations
Your code publishes to a destination, by its key, and the configuration tells what it is:  
```json
"Publishers": [
  {
    "Connection": "MAIN",
    "Destinations": {
      "NEW_ORDERS": { "Exchange": "orders", "RoutingKey": "order.new" },
      "INVOICES": { "Exchange": "invoices", "Queue": "invoices.q" },
      "NEWS": { "Exchange": "news" }
    }
  }
]
```
```csharp
await publisher.To("NEW_ORDERS").PublishAsync(order);
```
| Setting | |
|---|---|
| `Exchange` | The name of the exchange. Required |
| `RoutingKey` | Who receives the message is up to the topology, and may be no one. See [What a successful publish means](#what-a-successful-publish-means). It may have [values given by the code](#routing-keys-with-values) |
| `Queue` | The name of the queue that must receive the message. The exchange must have a binding whose routing key is the name of the queue |

Set either `RoutingKey` or `Queue`, not both. With neither, the message has an empty routing key, which suits e.g. a `fanout` exchange.  

`To` doesn't change the publisher: it returns another one, always for the same destination. Use the one that is returned. You may keep it and share it, even among threads, during its scope. See [Sharing among threads](#sharing-among-threads).  

### Routing keys with values
With a few routing keys, give each one its own destination: the configuration then shows all that the application publishes. When they depend on a value that is only known when publishing, such as a country or a store, write its name in braces:  
```json
"ORDER_EVENTS": { "Exchange": "orders", "RoutingKey": "order.{what}.{country}" }
```
```csharp
await publisher.To("ORDER_EVENTS", new() { ["what"] = "paid", ["country"] = "pt" }).PublishAsync(order);
```
The code gives the values, and the configuration decides where they go in the routing key, here `order.paid.pt`.  

**What is wrong is noticed before publishing.** A wrong template, such as one with a brace without its pair or a repeated name, keeps the application from starting. `To`, or `PublishWithRoutingAsync`, throws an `ArgumentException` that tells everything to correct, when:  
* A name has no value, or there is a value whose name isn't in the template. The letter case matters.
* A value is empty or has a dot, which would add a word and change who receives the message.
* A value is `*` or `#`, which are only wildcards in the binding of a queue.
* The routing key would have more than 255 bytes, the limit of the protocol.

`To("ORDER_EVENTS")`, without values, is for `PublishWithRoutingAsync`, or to report the health. `PublishAsync` throws the same exception, before publishing.  

If the values come from a user, check them before, as any other input.  

**A value that is valid but wrong isn't noticed**, such as `PT` instead of `pt`: the message is `Published`, even if no queue is bound to receive it. So:  
* Build the values in a single place, from types that only have what is valid:
```csharp
public enum What { Paid, Cancelled }
public enum Country { Pt, Es }

public record OrderRoute(What What, Country Country) : IRoutingValues
{
    public Dictionary<string, string> Values => new() 
    { 
        ["what"] = What.ToString().ToLowerInvariant(), 
        ["country"] = Country.ToString().ToLowerInvariant() 
    };
}
```
```csharp
await publisher.To("ORDER_EVENTS", new OrderRoute(What.Paid, Country.Pt)).PublishAsync(order);
```
* Set an [alternate exchange](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology) in the broker, to keep the messages that no queue receives.

When each message has its own values, give them when publishing:  
```csharp
var events = publisher.To("ORDER_EVENTS");
await events.PublishWithRoutingAsync(new OrderRoute(What.Paid, Country.Pt), order);
await events.PublishWithRoutingAsync(
[
    new(new OrderRoute(What.Paid, Country.Pt), order1),
    new(new OrderRoute(What.Paid, Country.Es), order2)
]);
```
A batch uses a single channel, so many routing keys are about as fast as a single one, and there is no need to group the messages. In a test with 10000 messages and 100 routing keys, publishing a batch for each one was about 2.5 times slower. See [Batches with values](https://github.com/preira/FastCSharp/blob/main/Publisher.sln/Publisher/README.md#batches-with-values).  

The values aren't sent in the message: if who receives it needs them, make them part of it.  

## Messages
A message is published as JSON, written by `System.Text.Json` with its default options. **What counts is the type of the publisher, and not the one of the object.** With `IAsyncPublisher<Order>`, publishing an `Express`, which extends `Order`, only sends the properties of `Order`, and nothing tells that the others are missing. To send them, and to get an `Express` back in the subscriber, declare it in the base type:  
```csharp
[JsonDerivedType(typeof(Express), "express")]
public record Order(int Id);
public record Express(int Id, string Within) : Order(Id);
```

### Handlers
To change or check the messages before they are published, register one or more `Handler<T>`, of `FastCSharp.Publisher`. They run in the order in which they were registered, and each one gets what the previous one returned:  
```csharp
builder.Services.AddSingleton<Handler<Order>>(order => Task.FromResult(order with { CreatedAt = DateTime.UtcNow }));

// When it needs other services:
builder.Services.AddScoped<Handler<Order>>(services =>
{
    var tenant = services.GetRequiredService<ITenant>();
    return order => Task.FromResult(order with { Tenant = tenant.Name });
});
```
* If one throws, nothing is published and `PublishAsync` throws that exception. In a batch, they run for all the messages before the first one is sent.
* If they are registered as scoped, a publisher injected in a singleton, such as a `BackgroundService`, can't use them, and the container says so.

## Dependency injection
`AddRabbitPublisher<T>` registers `IAsyncPublisher<T>` for a type of message. Call it for each type. It may be injected anywhere, including in a `BackgroundService`. All the publishers share the same connections.  

**The configuration is checked when the application starts**: if it is wrong, the application doesn't start, and the exception tells what to correct. The broker isn't checked, so the application starts even if it is down.  

There is a single configuration for all the publishers and subscribers. It is in the section `RabbitConfig`, unless you choose another one with `sectionName`, which must be the same in all the calls.  

## Configuration

Each entry in `Publishers` has its own connections, and may also set `Timeout` (10 seconds by default), `ClientName` and `Pool`. See [Connections and channels](#connections-and-channels).  

Set `"GatherStats": true` in the `Pool` to gather statistics of the channels and write them to the log every day. Read them at any time by injecting the pool with the key of a destination: `[FromKeyedServices("NEW_ORDERS")] IRabbitConnectionPool pool`. See [FastCSharp.Pool](https://github.com/preira/FastCSharp/blob/main/Pool.sln/Pool/README.md#statistics).  

See [FastCSharp.RabbitCommon](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md) for the whole configuration: several clusters, several virtual hosts and other kinds of credentials, such as OAuth 2 tokens.  

## Sharing among threads
**Share the publisher, never a channel.** RabbitMQ [requires](https://www.rabbitmq.com/client-libraries/dotnet-api-guide#concurrency-channel-sharing) that a channel isn't used by several threads to publish at the same time. The publisher guarantees it: each call to `PublishAsync` uses a channel that no other call is using.  
```csharp
// Each message uses its own channel. The ones that find no channel available wait for one.
await Task.WhenAll(orders.Select(order => publisher.PublishAsync(order)));

// Better for many messages: a single channel, in order, and faster.
await publisher.PublishAsync(orders);
```
With many simultaneous calls, some may wait longer than the `DefaultWaitTimeout` of the pool, and return `Unavailable`. Use a batch, limit how many run at the same time, or increase the pool.  

You only have to care about channels if you borrow them yourself, with `IRabbitConnectionPool.GetChannelAsync`. Give the routing key when publishing: `await channel.BasicPublishAsync(this, "order.new", body)`.  

| Do | Avoid |
|---|---|
| Borrow a channel for each task: `await using var channel = await pool.GetChannelAsync(...)` | Using the same channel in several tasks, even if they have the same `owner`: **the pool doesn't notice it** |
| Keep it in a local variable | Keeping it in a field or in a singleton |
| `await` all that was published before returning it | Returning it with messages waiting for the confirmation: the next owner gets a channel that is still in use |
| Set `IsStalled` before returning it if a message wasn't confirmed, e.g. because of a timeout or a cancellation. The channel is then replaced | Returning it as if it was good: the next owner could get an error that isn't about its messages |
| Return it before borrowing another one | Borrowing a second channel while holding the first: with the pool full, both tasks wait until the timeout |

* It isn't about which thread it is: the code may go on in another one after an `await`. What matters is that only one flow of code uses the channel at a time.
* That flow may publish several messages before waiting for their confirmations, one call after the other, as the publisher does with a batch.
* Sharing a channel may seem to work, because the current version of the client sends one message at a time when the confirmations are enabled, as they are here. That isn't documented, so don't rely on it.

## Connections and channels
A connection is shared by several channels. Each channel publishes one message, or one batch, at a time, to any exchange of the same entry in `Publishers`. All the settings are optional:  
```json
"Pool": { "MinSize": 1, "MaxSize": 5, "MaxChannels": 10 }
```
| Setting | |
|---|---|
| `MinSize`, `MaxSize` | How many connections to keep, 1 by default, and how many there may be at most, 5 by default |
| `MaxChannels` | How many channels each connection may have, 10 by default. If the `ChannelMax` of the connection, or the `channel_max` of the broker, is lower, it applies instead and a warning is logged |
| `DefaultWaitTimeout`, `CloseTimeout`, `Initialize`, `Shrink`, `GatherStats`, `StatsLog` | See [FastCSharp.Pool](https://github.com/preira/FastCSharp/blob/main/Pool.sln/Pool/README.md#configuration) |

So by default up to 50 messages, or batches, are published at the same time.  

**Sharing or isolating.** The destinations of the same entry in `Publishers` share its connections and channels. Two entries never do, even with the same connection and virtual host. So:  

| You want | Do |
|---|---|
| To share the connections, which is better in most cases | Put the destinations in the same entry |
| To isolate a destination, so that it doesn't take the channels of the others, nor they take its channels | Give it its own entry, with its own `Pool` and `Timeout` |

**The first messages.** A message waits up to `DefaultWaitTimeout`, 1 second by default, for a channel. If there is no connection yet, that includes opening it. When it takes longer, `PublishAsync` returns `Unavailable` and the connection is still opened, for the next messages. **On Windows, `localhost` takes about 2 seconds** when the broker only listens on IPv4, as in some containers, because IPv6 is tried first: the first messages in our test weren't published. Choose one:  
* Use `127.0.0.1` instead of `localhost`, which took 0.3 seconds.
* Open the connections when the application starts, with `"Initialize": true`.
* Increase `DefaultWaitTimeout`, if it is better to wait than to get `Unavailable`.

**Replacing.** A channel isn't used again after a message that wasn't confirmed, because of the `Timeout`, a cancellation or an error. It is closed, and a new one takes its place. So with many timeouts, the first messages after them are slower.  

**Growing.** A message uses an available channel. If there is none, a channel is created in a connection that has room for it. Another connection is only opened when all of them are full.  

**Losing a connection** affects all the messages that were being published in it, up to `MaxChannels`. With `"MaxChannels": 1` each connection publishes one message at a time, as before version 3. In our test, 100 simultaneous requests with 2 connections published 160 messages per second that way, 836 with 10 channels and 2413 with 50.  

**Balancing.** Both are chosen from the open connection with fewer channels in use, rotating among equals. A connection that is down is the last choice. To balance from the first message, open the connections when the application starts, with `"Initialize": true`. Otherwise they are only opened when the others are full.  

**Shrinking.** The strategy in `Shrink` decides how many connections would have been enough for the channels that were in use. The newest ones in excess stop being used: their available channels are closed at once, the others when they finish publishing, and the connection after its last channel. **A connection is never closed while one of its channels is publishing.** If the load increases meanwhile, it is used again instead of opening another. Channels aren't closed on their own, since an idle one costs little.  

**Stopping.** When the application stops, the channels in use have up to `CloseTimeout` (10 seconds by default) to finish. Then the connections are closed anyway, and a warning is logged. `CloseTimeout` limits that wait, and not the whole stop: if the broker doesn't answer, closing the available channels before and the connections after also takes time, up to about 35 seconds in total. Take it into account in the time that your host gives the application to stop, such as `terminationGracePeriodSeconds` in Kubernetes.  

**Large batches** can use the whole capacity of a connection. To publish several at the same time, open several connections from the start:  
```json
"Pool": { "MinSize": 5, "MaxSize": 5, "Initialize": true }
```

## What a successful publish means
`PublishAsync` returns `Published` when the broker accepts the message, which **doesn't mean that it reached a queue**. If no queue is bound to receive it, e.g. because of a missing binding, the broker discards it.  

This is a decision: having no one interested in an event may be normal, and the publisher doesn't have to know the topology. To keep those messages set an alternate exchange in the broker, and watch its metric of unroutable dropped messages. See [Topology](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md#topology).  

**A destination with a `Queue` is different**, since it tells who receives the message: if it doesn't reach any queue, `PublishAsync` throws a `PermanentFailureException`. The exchange must have a binding whose routing key is the name of the queue.  

The broker only tells that the message reached **some** queue, and not which. The queue is checked once per connection, and again when the connection recovers, so if it is deleted later and another one also receives the message, as in a `fanout` exchange, `PublishAsync` returns `Published`. Routing is up to the topology: if only one queue must receive the message, bind only that one.  

Messages are published as persistent, and with the `content-type` property `application/json`.  

The `message-id` and `correlation-id` properties of AMQP are not set, by design. If you need them, e.g. to detect duplicates, make them part of the message, such as in an envelope with its own `Id`. Only who creates the message knows that it is the same one when it is published again, and this way your code doesn't depend on the broker: Kafka, for example, has no such properties.  

*Future feature:* choosing, for each destination, to be told when a message published with a routing key has no destination (the `mandatory` flag of RabbitMQ).  

## When publishing fails
`PublishAsync` returns a [`PublishResult`](https://github.com/preira/FastCSharp/blob/main/Publisher.sln/Publisher/README.md#usage), which may be used as a `bool`. Its `Status` tells why it wasn't published:  

| What happens | `PublishAsync` | What to do |
|---|---|---|
| The broker can't be reached, the connection is lost, or the broker reached its limit of connections | Returns `Unavailable` | Try again later |
| No channel was available within the `DefaultWaitTimeout` of the pool, 1 second by default. A slow connection is still opened, for the next messages | Returns `Unavailable` | Try again later |
| The broker is low on memory or on disk space, and [blocks the publishers](https://www.rabbitmq.com/docs/connection-blocked) | Returns `Unavailable`, at once. The first message of each connection returns `Unconfirmed`, because the broker only tells it after getting one | Try again later. The first ones are published when the broker recovers, so they may be duplicated |
| The broker refused the message, e.g. because a queue with `reject-publish` is full | Returns `Refused` | Try again later |
| The broker didn't confirm within `Timeout`, or the connection was lost while waiting | Returns `Unconfirmed` | Try again later. The message may have been published, so it may be duplicated |
| The exchange or the queue doesn't exist, or a message to a destination with a `Queue` doesn't reach any queue | Throws `PermanentFailureException` | Fix the topology or the configuration |
| Wrong credentials, unknown virtual host or no permission | Throws `PermanentFailureException` | Fix the configuration or the broker |
| The certificate of the broker isn't accepted, or the port doesn't use TLS | Throws `PermanentFailureException` | Fix the certificate, or the `Ssl` and the port in the configuration |
| The message is larger than the broker accepts | Throws `PermanentFailureException` | Fix the message |
| The message can't be serialized, or a handler throws | Throws that exception | Fix the code |
| The `CancellationToken` is cancelled | Throws an `OperationCanceledException` | The message may have been published, if it was already sent |

All these failures, except when it throws, are also logged. `PermanentFailureException` is in `FastCSharp.Exceptions` and has the original error in `InnerException`.  

A `PermanentFailureException` doesn't block the publisher: the next message tries again, so it works as soon as the cause is fixed. The broker gives the same answer to a wrong password and to a token that expired or that it can't validate at the moment. If you use tokens, it may be worth trying again a few times.  

The broker only checks the password when a connection is opened, so a wrong one may only be noticed when the connection is lost. `PublishAsync` then returns `Unavailable` until the first attempt to recover, 5 seconds later by default, and throws after it.

The publisher doesn't try again by itself. Limit the attempts and wait between them, for example with a [circuit breaker](https://github.com/preira/FastCSharp/blob/main/CircuitBreaker.sln/CircuitBreaker/README.md).  

## Health
`ReportHealthStatusAsync` reports the connections of the destination or, if none was chosen, of all of them:  

| Status | |
|---|---|
| `Healthy` | There is a connection to the broker. If there was none, it is opened now, waiting up to the `DefaultWaitTimeout` of the pool. It is still healthy when all the channels are in use: the pool, among its dependencies, is `Saturated` |
| `Degraded` | The broker is reachable, but isn't accepting messages, e.g. because it is low on memory |
| `Unhealthy` | There is no connection to the broker |

## Batch Publishing
| | `PublishAsync(messages)` | `PublishBatchAsync(messages)` | `PublishBatchAsync(messages, BatchMode.OneByOne)` |
|---|---|---|---|
| Waits for the confirmation | Of up to 1000 at the same time | Of up to 1000 at the same time | Of each message |
| Messages of 1 KB per second, in a test with a quorum queue | About 9000 | About 9000 | About 120 |
| Tells | What happened to the batch | What happened to each message | What happened to each message |
| When one fails | Others were already sent | Others were already sent | Stops: no other is sent |
| Permanent error | Throws | Is in the result | Is in the result |

See how to resume a batch, or skip the message that failed, in [FastCSharp.Publisher](https://github.com/preira/FastCSharp/blob/main/Publisher.sln/Publisher/README.md#batches).  

When a message is larger than the broker accepts, or the exchange was deleted, RabbitMQ closes the channel and doesn't tell because of which message. So in `Fast` mode all the ones that were waiting for the confirmation are `Unconfirmed`, and `Error`, of the batch, tells why. Publish them with `OneByOne` to find which one it is, knowing that some may be duplicated.  

### PublishAsync
Send an IEnumerable of messages and they will be published in a single batch, in order, which [isn't necessarily the order in which they are processed](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#concurrency-and-prefetchcount). The publisher doesn't wait for the confirmation of each message before sending the next one, up to 1000 unconfirmed, so it is much faster than publishing one by one.  

* It returns `Published` when the broker has confirmed all the messages, or if there are none.
* If it returns `Unconfirmed`, or throws, **some may have been published**. Publishing the batch again duplicates them, so consumers must be able to handle duplicates.
* `Timeout` isn't for the whole batch: it is how long to wait without getting any confirmation. So a large batch may take longer, as long as it advances. A single message that takes longer than that to send needs a longer `Timeout`.
* All the messages are serialized before sending the first one, so the whole batch is in memory.

## Migrating to 3.2
* The [values of a routing key](#routing-keys-with-values) may be given with a type of the application, which implements `IRoutingValues`, and [each message may have its own](#routing-keys-with-values), with `PublishWithRoutingAsync`.
* `To`, without values, no longer throws when the `RoutingKey` has names in braces. `PublishAsync` does.
* If you borrow channels yourself, give the routing key to `BasicPublishAsync(owner, routingKey, body)`. To publish to a queue, give its name. `BasicPublishAsync(owner, body)` is obsolete, as the `routingKey` of `GetChannelAsync` is. **They still work, but will no longer be supported in the next major version, 4.0.** Only the first one gives a warning when compiling.

## Migrating to 3.1
* A `RoutingKey` may have [names in braces](#routing-keys-with-values). If yours already had braces, which used to be sent as they are, the application doesn't start, or `To` asks for the value. To keep it, give a value that has the braces.

## Migrating to 3.0
**RabbitMQ 4.3 or later is required.**  

### From exchanges to destinations
`ForExchange`, `ForRouting` and `ForQueue`, and `Exchanges` in the configuration, are obsolete. **They still work**, and may be used together with the new ones, even with the same key, so you can migrate one destination at a time. Give a name to each combination that your code uses:  

| Before | After |
|---|---|
| `"Exchanges": { "ORDERS": { "Name": "orders", "RoutingKeys": [ "order.new" ] } }` | `"Destinations": { "NEW_ORDERS": { "Exchange": "orders", "RoutingKey": "order.new" } }` |
| `publisher.ForExchange("ORDERS").ForRouting("order.new")` | `publisher.To("NEW_ORDERS")` |
| `"Exchanges": { "INVOICES": { "Name": "invoices", "Queues": { "Q": "invoices.q" } } }` | `"Destinations": { "INVOICES": { "Exchange": "invoices", "Queue": "invoices.q" } }` |
| `publisher.ForExchange("INVOICES").ForQueue("Q")` | `publisher.To("INVOICES")` |

### Other changes
* `PublishAsync` returns a `PublishResult` instead of a `bool`. **An endpoint that returns it directly must convert it first.** See [Migrating FastCSharp.Publisher](https://github.com/preira/FastCSharp/blob/main/Publisher.sln/Publisher/README.md#migrating-to-40).
* The configuration is checked when the application starts, instead of when it is first used.
* `IAsyncPublisher<T>` is transient instead of scoped, so it may be injected in a singleton. Handlers may be registered as `Handler<T>`: only `IList<Handler<T>>` was accepted, and any other way was ignored.
* `PublishBatchAsync` is new: it tells what happened to each message.
* `PublishAsync`, and `IRabbitConnectionPool.GetChannelAsync`, accept a `CancellationToken`.
* `ForQueue` with a queue that isn't in the configuration throws an `ArgumentException`, as `ForRouting` does, instead of a `KeyNotFoundException`.
* `PublishAsync` throws when trying again is useless, instead of returning `false`. See [When publishing fails](#when-publishing-fails).
* Publishers are only available through dependency injection: replace `new AsyncRabbitPublisher<T>(...)` with `services.AddRabbitPublisher<T>(configuration)` and inject `IAsyncPublisher<T>`.
* A `Pool` section that sets only some of the settings uses the default value for the others, instead of 0.
* `ForExchange`, `ForRouting` and `ForQueue` return another publisher, instead of changing the one that is called. If you ignore what they return, use it: `var orders = publisher.ForExchange("ORDERS");`.
* Choosing a routing key after a queue publishes with that routing key, instead of ignoring it.
* Publishing with `ForQueue` throws a `PermanentFailureException` when the message doesn't reach any queue, instead of returning `true`.
* Connections are shared: `MaxSize` is still the number of connections, but each one now publishes up to `MaxChannels` messages at the same time. See [Connections and channels](#connections-and-channels).
* `IRabbitConnectionPool` lends channels, with `GetChannelAsync`, instead of connections. `IRabbitConnection` was removed, and so was `NextPublishSeqNoAsync`, since `BasicPublishAsync` waits for the confirmation. The statistics are of the channels.
* The default `DefaultWaitTimeout` of the connection pool is now 1 second, instead of 100 ms. See [the first messages](#connections-and-channels).
* The section `RabbitPublisherConfig` was replaced with `RabbitConfig`. Move the hosts and credentials to `Connections`, and the exchanges (now `Destinations`), `Timeout` and `Pool` to `Publishers`.
* `AddRabbitPublisher<T>(file)` was removed. Add the file to the configuration of your host: `builder.Configuration.AddJsonFile(file)`.
* Messages are published as persistent.
* Messages have the `content-type` property `application/json`. Before, they had none.
* .NET 10 is required.
