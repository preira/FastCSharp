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
