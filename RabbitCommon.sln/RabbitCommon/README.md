# FastCSharp.RabbitCommon
Describe the RabbitMQ connections of an application once, in its configuration: clusters, virtual hosts, credentials, OAuth 2 tokens and TLS. The configuration is checked when the application starts.  

It is shared by [FastCSharp.RabbitPublisher](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md) and [FastCSharp.RabbitSubscriber](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md), which install it. There is usually no need to reference it directly. Requires .NET 10 and [RabbitMQ 4.3 or later](#topology).  

## Usage
Install what you need, and it comes along:  
```Console
dotnet add package FastCSharp.RabbitPublisher
dotnet add package FastCSharp.RabbitSubscriber
```
All the publishers and subscribers use the same [configuration](#configuration). If it is wrong, the application doesn't start and the exception tells what to correct:  
```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRabbitPublisher<Order>(builder.Configuration);
builder.Services.AddRabbitSubscriber<Shipping>(builder.Configuration, "SHIPPING_QUEUE");
builder.Build().Run();

public record Order(int Id);
public record Shipping(int OrderId);
```

## Configuration
`RabbitConfig` is shared by publishers and subscribers and has three parts:  

* `Connections`: how to reach each cluster and how to authenticate.
* `Publishers`: a connection, a virtual host and the destinations to publish to.
* `Subscribers`: a connection, a virtual host and the queues to consume from.

```json
{
  "RabbitConfig": {
    "Connections": {
      "MAIN": { "HostName": "localhost", "Port": 5672, "UserName": "guest", "Password": "guest" },
      "CLOUD": { "Hosts": [ { "HostName": "node-1" }, { "HostName": "node-2" } ], "Credential": "cloud-token" }
    },
    "Publishers": [
      {
        "Connection": "MAIN",
        "VHost": "sales",
        "Destinations": { "NEW_ORDERS": { "Exchange": "orders", "RoutingKey": "order.new" } }
      },
      {
        "Connection": "MAIN",
        "VHost": "billing",
        "Destinations": { "INVOICES": { "Exchange": "amq.direct", "Queue": "invoices.q" } }
      }
    ],
    "Subscribers": [
      {
        "Connection": "CLOUD",
        "Queues": { "SHIPPING_QUEUE": { "Name": "shipping.q", "PrefetchCount": 10 } }
      }
    ]
  }
}
```

* A cluster with several virtual hosts is declared once in `Connections` and used by several publishers and subscribers. In RabbitMQ each connection opens a single virtual host, so each one still gets its own connections.
* When `VHost` is omitted, the default one (`/`) is used.
* Your code refers to destinations and queues by key (e.g. `NEW_ORDERS`), so each key must be unique in the whole configuration.
* A destination has an `Exchange` and, optionally, either a `RoutingKey`, which may have names in braces, or a `Queue`. See [FastCSharp.RabbitPublisher](https://github.com/preira/FastCSharp/blob/main/RabbitPublisher.sln/RabbitPublisher/README.md#destinations).
* A queue may name a `CircuitBreaker`. By default it has none. See [FastCSharp.RabbitSubscriber](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#in-the-configuration-of-the-queue).
* The configuration is checked when the application starts, or when the first publisher or subscriber is injected if there is no host. There is one per application: registering publishers or subscribers with different sections throws. An unknown setting, an invalid value or an inconsistency, such as a `UserName` without `Password`, throws an `IncorrectInitializationException` that tells what to correct. Only what is inside `Options` is up to you.
* Write the durations as `hh:mm:ss`: `"00:00:10"` is 10 seconds, but `"10"` is **10 days**.

## TLS
**Without `Ssl` the connection isn't encrypted**, and neither are the credentials. To use TLS:  
```json
"Connections": {
  "MAIN": { "HostName": "rabbit.example.com", "Ssl": { "Enabled": true }, "UserName": "sales", "Password": "..." }
}
```
* The default port becomes 5671. If you set `Port`, it must be one where the broker expects TLS.
* The certificate of the broker must be valid for `ServerName`, which is the name of the host if omitted, and be trusted by the machine. 
* To authenticate with a client certificate, set `CertPath` and `CertPassphrase`.
* With `Hosts`, the `Ssl` of the connection applies to all of them, except to those that have their own.

The settings are the ones of the `SslOption` of the RabbitMQ client. See [TLS support](https://www.rabbitmq.com/docs/ssl) in RabbitMQ.  

## Credentials
Use `UserName` and `Password` for basic authentication. Prefer setting the password outside the file, e.g. with the environment variable `RabbitConfig__Connections__MAIN__Password`.  

For anything else set `Credential` to the key of a `RabbitMQ.Client.ICredentialsProvider` registered in the container. For OAuth 2 tokens there is an official implementation in the package [RabbitMQ.Client.OAuth2](https://www.nuget.org/packages/RabbitMQ.Client.OAuth2):  

```csharp
using RabbitMQ.Client;
using RabbitMQ.Client.OAuth2;

var client = await new OAuth2ClientBuilder("client-id", "client-secret", new Uri("https://idp.example.com/token")).BuildAsync();
builder.Services.AddKeyedSingleton<ICredentialsProvider>("cloud-token", new OAuth2ClientCredentialsProvider("cloud-token", client));
```
Credentials with an expiration are renewed while the connection is open, after two thirds of their validity and at least once a day. If that fails, the error is logged and it is tried again several times before they expire.  

## Connection loss
**By default, publishers and subscribers recover by themselves when the connection is lost.** They try every 5 seconds, or the time in `NetworkRecoveryInterval`. Each failed attempt is logged as a warning, with its cause.  

To disable it, set `AutomaticRecoveryEnabled` to `false` in the connection, which applies to all the publishers and subscribers that use it:  
```json
"Connections": { "MAIN": { "HostName": "localhost", "AutomaticRecoveryEnabled": false } }
```
| When the connection is lost | `true`, the default | `false` |
|---|---|---|
| Publisher | Publishes again after the connection recovers. Until then returns `Unavailable` | Opens another connection for the next message |
| Subscriber | Consumes again after the connection recovers | **Stops consuming for good**, and is `Unhealthy`, until your application calls `ResetAsync()` |

Only disable it if your application already watches the subscribers and calls `ResetAsync()`.  

A connection that fails without being closed, as when a cable is unplugged, is noticed when there is no news from the broker for the time of `Heartbeat`: 60 seconds by default, or the value of the broker if it is lower. Both are durations, up to 1 hour: `"Heartbeat": "00:00:20"`.  

## Topology
**RabbitMQ 4.3 or later is required.** Before it, every message that returns to the queue counts towards the delivery limit, including the ones that weren't processed because the subscriber was paused, so good messages could be given up on.  

These packages publish to and consume from a topology that already exists: they check that exchanges and queues exist, but don't declare nor change them. Keeping the topology healthy is up to whoever manages the broker.  

**Only quorum queues are supported.** Declare the queues with the type `quorum`, since RabbitMQ creates classic queues when no type is given. Others may work, but they aren't tested, don't count redeliveries and don't have a delivery limit.  

What to set in the broker, preferably with policies:  

| Need | Setting |
|---|---|
| Give up on a message that always fails | `delivery-limit`, 20 by default |
| Keep the messages given up on | `dead-letter-exchange`. **Without it they are lost.** |
| Wait before delivering a failed message again | `delayed-retry-type`, `delayed-retry-min` and `delayed-retry-max` |
| Keep the messages that no queue is bound to receive | `alternate-exchange`, in the exchange |

```Console
rabbitmqctl set_policy orders "^orders" '{"delivery-limit": 20, "dead-letter-exchange": "dead-letters", "delayed-retry-type": "all", "delayed-retry-min": 1000, "delayed-retry-max": 30000}' --apply-to quorum_queues
rabbitmqctl set_policy unroutable "^orders$" '{"alternate-exchange": "unroutable"}' --apply-to exchanges
```
### What counts towards the delivery limit
RabbitMQ 4.3 changed what counts. A message returned to the queue with `basic.nack` no longer does, and could be delivered forever: in our tests with RabbitMQ 4.4 it was delivered 568 times before we stopped the test. With `basic.reject` the broker gave up after 21 deliveries, the first one and the 20 of the limit.  

FastCSharp.RabbitSubscriber uses this difference:  

| Why the message returns to the queue | Method | Counts |
|---|---|---|
| Processing it failed: the callback returned `false` or threw | `basic.reject` | Yes |
| A resource isn't available: the callback threw a `ResourceUnavailableException`, such as the ones of an open circuit breaker | `basic.nack` | No |
| It wasn't processed: the subscriber was paused or disposed | `basic.nack` | No |
| The connection was lost before the message was acknowledged | None | Yes |

* If you have other consumers in the same queues, check which method they use.
* Use `all` as the `delayed-retry-type`. With `failed`, the messages returned with `basic.nack` are delivered again at once.

See the RabbitMQ documentation on [quorum queues](https://www.rabbitmq.com/docs/quorum-queues), [dead lettering](https://www.rabbitmq.com/docs/dlx) and [alternate exchanges](https://www.rabbitmq.com/docs/ae).  

## Migrating to 3.0
* RabbitMQ 4.3 or later is required. See [Topology](#topology).
* `PrefetchCount` is required in the queues of `Subscribers`. Set it to 0 to keep the previous behaviour when it was missing. See [how to choose it](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#concurrency-and-prefetchcount).
* A configuration that was accepted may now throw when starting: with unknown settings, invalid values, a `UserName` without `Password` or the opposite, a host without `HostName`, a `Timeout` or a `NetworkRecoveryInterval` that isn't positive, or a negative `Heartbeat`. Before, they were ignored and caused other failures later.
* `PrefetchSize` was removed, because as far as we know RabbitMQ never supported it. It exists in the AMQP 0-9-1 protocol, and so in the client, but the broker refuses any value other than 0 with the error `NOT_IMPLEMENTED - prefetch_size!=0`. That [was already so in 2010](https://lists.rabbitmq.com/pipermail/rabbitmq-discuss/2010-March/006757.html) and [still is](https://www.rabbitmq.com/docs/specification). Here, a subscriber that set it never started. Use `PrefetchCount`.
* `HeartbeatTimeout`, which was still in the examples of the README, is called `Heartbeat`. The old name was already being ignored, and now throws.
* `Exchanges` is obsolete, but still accepted. Use `Destinations`.
* The `Type` of an exchange isn't used, and is obsolete. It may be removed from the configuration.
* `Ssl` in a connection with `HostName` is no longer ignored.
