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
| A wrong configuration, including unknown settings and repeated keys, is rejected | Who has them, when the application starts | Keep it, since it fails loudly |

Measured with a callback that does nothing else, in runs of a few seconds, with RabbitMQ 4.4 in the same machine. The distance to the broker was simulated. What matters is the order of magnitude.

## Consequences
* A queue without `PrefetchCount` keeps the application from starting. The error tells what to set.
* New defaults must go through the same questions, and be in the changelog.
