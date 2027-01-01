# 3. The defaults are reviewed by who they harm

* Status: accepted
* Date: 2027-01-01
* Applies to: the versions in the Unreleased section of the [changelog](../../CHANGELOG.md)

## Context
These versions change several behaviours that an application didn't choose. Each one solves a problem, and most follow a common practice. That isn't enough: a common practice may be wrong for an application, and who updates a library doesn't expect it to work differently.

The circuit breaker that we almost added to the subscriber ([ADR 1](0001-circuit-breakers-are-chosen-by-the-application.md)) showed it. So we reviewed the others, asking about each one: who is harmed, how much, does it fail loudly or in silence, and can it be undone in the configuration?

## Decision
**A default that may harm in silence is replaced with an explicit choice.** When that isn't possible, the harm is measured and documented, with a way out. One that fails loudly, when the application starts and telling what to correct, is acceptable.

| Behaviour | Who is harmed, as measured | Decision |
|---|---|---|
| `PrefetchCount` of 10, when it isn't set | Fast callbacks: 565 messages per second instead of 18959. With 69 ms to reach the broker and back, 133 instead of 21979 | **No default: it is required.** Without a limit, as before, one subscriber gets up to 2000 messages, which may wait for longer than the broker allows |
| Any failure counts towards the delivery limit, also since RabbitMQ 4.3 | Without a circuit breaker nor a dead letter exchange, a resource that is down for half a second: all the messages that were tried were lost | Keep it, since otherwise a message that always fails is delivered forever. Document it with these numbers and with the `delayed-retry` of the queue, with which none was lost |
| Cancelled calls don't count in a circuit breaker | Timeouts made with `CancelAfter`: 50 in a row, with a `Threshold` of 5, and the circuit didn't open. Counting them harms the opposite case: clients that give up would open the circuit to everyone | The application chooses, with `CountCancellations`. They don't count by default |
| Messages are persistent | No one: 10698 messages per second, and 10622 without it. A quorum queue writes them to the disk anyway | Keep it |
| Disposing a subscriber waits for the callback | Callbacks that ignore the `CancellationToken`, with several subscribers, which are disposed one after another: 4 took 40 seconds, and Kubernetes only gives 30 | Wait once for each, 5 seconds at most, instead of twice. Document that the times add up, and the token, with which it took less than 1. Now the 4 take 20 |
| The pool of the publisher waits 1 second, instead of 0.1 | The first messages on Windows, with `localhost` and a broker without IPv6: connecting takes 2 seconds, so they return `Unavailable` | Keep it: no message is lost in silence. Document it, and the ways out |
| Connections are shared by several messages | A lost connection affects more messages. Not sharing harms more: 160 messages per second, instead of 836 | Keep it, and disable it with `"MaxChannels": 1` |
| Lost connections are recovered automatically | Applications that do it themselves | Keep it, and disable it with `AutomaticRecoveryEnabled` |
| Pausing returns the messages that were delivered in advance | Who counted on the order, which changed in all the runs with a `PrefetchCount` of 10. Up to RabbitMQ 4.2, it also counts towards the delivery limit: with 120 pauses, some messages had 10 of the 20 | Keep it, since a pause must stop. **The order was never guaranteed, and now that is documented. RabbitMQ 4.3 or later is required** |
| The requests to the pool are served by order of arrival | No one that we found. Before, the ones that waited could be overtaken until they reached the timeout | Keep it |
| In the health checks of .NET, a `Saturated` pool is `Degraded` | Who alerts on `Degraded`, under load. `Unhealthy` would harm more: it answers 503, which may restart an application that is only busy | Keep it. It only affects who checks a pool directly, and the application may choose the status |
| A message with a `content-type` that isn't JSON is rejected | Queues with other publishers that send JSON with another type, such as `application/octet-stream`, which was accepted before | Check it, since a queue doesn't control who publishes to it. Without a `content-type`, or with `text/plain`, which some libraries set by default for any text, it is read as JSON. The error is logged, and it is in the changelog |
| A wrong configuration, including unknown settings and repeated keys, is rejected | Who has them, when the application starts | Keep it, since it fails loudly |

Measured with a callback that does nothing else, in runs of a few seconds, with RabbitMQ 4.4 in the same machine. The distance to the broker was simulated. What matters is the order of magnitude.

## Consequences
* A queue without `PrefetchCount` keeps the application from starting. The error tells what to set.
* New defaults must go through the same questions, and be in the changelog.
