# Changelog
Only the changes that may break an application or surprise who operates it. Each README has the whole list, in its section about migrating.

## 2027-01-02 (3)
Publisher 4.2.0 and RabbitPublisher 3.2.0.

* The values of a routing key may be given with [a type of the application](Publisher.sln/Publisher/README.md#destinations-with-values), which implements `IRoutingValues`, instead of a dictionary.
* `PublishWithRoutingAsync` is new: [each message has its own values](Publisher.sln/Publisher/README.md#values-with-each-message), and so its own routing key, even in the same batch.
* **`To`, without values, no longer throws when the `RoutingKey` has names in braces**, because they may come with each message. `PublishAsync` does.
* If you borrow channels yourself, `BasicPublishAsync` without a routing key is obsolete, as the `routingKey` of `GetChannelAsync` is. **They will no longer be supported in RabbitPublisher 4.0.** See [what to change](RabbitPublisher.sln/RabbitPublisher/README.md#migrating-to-32).

## 2027-01-02 (2)
Publisher 4.1.0 and RabbitPublisher 3.1.0.

* The `RoutingKey` of a destination may have names in braces, such as `order.{country}`, whose values are given by the code. See [Routing keys with values](RabbitPublisher.sln/RabbitPublisher/README.md#routing-keys-with-values).
* **A `RoutingKey` that already had braces is now read as a template**, instead of being sent as it is. The application doesn't start, or `To` throws and tells what is missing.

## 2027-01-02
All the packages have a new patch version: CircuitBreaker, Publisher, Subscriber and RabbitSubscriber 4.0.1, Pool, RabbitCommon and RabbitPublisher 3.0.1, Common and Observability 2.0.1, and HealthChecks 1.0.1.

The code is the same. The packages now have an icon, the documentation that the editors show, and better descriptions.

## 2027-01-01
CircuitBreaker, Publisher, Subscriber and RabbitSubscriber 4.0.0. Pool, RabbitCommon and RabbitPublisher 3.0.0. Common and Observability 2.0.0.

A circuit breaker may be chosen [in the configuration of a queue](RabbitSubscriber.sln/RabbitSubscriber/README.md#in-the-configuration-of-the-queue), without changing the worker. By default there is none.

HealthChecks 1.0.0 is new and optional: it uses the health reports in [the health checks of .NET](HealthChecks.sln/HealthChecks/README.md).

### The code still compiles, but the behaviour is different
**[FastCSharp.RabbitSubscriber](RabbitSubscriber.sln/RabbitSubscriber/README.md#migrating-to-40)**
* **A message that fails with a `CircuitException` doesn't count towards the delivery limit, and never gets to the dead letter queue.** If you notice problems there, see [what to do](RabbitSubscriber.sln/RabbitSubscriber/README.md#choosing-the-exception). The other failures count, which RabbitMQ 4.3 had stopped doing with the previous versions.
* **So a resource that is down for half a second may be enough to give up on a message**, which is lost if there is no dead letter exchange. See [how to avoid it](RabbitSubscriber.sln/RabbitSubscriber/README.md#failures).
* **A message with a `content-type` that isn't JSON, such as `application/octet-stream`, is rejected for good**, even if its body is JSON. Check what the other publishers of your queues set. See [the formats](RabbitSubscriber.sln/RabbitSubscriber/README.md#format).
* While a circuit breaker is open, the subscriber stops consuming by itself, unless the callback catches the `OpenCircuitException`. The events of the circuit breaker are still there, and may still pause it.
* A closed channel, or a queue that is deleted and created again, no longer stops the subscriber for good.
* Pausing returns to the queue the messages that were delivered in advance, instead of processing them. They may be delivered in another order, which [isn't guaranteed](RabbitSubscriber.sln/RabbitSubscriber/README.md#concurrency-and-prefetchcount).
* Disposing waits up to 5 seconds for the message that is being processed. With several subscribers [the times add up](RabbitSubscriber.sln/RabbitSubscriber/README.md#stopping).
* The health report has another name, such as `RabbitSubscriber<Order> [ORDERS_Q]`, and is `Degraded` while the subscriber waits for a resource.
* `NetworkRecoveryInterval` is 5 seconds by default, instead of 10.

**[FastCSharp.RabbitPublisher](RabbitPublisher.sln/RabbitPublisher/README.md#migrating-to-30)** and **[FastCSharp.Publisher](Publisher.sln/Publisher/README.md#migrating-to-40)**
* `PublishAsync` returns a `PublishResult`. An endpoint that returns it directly writes a JSON object instead of `true`.
* `PublishAsync` throws when trying again is useless, instead of returning `false`.
* Messages are persistent, and have the `content-type` `application/json`.
* Connections are shared by several messages at the same time.
* The pool waits 1 second by default, instead of 100 ms, before giving up.

**[FastCSharp.RabbitCommon](RabbitCommon.sln/RabbitCommon/README.md#migrating-to-30)**
* The application doesn't start with a wrong configuration, including unknown settings, which used to be ignored.
* `Ssl` in a connection with `HostName` is no longer ignored.

**[FastCSharp.CircuitBreaker](CircuitBreaker.sln/CircuitBreaker/README.md#migrating-to-40)**
* A call inside another one of the same circuit counts once.
* Cancelled calls don't count as failures, including the timeouts made with `CancelAfter`. Set `"CountCancellations": true` to count them.
* The log has a warning each time that a circuit opens, and once per backoff while the resource is down.
* `OnClose` is a new event, called when the resource is back. The one of `CircuitBreakerBuilder`, which was called before testing it, is `OnReset`.
* A missing section, an unknown setting or an unknown `Type` throws, instead of being ignored.

**[FastCSharp.Observability](Observability.sln/Observability/README.md#migrating-to-20)**
* `Summarize()` tells why something isn't healthy. That may include names of queues and error messages: check who can see it.

**[FastCSharp.Pool](Pool.sln/Pool/README.md#migrating-to-30)**
* The requests are served by order of arrival.

### The code must change
* **RabbitMQ 4.3 or later is required.** Update it and the library [at about the same time](RabbitSubscriber.sln/RabbitSubscriber/README.md#migrating-to-40).
* .NET 10 is required, and only quorum queues are supported.
* Publishers, subscribers and circuit breakers are only available through dependency injection. See [how to replace the factory of the subscribers](RabbitSubscriber.sln/RabbitSubscriber/README.md#from-the-factory-to-dependency-injection).
* `RabbitPublisherConfig` and `RabbitSubscriberConfig` were replaced with `RabbitConfig`. The keys of the queues, and of the destinations, must be unique among all the virtual hosts.
* `PrefetchCount` is required in each queue of a subscriber. See [how to choose it](RabbitSubscriber.sln/RabbitSubscriber/README.md#concurrency-and-prefetchcount).
* `HealthReport` and `HealthStatus` were renamed to `FastHealthReport` and `FastHealthStatus`. See [why](Observability.sln/Observability/README.md#migrating-to-20).
* The methods are asynchronous.

See the sections about migrating of each package: [CircuitBreaker](CircuitBreaker.sln/CircuitBreaker/README.md#migrating-to-40), [Common](Common.sln/Common/README.md#migrating-to-20), [Observability](Observability.sln/Observability/README.md#migrating-to-20), [Pool](Pool.sln/Pool/README.md#migrating-to-30), [Publisher](Publisher.sln/Publisher/README.md#migrating-to-40), [RabbitCommon](RabbitCommon.sln/RabbitCommon/README.md#migrating-to-30), [RabbitPublisher](RabbitPublisher.sln/RabbitPublisher/README.md#migrating-to-30), [RabbitSubscriber](RabbitSubscriber.sln/RabbitSubscriber/README.md#migrating-to-40) and [Subscriber](Subscriber.sln/Subscriber/README.md#migrating-to-40).
