# FastCSharp
Build Fast Code using a set of patterns that simplify building REST and MQ services.  
FastCSharp contains several libs that speed up the development.  

| Package | What for |
|---|---|
| [FastCSharp.RabbitPublisher](RabbitPublisher.sln/RabbitPublisher/README.md) | Publishes messages to RabbitMQ, and tells what happened to them |
| [FastCSharp.RabbitSubscriber](RabbitSubscriber.sln/RabbitSubscriber/README.md) | Processes the messages of a RabbitMQ queue |
| [FastCSharp.CircuitBreaker](CircuitBreaker.sln/CircuitBreaker/README.md) | Stops calling a resource that is down, with several strategies and backoffs |
| [FastCSharp.Pool](Pool.sln/Pool/README.md) | Shares objects that are expensive to create, such as connections |
| [FastCSharp.Observability](Observability.sln/Observability/README.md) | Health reports, used by all the others |
| [FastCSharp.HealthChecks](HealthChecks.sln/HealthChecks/README.md) | Uses these health reports in the health checks of .NET and ASP.NET Core |

The ones above bring these, which you only reference directly to depend on the interfaces and not on RabbitMQ:  

| Package | What for |
|---|---|
| [FastCSharp.Publisher](Publisher.sln/Publisher/README.md) | The interface of the publishers |
| [FastCSharp.Subscriber](Subscriber.sln/Subscriber/README.md) | The interface of the subscribers |
| [FastCSharp.RabbitCommon](RabbitCommon.sln/RabbitCommon/README.md) | The configuration of RabbitMQ: connections, credentials, TLS and topology |
| [FastCSharp.Common](Common.sln/Common/README.md) | Exceptions and utilities |

**RabbitMQ 4.3 or later is required**, with quorum queues. See [why](RabbitCommon.sln/RabbitCommon/README.md#topology).  

See what changes in each version in the [changelog](CHANGELOG.md), and the reasons of the main decisions in [docs/adr](docs/adr).
