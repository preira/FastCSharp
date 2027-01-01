# Observability
Tells how each component is. Publishers, subscribers, pools and circuit breakers implement `IHealthReporter`:  
```csharp
IHealthReport report = await publisher.ReportHealthStatusAsync();
```
A report has a `Name`, a `Status`, a `Description` and the reports of its `Dependencies`, making a tree. Join the ones of your components in a single report:  
```csharp
var report = new HealthReport("orders-api", HealthStatus.Healthy);
report.AddDependency(await publisher.ReportHealthStatusAsync());
report.AddDependency(await subscriber.ReportHealthStatusAsync());
```
* `ToString()` returns the whole tree, in JSON.
* `Summarize()` returns `Healthy` if everything in the tree is healthy. Otherwise, it returns a JSON with what isn't, and its description.
* **Descriptions may have names of queues and error messages.** Don't show the reports in a public address.
* The status of a dependency doesn't change the one of who depends on it. Set it yourself if your application can't work without it.
* Dependencies may have the same name. The second one gets the key `name (2)`.

## Using it in a monitoring system
**Use it to alert someone, not to restart the application.** When the broker is down all the instances are unhealthy, and restarting them doesn't bring it back. Besides, publishers and subscribers recover by themselves.  

If the system makes different questions, as Kubernetes does, give them different answers:  

| Question | Answer with | If it fails |
|---|---|---|
| Is the process alive? (*liveness*) | An endpoint that doesn't depend on anything else, not even on these reports | The instance is restarted |
| Has it started? (*startup*) | The same. If you wait for the broker here, an instance that starts while the broker is down is restarted over and over | The instance is restarted |
| Can it receive requests? (*readiness*) | It depends on your application. A subscriber doesn't receive messages through HTTP, so its health usually doesn't matter here. If it does, all the instances stop receiving requests while the broker is down | The instance stops receiving requests |
| Is there something to solve? | `Summarize()` | Someone is alerted |

**A subscriber is `Unhealthy` while the application starts**, until it consumes. The description tells it, and since when. Only alert when it lasts longer than your application usually takes to start: if the broker or the queue don't exist, it stays like that until they do.  

## Migrating to 2.0
* `ReportHealthStatus` was renamed to `ReportHealthStatusAsync`.
* `ToString()` and `Summarize()` now return a valid JSON, without spaces between names and values. In the summary, a healthy dependency is an object with its name and status, instead of the word `Healthy`.
* `Summarize()` has the description of what isn't healthy. **Check who can see it**, since it may have names of queues and error messages.
* `Summarize()` checks the whole tree, and not only the direct dependencies.
* .NET 10 is required.
