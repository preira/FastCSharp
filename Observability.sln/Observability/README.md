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
* `Summarize()` returns `Healthy` if everything in the tree is healthy. Otherwise, it returns a JSON with what isn't.
* The status of a dependency doesn't change the one of who depends on it. Set it yourself if your application can't work without it.
* Dependencies may have the same name. The second one gets the key `name (2)`.

## Migrating to 2.0
* `ReportHealthStatus` was renamed to `ReportHealthStatusAsync`.
* `ToString()` and `Summarize()` now return a valid JSON, without spaces between names and values. In the summary, a healthy dependency is an object with its name and status, instead of the word `Healthy`.
* `Summarize()` checks the whole tree, and not only the direct dependencies.
* .NET 10 is required.
