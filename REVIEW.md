# Review of FastCSharp

**English** | [Português](REVIEW.pt.md)

Record of the review, component by component, in the branch `review`, starting from `main` at `e94a5ca`.
Updated at the end of each inspection. Comparisons are with NuGet (`e4a9e5b`) and with `main` before PR 12 (`e94a5ca^1`).

The changes aren't committed until they are reviewed.

## Progress
- [x] Part 1: SonarCloud issues without impact on the logic
- [x] 0. Overview
- [x] 1. Base: 1.1 Common, 1.2 Observability
- [x] 2. CircuitBreaker: 2.1 states, 2.2 variants, 2.3 strategies, 2.4 configuration
- [x] 3. Pool: 3.1 contract, 3.2 borrowing, 3.3 returning and closing, 3.4 shrinking, 3.5 statistics
- [x] 4. RabbitCommon: 4.1 configuration, 4.2 connection, 4.3 errors
- [x] 5. Publishing: 5.1 interface, 5.2 connections, 5.3 channel, 5.4 publisher, 5.5 injection
- [x] 6. Subscribing: 6.1 interface, 6.2 starting and pausing, 6.3 ack and nack, 6.4 health, 6.5 injection
- [x] 7. Integration tests and wrap-up

## Decisions
| Topic | Decision |
|---|---|
| Message id | It lives in the envelope of the application, not in the AMQP properties. Clients must not depend on the broker: the goal is to be able to move to Kafka, or another one, by changing only the configuration. It is in the README of the publisher. |
| Publisher destinations | `To("NEW_ORDERS")`: the code only knows the name, and `Destinations`, in the configuration, tells the exchange and, if needed, the routing key or the queue, but not both. `ForExchange`, `ForQueue`, `ForRouting` and `Exchanges` become obsolete, but work, and may have the same keys during the migration. The errors tell the destination, the exchange and the queue. |
| S3925 | Remove `[Serializable]` from the five exceptions, including the two of CircuitBreaker (which also closes the topic in 2.1). |
| `LogUtils` | Removed: when measured, it cost the same as calling the log, and it hid Sonar warnings. It was never published to NuGet. |
| Test after the backoff | If it fails, the circuit always opens again, even below the threshold. It is in `AbstractBreaker`, so that it also applies to the strategies of the application. |
| Health of the circuit | Half closed becomes `Degraded`, "Circuit is half closed". |
| Cancellations in the circuit | They count neither as a failure nor as a success, except for the timeout of `HttpClient`. A timeout made with `CancelAfter` must be converted into a `CircuitException` by the application. |
| `BlockingCircuitBreaker` | In `WrapAsync` it waits without holding the thread, and also waits for the result of the test. The synchronous `Wrap` still blocks. |
| Callback that returns `false` | It still counts as a success for the circuit; this is documented. In RabbitMQ it is a `basic.reject` with requeue: it counts towards the delivery limit and, once the limit is reached, the message goes to the dead letter exchange or is lost. |
| Incremental backoff with `OpenImmediately` | Openings below the threshold repeat the duration. Accepted: at most, it is one more delivery attempt. |
| Values in the configuration of the circuit | Negative ones are rejected; zero is accepted. `"5"` is 5 days: there is only a warning in the README. |
| `OpenImmediately` in a subscriber | A faulty message opens the circuit for all, on each delivery. There is only a warning in the README, because it is disabled by default. |
| Errors in the configuration of the circuit | Unknown settings, invalid values and types of the application with the name of a built-in one throw an exception, with a message that tells what to correct and that also goes to the log. They are only noticed when the circuit is requested: the README shows how to request it at startup. |
| Name of the circuit | The health report and the logs tell the name of the section. |
| Examples in the README of the circuit | The one about custom strategies is also in `Readme_UnitTest.cs`, which compiles it, tests it and compares it with the README. |
| `DateTimeExtensions` | Removed: no package uses it. |
| Ownership in the Pool | The owner is the object given to `BorrowAsync`, not the thread, and it stops being so when it returns the individual. Returning it again later still takes the object from its new owner: there is only a warning in the README, because solving it would require a new object for each loan. |
| Order of the requests in the Pool | By order of arrival. Before, whoever returned an object and requested another one jumped the queue: with 50 tasks and 5 objects, 5 to 28 requests in about 1350 ran out of 1 s, and now none does, with a maximum wait of 160 ms. |
| Stuck creation in the Pool | The next requests wait for it, instead of starting another one, so as not to overload a slow resource. The creation should have its own limit. It is in the README. |
| Context in the Pool | The creation and the shrink timer run without the context of the request that started them. |
| Closing in the Pool | Whoever returns a broken object doesn't wait for it to close: it closes in the background and only then gives up its place. `DisposeAsync` waits for everything that is being closed or created, each phase up to `CloseTimeout`, and a second call also waits. The objects in use are closed when they are returned. |
| Destinations checked in the publisher | They are forgotten when the channel is marked as broken, and not when it closes, which now happens in the background: the next request checks again whether the exchange exists. |
| Objects lost in the Pool | The place of an object collected by the GC is only given away after it closes. Before, a timeout could give it away earlier, and there were 6 open with a maximum of 5. The same applies to an object that closes itself and is returned before it finishes. |
| Shrinking the Pool | It first closes the ones that would be lent last, and stops if the load increases meanwhile. Broken ones among the available are only looked for above `MinSize`, which is the limit of the reduction and not a guarantee: if all break, the pool may be empty until the next requests. It is in the README. |
| Pool statistics | With the log level disabled nothing is written nor cleared: the next line has everything, which also solves CA1873. The lost ones are counted one by one, and a failed creation corrects the size. The health report tells how many are in use, free, being created and being closed. |
| Public part of the Pool | `ReturnAsync` and `PurgeInUse` are no longer public: with the first one, an object could be returned to a pool it didn't belong to. `AsyncPool` is `sealed`, which solves S3881. |
| Memory and context in the Pool | The statistics timer also runs without the context of whoever created the pool. `PoolLifetime_UnitTest.cs` checks that everything that is created is closed, that the maximum is never exceeded and that nothing is left of the requests that ended. A pool that is forgotten without `Dispose` is only collected, and its objects closed, after being reduced to the minimum; its statistics timer stays in memory. It is in the README. |
| S3776 and S2139 in `AsyncPool.cs` | `BorrowAsync` split into parts. The creation error is logged only once, by whoever handles it. |
| Third-party pool | We keep ours. The one from Microsoft doesn't limit the number of objects, and the others with waiting and a limit are small projects. None combines the balancing between connections and the shrinking that we have. |
| Sharing channels | RabbitMQ requires that only one task at a time publishes in a channel. The publisher ensures it, with one channel per call. The Pool doesn't prevent an owner from sharing its own: the patterns to follow and to avoid are in the READMEs of Pool and RabbitPublisher. |
| CA1816 in `Individual.cs` | Suppressed in the code: `DisposeAsync` returns the object to the pool, and without a finalizer nobody would notice that it was lost. S3971 was solved by removing the call, which was only an optimisation. |
| S3415 in `RabbitConfig_UnitTest.cs` | It was a false positive. The test now compares the configuration before and after the change, and the warning is gone. |
| RabbitMQ configuration | Unknown settings, invalid values and missing data throw an exception that tells what to correct. Before, an invalid value deleted the whole entry, without a warning. The content of `Options` is free. |
| TLS | `Ssl` in the connection, with port 5671 and the name of the server by default. Before, with `HostName`, it was ignored and the connection wasn't encrypted. |
| `Type` of the exchange | Obsolete, but accepted. No code has used it since October 2023 (`4d0dc2a`): the type belongs to the topology. |
| `PrefetchSize` | Removed. It exists in the AMQP 0-9-1 protocol, and therefore in the client, but, as far as is known, RabbitMQ never supported it: it refuses any value other than 0 with `NOT_IMPLEMENTED - prefetch_size!=0`. [It was already so in 2010](https://lists.rabbitmq.com/pipermail/rabbitmq-discuss/2010-March/006757.html) and [it still is](https://www.rabbitmq.com/docs/specification). It had been in the library since April 2023 (`86e7188`) and only worked with 0. |
| `ChannelMax` and `MaxChannels` | The lowest of the two applies, with a warning in the log, instead of an error: only capacity is lost. The same goes for the limit of the broker, which is only known when the connection opens: what doesn't fit goes to another connection and, with all of them full, waits. |
| Renewing tokens | The time counts from when the connection starts to open. Before, it counted after it was open: if it took more than a third of the validity, the token expired and the connection dropped. This was why the test `TokensAreRenewedWhileTheConnectionIsOpen` sometimes failed. If it fails, it tries several times before the token expires, and it never waits more than a day. The connection doesn't keep the context of whoever opened it. |
| `Heartbeat` and `NetworkRecoveryInterval` | Up to 1 hour. The second must be positive. |
| Connection that can't recover | Each failed attempt is logged, with the cause. In the publisher, if the error is permanent, the connection is considered lost and the next message opens another one, which throws the right error. Before, with a changed password, it returned `false` without ever telling why. |
| TLS errors | Permanent, if all the hosts fail because of it. The same error coming from the credentials provider is temporary. |
| Refused token | Still permanent, because the broker answers the same to a wrong password. The README says that the next message tries again. |
| Result of `PublishAsync` | `PublishResult`, which is used as a `bool` and has four states: `Published`, `Unavailable` (it wasn't sent), `Refused` (the broker refused it) and `Unconfirmed` (the only one where repeating may duplicate). A batch is only `Refused` if all are refused. The JSON object that an endpoint starts to return without warning is in the migration. |
| Cancelling a publication | Optional `CancellationToken` in `PublishAsync`, `GetChannelAsync` and `BorrowAsync`. It throws `OperationCanceledException`; if the message was already sent, it may have been published. A creation already started in the Pool goes on, for the next requests. Waiting for the lock can also be cancelled, except in `WaitForPulseAsync`, where leaving without the lock caused a `SemaphoreFullException`: the explicit `CancellationToken.None` solves S8949 there. |
| Publisher package | It depends on Common instead of Pool. The README explains the interface without depending on the broker. The tests, which only tested a fake class, were replaced. |
| Sharing connections | The destinations of the same entry of `Publishers` share connections and channels; different entries never do. This is how to choose between sharing and isolating, so there is no other option. It is in the README. |
| Health of the publisher | It only depends on the connection, and not on having free channels: before, a load peak caused `Unhealthy`. |
| Channel with unconfirmed messages | It isn't used again after a timeout or a cancellation, and one that the broker closed is replaced. Before, a valid message could get the permanent error of another one. It costs a new channel for each timeout. |
| Checking the destination | Once per connection, and again when it recovers. It isn't configurable: a deleted exchange is detected when publishing, and so is a queue, unless another one receives the message. |
| `NextPublishSeqNoAsync` | Removed: nobody uses it, and `BasicPublishAsync` already waits for the confirmation. |
| `Timeout` in a batch | It is the time without any confirmation, and not since the last message. Before, a large batch in a slow connection always failed, even while progressing. |
| Type of the message | The type of the publisher is what counts, as usual in `System.Text.Json`: a derived class loses its properties, except with `[JsonDerivedType]`. It is in the README. |
| Batches | `PublishBatchAsync` tells what happened to each message, to resume (`NotPublished`) or to skip the one that failed (`NotSent`). `Fast` sends up to 1000 without waiting; `OneByOne` confirms each one and stops at the first that fails. Measured: about 9000 and 120 messages per second. The mode is chosen in the code, because it changes what the code does next. Unlike `PublishAsync`, the permanent error and a cancellation halfway come in the result, so as not to lose track of what was already published. |
| `Handler` of the publisher | They are registered as `Handler<T>`, and run in the order of registration. `IList<Handler<T>>` still works, after those. Before, any other way was ignored without a warning. |
| Registration of the publisher | `Transient` instead of `Scoped`: it can be injected into a `BackgroundService`, and the `Handler`s may depend on the scope. |
| Check at startup | The application doesn't start with the wrong configuration, instead of failing on the first use. The broker isn't checked. With `Initialize`, the connections open at startup. |
| Configuration section | One per application. Registering with another one throws, because it was ignored. |
| Broker without memory or disk | The warning of the broker is now heard: it gives `Unavailable` at once, without sending, and the health becomes `Degraded`. The first message of each connection gives `Unconfirmed`, because the warning only arrives after it. |
| Logs of a connection failure | Two instead of three: the one of the pool, with its name, and the one of the message. Solves S2139. |
| Handlers of the subscriber | `MessageHandler<T>`, asynchronous, registered in the injection or with `AddMsgHandler`. The synchronous `Handler<T>` becomes obsolete, but works. They are different from the ones of the publisher, because one encrypts and the other decrypts. Adding one after `RegisterAsync` throws: before, the messages already in the queue got to the callback without going through it. |
| Cancelling `RegisterAsync` | Optional `CancellationToken`, which really gives up. With `WaitAsync`, the subscriber went on trying and received messages after the cancellation. The callback and the handlers may also receive a token, cancelled by `Dispose` but not by a pause. |
| Closed channel or cancelled consumer | The subscriber registers again by itself, every 5 s, as at startup, except when paused. Before, it stopped for good: it was enough for a message to exceed the confirmation time of the broker, 30 minutes by default, or for the queue to be deleted and created again. If only the connection drops, it is still the client that recovers it. |
| Closing the subscriber | It waits up to 5 s for the callback in progress and does the ack; before, the ack was lost and the message was repeated. If it doesn't end, the connection closes in the background, without waiting again. The messages that didn't start go back to the queue with `basic.nack`. It has `DisposeAsync`. A callback cancelled by the closing also returns its message with `basic.nack`. |
| Pausing the subscriber | The messages that were delivered but not started go back to the queue with `basic.nack`. Before, they were still processed: 49 with a `PrefetchCount` of 50. |
| `PrefetchCount` | Required. The default of 10 from 6.2 silently slowed down the fast callbacks (565 instead of 18959 messages per second), and without a limit the broker delivers 2000 to a single subscriber. |
| Default behaviours | Reviewed in 7, with measurements: what silently harms someone becomes an explicit choice, or is documented with numbers and a way out. It is in `docs/adr/0003`. |
| Names of the health types | `FastHealthReport` and `FastHealthStatus`, so as not to clash with the ones of ASP.NET Core. The interfaces keep their names. |
| .NET health checks | New and optional package, `FastCSharp.HealthChecks`. Our reports remain, because they have the tree of dependencies and `Saturated`. The application chooses what to check and how to answer. |
| `content-type` | The publisher sets `application/json`: it is the library that serializes. The subscriber assumes JSON if it is missing, or if it is `text/plain`, which some libraries set in any text, and rejects for good what isn't JSON, because a queue doesn't control who publishes. In Kafka it will be a header with the same name. |
| Clock of the circuit | The deadlines use a counter that only moves forward, and not the time of day: if the clock of the machine went back one hour, the circuit stayed open for one more hour. |
| Circuit in the configuration of the queue | The queue has the name of a registered `ICircuitBreaker`, ours or from another library; without a name, there is none. It can still be wrapped in the code. The same circuit applied twice counts only once, by the inner call; before, the `CircuitBreaker` didn't close again. |
| Order of the messages | It isn't guaranteed, nor part of what the library offers. Whoever needs it has to ensure it in the application. |
| RabbitMQ version | 4.3 or later. Before that, each pause counted towards the delivery limit. It is only documented: the library doesn't check the version. |
| Cancellations in the circuit, option | `CountCancellations`, disabled by default, for those who make timeouts with `CancelAfter`. |
| One message at a time | Each subscriber processes one at a time. For more, use more subscribers. It is in the README. |
| Shared channel in the subscriber | Measured: about 150 pauses, resumes and health checks while the callback did the ack, without errors. The interval of 5 s between attempts remains fixed. |
| Ack failure | It is told apart from a failure of the callback: a warning tells the result and that the message will be delivered again, without trying `basic.reject`. |
| Automatic pause of the subscriber | Only with `RetryAfter`, which comes from the circuit (what is left of the backoff) or from the application: it stops consuming, returns the message with `basic.nack` and resumes by itself. `UnSubscribeAsync` always wins, `ResetAsync` resumes at once, and the health report tells the reason. Without it there is no pause: the one of 1 s that was tried was a hidden circuit, and with 10% of intermittent failures it went from 981 down to 8 messages per second. |
| Circuit in the subscriber | None by default. Whoever uses the library chooses, with their own data. The reasons are in `docs/adr/0001`; the risks of having and of not having one are in the READMEs of the circuit and of the subscriber. |
| Counting towards the dead letter | A `CircuitException` doesn't count, and so it hides the problem from those who detect it in the dead letter queue. It stays, but explicit in the README, in the migration and in `CHANGELOG.md`, with the alternative: throwing another exception, which also opens the circuit. |
| Invalid message in the circuit | `InvalidMessageException` counts neither as a failure nor as a success. |
| Health of the subscriber | The name is the message and the key of the queue, and the description tells the cause. `Degraded` while it waits for a resource, and `Healthy` in a pause made by the application. The time of the message in progress and the consecutive failures are only informed: a limit of ours would be a guess. `IsHealthy` is only false with `Unhealthy`, so that a watchdog that calls `ResetAsync` doesn't end the wait. |
| Health at startup | What to answer to a monitor in each phase is up to the application, and not to the library, which only informs. The reasons are in `docs/adr/0002`. `Unhealthy` until it consumes, with "Starting since" or the indication that `RegisterAsync` wasn't called. The READMEs say to alert and not to restart, to call `RegisterAsync` in `ExecuteAsync` (in `StartAsync`, a web application doesn't answer while the broker is missing) and to ask the instance that consumes, because the injected one is another. |
| `Summarize` | It includes the description of what isn't `Healthy`. It may show names of queues and errors, which is in the migration and in `CHANGELOG.md`. |
| Injection of the subscriber | A new one for each injection, and not shared: two workers of the same queue process in parallel, and `GetRequiredKeyedService` replaces `NewSubscriber` one to one. The migration has the before and after of a worker, of several subscribers and of a console. The key isn't checked at startup if nobody injects it; an empty key is refused at once, because it blocked the application. |
| Events of the circuit | They remain, as part of the interface: they let the application do alerting, alternatives and whatever else it needs. The automatic pause of the subscriber doesn't replace them. |
| Repetition of `OnOpen` | It is still called on each reopening, because whoever pauses with it needs that, but the argument tells whether it is a new problem (`IsReopening`), since when, and the backoff. |
| `OnClose` | Only called after a successful test. The one of the old `CircuitBreakerBuilder` was connected to `OnReset`, without anything being checked: it is in the migration. |
| Log of the circuit | A warning when it opens and on each reopening, and information when it closes, in all the types. Before there was nothing, although the README said otherwise. |
| Distance to the old examples | Measured with the three programs of `FastCSharp.TestRabbitImpl`, ported to the new version and run against the broker. The code changes little. In the configuration, keys repeated in two virtual hosts have to change. A `catch` that returns `false`, without the events of the circuit, lost 5 messages in 3 s: it is in the migration. |
| Scoped services in the subscriber | One scope per message, created by the application in the callback. It is in the README, with an example. |
| Registration methods | All return `IServiceCollection`, also in CircuitBreaker and Pool. |
| Release notes | `CHANGELOG.md`, with what may break or surprise, and a link to it in all the packages. |
| Cancelled callback | Only the cancellation by the subscriber itself, when closing, returns the message without counting. The others, such as a timeout of `HttpClient`, count as any error: with `basic.nack`, a message that always timed out would repeat forever. Replaces what had been decided in 2.2. |
| Messages rejected for good | `UnauthorizedAccessException` is final: the subscriber validates the authorization of the request, and without it the message will never be accepted without a correction. `InvalidMessageException`, in Common, is for a message that fails a semantic or contextual validation. The README warns that .NET also throws the first one when accessing files. |
| Logs of the subscriber | They always tell the queue, and warn when the callback returns `false`. Without the message id, which lives in the envelope of the application and was always empty. |
| Publishing to NuGet | A GitHub workflow, `publish.yml`, started by hand in `main` and with approval. It only publishes the versions that don't exist yet, and only from a commit that passed the tests. No key is kept: NuGet trusts the workflow (*Trusted Publishing*). The DLLs no longer have the path of the machine where they were compiled. |
| New code in SonarCloud | In `main`, it counts since the previous version. The current version is the heading at the top of `CHANGELOG.md`: after publishing, new changes go under a new heading, such as "Unreleased". Before, the version wasn't given, and everything since May 2025 counted, so `main` could fail with an approved PR. In a PR only the changed lines count. |

## To discuss
Nothing, for now.

## After the review
| Topic | What |
|---|---|
| Metrics (`System.Diagnostics.Metrics`), for OpenTelemetry | In a work of its own, only adding, with consistent names across the Pool, the publisher and the subscriber, and that also suit Kafka. In the Pool: in use, free and maximum; waiting requests; times of waiting, creation and use; timeouts, creation errors and lost ones. The current statistics remain. |
| Distributing the load over the connections of the publisher | Today the messages only use more connections when the open ones are full. To explore: open and use the minimum first (`MinSize`) and spread over them, so that losing one affects fewer messages. It is complex: it has to be considered together with the eager and lazy strategies (`Initialize`) and with the reduction (`Shrink`). |

## Done
| Commit | What |
|---|---|
| `8e7cd62`, `e609221`, `d72af83` | 14 SonarCloud issues |
| `52d0476` | Closing a channel that replaced another one is now logged |
| `f32bb9c` | The health report of the circuit reads the state only once |
| `a677b4e` | README: why the publisher doesn't set the `message-id` |
| `68eef00` | Exceptions without `[Serializable]` |
| `984fbba` | `GetRandomDouble` with the requested precision |
| `8b2eebf` | `LogUtils` removed; Common no longer has dependencies |
| `b781bd5` | `ProjectUrl` of the nine packages and README of Common |
| `890a55a` | Observability: valid JSON, `Summarize` sees the whole tree, repeated names accepted, assembly name corrected |
| `561a0dc` | The circuit opens again when the test fails; half closed is shown as `Degraded` |
| `348658d` | The circuit ignores the cancelled calls; README about returning `false` |
| `5792e1b` | `DateTimeExtensions` removed |
| `5db9a85` | `WrapAsync` of `BlockingCircuitBreaker` doesn't hold threads and waits for the test; diagrams of the README corrected |
| `aa7d95f` | Configuration of the circuit: negative values rejected; `RandomIncrementalBackoff` respects the maximum; warnings and example in the README |
| `52b4483` | Integration test of the lost channels waits for the management API |
| `00c56e5` | Configuration of the circuit: errors with messages that tell what to correct, also in the log; name of the section in the health report and in the logs; README of the custom strategies tested |
| `aa57ed9` | Pool: whoever returns is no longer the owner; name in the health report; README with a tested example and with the sharing patterns, also in the one of RabbitPublisher |
| `1925e95` | Author of the packages |
| `a680237` | Pool: requests by order of arrival; starting without exceeding the maximum; creation without the context of the request; message of the timeout |
| `deff23e` | Pool: broken ones close in the background; `DisposeAsync` waits for everything; places only given after closing; context of the statistics. Publisher: destination checked right after a failure |
| `c944764` | Test of the circuit with more time for busy machines |
| `fe355d8` | Pool: shrinking first closes the ones that would be lent last and stops if the load increases; errors of the strategy tell what to correct |
| `7ce4ddd` | Circuit: the error of an unknown type tells the valid names |
| `6c18633` | Pool: statistics kept with the log disabled, lost ones counted one by one, right size after a failed creation; health report with what is in use, free, being created and being closed |
| `db34c66` | RabbitMQ: TLS; the wrong configuration is rejected with what to correct; `PrefetchSize` removed and `Type` obsolete |
| `f152df9` | RabbitMQ: the renewal of tokens tries again before they expire; the connection doesn't keep the context of whoever opened it; `Heartbeat` and `NetworkRecoveryInterval` validated; the lowest of `MaxChannels` and `ChannelMax` applies; S107 in `RabbitConnectionPool` |
| `cfaa51d` | Integration tests: context of the connection, and log when the renewal of tokens fails |
| `b2607c2` | RabbitMQ: the publisher tells why a connection doesn't recover; TLS errors and lack of permission with long names become permanent |
| `a1b7e27` | Pool: the requests can be cancelled |
| `4b2ecf2` | Publisher: `PublishResult` with the reason, `CancellationToken`, clearer errors, without depending on Pool; new README and tests |
| `12277d5` | Integration tests of the result and of the cancellation |
| `873d4e5` | Publisher: `To` and `Destinations`; the old methods and `Exchanges` become obsolete; the errors tell the destination, the exchange and the queue |
| `55bddc2` | Integration tests with destinations |
| `5ac4873` | Publisher: respects the channel limit of the broker and of `MaxSize`; a blocked broker gives `Unavailable` at once and `Degraded` health; the health doesn't need a free channel. Pool: waiting for the lock can be cancelled |
| `9d11879` | Integration test of the channel limit of the broker |
| `fe4b100` | Publisher: a message never gets the error of another one; destinations checked again when the connection recovers; `NextPublishSeqNoAsync` removed; `IsStalled` documented |
| `d306730` | Integration tests of the channel closed by the broker and of the check after recovering |
| `fb1e9d6` | Publisher: the `Timeout` of a batch restarts on each confirmation; health of all the connections at the same time, with the type and the destination; nothing is done if already cancelled; README about JSON and derived types |
| `5ed8e43` | Publisher: `PublishBatchAsync`, with the result of each message and the modes `Fast` and `OneByOne` |
| `01ec3ef` | Integration test of a batch that goes on after the message that failed |
| `08541d1` | RabbitMQ: the renewal of tokens counts the time from when the connection starts to open |
| `6764517` | Publisher: configuration checked at startup; `Handler<T>` registered one by one; `Transient`; a single section; errors of the pool of a destination |
| `b6e9d8a` | Subscriber: asynchronous and injectable `MessageHandler<T>`; cancellable `RegisterAsync`; token in the callback; handlers only before `RegisterAsync`; README |
| `9603856` | RabbitSubscriber: recovers from a closed channel; closing and pausing in order; `PrefetchCount` 10 by default; unused code removed |
| `6695582` | RabbitSubscriber: waits while the circuit is open; `InvalidMessageException`; ack failure told apart; logs with the queue. ADR 0001 |
| `c4f5816` | `CHANGELOG.md` and a link in the release notes of the packages |
| `8d9416d` | Observability: `Summarize` tells the reason; README about monitoring; S1994 |
| `f69abb5` | RabbitSubscriber: the health report tells which subscriber, the phase and the cause; `Degraded` while it waits for a resource; README about starting |
| `266795a` | ADR 0002: the application decides how to answer a monitoring system |
| `bc6e668` | Circuit and Pool: the registration methods can be chained |
| `f3ffb21` | README of the circuit: what the events are for, and when they are called |
| `2513fae` | RabbitSubscriber: empty key refused, error with the existing keys; README with the migration of the factory and the scoped services |
| `f9e2917` | Circuit: `OnOpen` with context, verified `OnClose`, and the changes in the log |
| `8ad454d` | Circuit: `CountCancellations`, for those who make timeouts with `CancelAfter` |
| `1e266b3` | RabbitSubscriber: `PrefetchCount` required |
| `e0aa875` | Integration tests with TLS |
| `b1a9dd9` | ADR 0003: the default behaviours, reviewed by who they harm; main README with all the packages |
| `8102a43` | RabbitSubscriber: `DefaultPrefetchCount` with a name, at 0 |
| `32356b9` | RabbitSubscriber: when closing, it doesn't wait twice for the same callback |
| `09894b8` | RabbitMQ 4.3 required; the order, the closing, the recovery and the first messages documented |
| `3ab9d10` | RabbitSubscriber: `PrefetchCount` read only once, without `DefaultPrefetchCount` |
| `e247fc7`, `0cfbe49` | Observability: `FastHealthReport` and `FastHealthStatus` |
| `a9dee75` | New package `FastCSharp.HealthChecks`: the reports in the health checks of .NET |
| `7a4c96d` | Circuit: the wait doesn't depend on the clock of the machine |
| `4bdae37` | Pool: `TODO` without effect removed |
| `967ac53` | `content-type`: the publisher sets `application/json`, and the subscriber rejects other formats; integration tests without repeated queues |
| `98c939e` | Circuit: the same circuit applied twice counts only once; example with Polly |
| `6368b39` | Circuit chosen in the configuration of the queue |
| `85a4314` | Circuit: changing the duration of a backoff in progress no longer loses `OnReset`; two tests that sometimes failed on a slow machine |
| `16b70d0` | SonarCloud issues, except the ones of the obsolete code (S1133); a test of the publisher that sometimes failed on a slow machine |
| After PR 13 | Date in `CHANGELOG.md` |
