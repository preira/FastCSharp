# 2. The application decides how to answer a monitoring system

* Status: accepted
* Date: 2027-01-01
* Applies to: FastCSharp.Observability 2.0, FastCSharp.RabbitSubscriber 4.0

## Context
An application goes through several phases. While it starts, a subscriber may not have been asked to consume yet, or may still be trying, because the broker or the queue aren't available. In both cases it isn't consuming.

Whether that is a problem depends on what the library doesn't know:

* What the application does besides consuming, and whether it can do it without the broker.
* How long it usually takes to start, e.g. because it loads data before calling `RegisterAsync`.
* Who asks, and what happens with the answer: someone is alerted, the instance stops receiving requests, or it is restarted.

The last one is the most dangerous. If an application is restarted because a subscriber isn't healthy, and the broker is down, each new instance also starts without the broker and is restarted again. The restarts don't bring the broker back, and keep the application from doing anything else.

## Decision
1. The library reports facts: whether the subscriber is consuming and, if it isn't, in which phase it is, since when it is starting, and why.
2. A subscriber that isn't consuming yet is `Unhealthy`, like one that stopped consuming. The description tells them apart.
3. The library has no endpoints for a monitoring system, no limit for how long a start may take, and never hides a state because the application is starting.
4. **The application decides what to answer in each phase**, and whether the health of a subscriber matters for that answer.
5. The documentation tells that it is up to the application, and the risks.

## Alternatives
* **A `Starting` status.** Rejected: if the queue doesn't exist, the application would be starting forever, which hides a failure. Avoiding it requires a limit of time, which would be a guess.
* **`Healthy` or `Degraded` while starting.** Rejected: it isn't true that it is consuming, and who only looks at the status wouldn't notice that it never started.
* **Ready-made endpoints, or an integration with the health checks of ASP.NET Core.** It doesn't change who decides. The integration was added later, as the optional package [FastCSharp.HealthChecks](../../HealthChecks.sln/HealthChecks/README.md): the application still chooses the checks, the endpoints and the answers.

## Consequences
* An application that answers a monitoring system with the health of a subscriber, without thinking about the start, is `Unhealthy` until it consumes, and may be restarted over and over.
* The application knows when it is starting, and may answer something else meanwhile.
* To tell a start from a failure, a program has to read the description, whose text may change. The application knows by itself whether `RegisterAsync` has finished, which is safer.
