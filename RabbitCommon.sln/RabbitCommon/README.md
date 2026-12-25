# FastCSharp's RabbitMQ Common
Configuration and connection management shared by FastCSharp.RabbitPublisher and FastCSharp.RabbitSubscriber.  

## Configuration
`RabbitConfig` is shared by publishers and subscribers and has three parts:  

* `Connections`: how to reach each cluster and how to authenticate.
* `Publishers`: a connection, a virtual host and the exchanges to publish to.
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
        "Exchanges": { "ORDERS": { "Name": "orders", "Type": "topic", "RoutingKeys": [ "order.new" ] } }
      },
      {
        "Connection": "MAIN",
        "VHost": "billing",
        "Exchanges": { "INVOICES": { "Name": "amq.direct", "Type": "direct", "Queues": { "INVOICES_QUEUE": "invoices.q" } } }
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
* Your code refers to exchanges and queues by key (e.g. `ORDERS`), so each key must be unique in the whole configuration.
* An inconsistent configuration throws an `IncorrectInitializationException` when the first publisher or subscriber is injected.

## Credentials
Use `UserName` and `Password` for basic authentication. Prefer setting the password outside the file, e.g. with the environment variable `RabbitConfig__Connections__MAIN__Password`.  

For anything else set `Credential` to the key of a `RabbitMQ.Client.ICredentialsProvider` registered in the container. For OAuth 2 tokens there is an official implementation in the package [RabbitMQ.Client.OAuth2](https://www.nuget.org/packages/RabbitMQ.Client.OAuth2):  

```csharp
using RabbitMQ.Client;
using RabbitMQ.Client.OAuth2;

var client = await new OAuth2ClientBuilder("client-id", "client-secret", new Uri("https://idp.example.com/token")).BuildAsync();
builder.Services.AddKeyedSingleton<ICredentialsProvider>("cloud-token", new OAuth2ClientCredentialsProvider("cloud-token", client));
```
Credentials with an expiration are renewed while the connection is open.  

## Connection loss
Publishers and subscribers recover by themselves when the connection is lost. Set `"AutomaticRecoveryEnabled": false` in the connection to disable it, and `NetworkRecoveryInterval` to change the time between attempts (5 seconds by default).  

## Topology
These packages publish to and consume from a topology that already exists: they check that exchanges and queues exist, but don't declare nor change them. Keeping the topology healthy is up to whoever manages the broker.  

**Only quorum queues are supported.** Declare the queues with the type `quorum`, since RabbitMQ creates classic queues when no type is given. Others may work, but they aren't tested, don't count redeliveries and don't have a delivery limit.  

What to set in the broker, preferably with policies:  

| Need | Setting |
|---|---|
| Give up on a message that always fails | `delivery-limit`, 20 by default |
| Keep the messages given up on | `dead-letter-exchange`. **Without it they are lost.** |
| Wait before delivering a failed message again | `delayed-retry-type`, `delayed-retry-min` and `delayed-retry-max`, since RabbitMQ 4.3 |
| Keep the messages that no queue is bound to receive | `alternate-exchange`, in the exchange |

```Console
rabbitmqctl set_policy orders "^orders" '{"delivery-limit": 20, "dead-letter-exchange": "dead-letters", "delayed-retry-type": "failed", "delayed-retry-min": 1000, "delayed-retry-max": 30000}' --apply-to quorum_queues
rabbitmqctl set_policy unroutable "^orders$" '{"alternate-exchange": "unroutable"}' --apply-to exchanges
```
See the RabbitMQ documentation on [quorum queues](https://www.rabbitmq.com/docs/quorum-queues), [dead lettering](https://www.rabbitmq.com/docs/dlx) and [alternate exchanges](https://www.rabbitmq.com/docs/ae).  
