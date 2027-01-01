# 1. Circuit breakers are chosen by the application

* Status: accepted
* Date: 2027-01-01
* Applies to: FastCSharp.RabbitSubscriber 4.0, FastCSharp.CircuitBreaker 4.0

## Context
When the callback of a subscriber fails because a resource is down, the message returns to the queue and is delivered again at once. In our test, a single message was delivered about 150 times per second, without end, since these failures don't count towards the delivery limit of the queue.

During the review of version 4.0 we tried to solve it in the subscriber: after a `ResourceUnavailableException`, it stopped consuming for 1 second. That is a circuit breaker with a threshold of 0 and a backoff of 1 second, which no one chose, can't be configured and can't be disabled. It was never released.

It is also worse than the problem when the failures are intermittent. Messages processed per second, by one subscriber, with a callback that does nothing else:

| Failures | Waiting 1 second after each one | Without waiting | Circuit breaker, threshold 5 | Circuit breaker, threshold 0 |
|---|---|---|---|---|
| 1% | 98 | 923 | | |
| 10% | 8 | 981 | 1016 | 3 |
| 50% | 0.7 | 567 | | |

Measured with RabbitMQ 4.4 in the same machine, a `PrefetchCount` of 10, and a backoff of 5 seconds in the circuit breakers, in runs of 6 to 10 seconds. What matters is the order of magnitude. The blank cells weren't measured.

To tell an intermittent failure from a permanent one is the purpose of the strategy of a circuit breaker. The right one depends on how the resource behaves, which only who operates the application can measure.

## Decision
1. The subscriber has no circuit breaker by default, and doesn't wait after a failure by its own decision.
2. It only waits if someone tells it how long, with the `RetryAfter` of a `ResourceUnavailableException`. An open circuit breaker sets it to what remains of its backoff. The application may also set it.
3. The application chooses whether to have a circuit breaker, by naming it in the configuration of the queue or by wrapping the callback, and its strategy, in the configuration. `"Enabled": false` disables it without changing the code.
4. The documentation tells the risks of both choices.

## Alternatives
* **Waiting a fixed time after each failure.** Rejected, for the reasons above.
* **A circuit breaker by default, which may be disabled.** Rejected: any threshold or backoff would be a guess, and a wrong one stops the processing of an application that worked before.
* **Choosing a circuit breaker in the configuration of the queue, without code.** It keeps the choice explicit. Added later: a queue names a registered `ICircuitBreaker`, and without a name there is none.

## Consequences
* An intermittent failure only costs its own attempt.
* Without a circuit breaker, a resource that is down gets attempts without pause. The application must decide whether that is acceptable.
* With one, all the messages of the subscriber wait while the circuit is open, including those that don't need the resource, unless the application avoids it.
* The failures with a `CircuitException` don't reach the dead letter queue, with RabbitMQ 4.3 or later. Who notices problems there must throw another exception, or use the health or the events of the circuit breaker.
