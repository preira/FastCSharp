# FastCSharp.Observability
Find out which component of an application isn't healthy, and why. Each component reports its health, and the reports are joined in a tree that can be written as JSON, or summarized to what is wrong.  

The publishers, subscribers, circuit breakers and pools of FastCSharp already report theirs, and install this package. Reference it directly to report the health of your own components. Requires .NET 10, and has no dependencies.  

## Usage
```Console
dotnet add package FastCSharp.Observability
```
Implement `IHealthReporter` in your component, and add its report to the one of the application:  
```csharp
using FastCSharp.Observability;

var report = new FastHealthReport("orders-api", FastHealthStatus.Healthy);
report.AddDependency(await new DiskSpace(minimum: long.MaxValue).ReportHealthStatusAsync());
Console.WriteLine(report.Summarize());

public class DiskSpace(long minimum) : IHealthReporter
{
    public Task<IHealthReport> ReportHealthStatusAsync()
    {
        var free = new DriveInfo(Path.GetFullPath(".")).AvailableFreeSpace;
        return Task.FromResult<IHealthReport>(free < minimum
            ? new FastHealthReport("disk", FastHealthStatus.Unhealthy, $"Only {free} bytes are free")
            : new FastHealthReport("disk", FastHealthStatus.Healthy));
    }
}
```
The disk never has that much space, so it writes what is wrong:  
```json
{"name":"orders-api","status":"Healthy","dependencies-count":"1","dependencies":[{"name":"disk","status":"Unhealthy","description":"Only 217949691904 bytes are free","dependencies-count":"0","dependencies":[]}]}
```

## Reports
Publishers, subscribers, pools and circuit breakers implement `IHealthReporter`:  
```csharp
IHealthReport report = await publisher.ReportHealthStatusAsync();
```
A report has a `Name`, a `Status`, a `Description` and the reports of its `Dependencies`, making a tree. Join the ones of your components in a single report:  
```csharp
var report = new FastHealthReport("orders-api", FastHealthStatus.Healthy);
report.AddDependency(await publisher.ReportHealthStatusAsync());
report.AddDependency(await subscriber.ReportHealthStatusAsync());
```
* `ToString()` returns the whole tree, in JSON.
* `Summarize()` returns `Healthy` if everything in the tree is healthy. Otherwise, it returns a JSON with what isn't, and its description.
* **Descriptions may have names of queues and error messages.** Don't show the reports in a public address.
* The status of a dependency doesn't change the one of who depends on it. Set it yourself if your application can't work without it.
* Dependencies may have the same name. The second one gets the key `name (2)`.

To use them in the health checks of .NET and ASP.NET Core, add [FastCSharp.HealthChecks](https://github.com/preira/FastCSharp/blob/main/HealthChecks.sln/HealthChecks/README.md).  

## Using it in a monitoring system
**What to answer to a monitoring system is up to your application, in each phase: starting, running and stopping.** These reports only tell facts. The library doesn't know how long your application takes to start, what it can do without the broker, nor what happens when the answer is bad. See [why](https://github.com/preira/FastCSharp/blob/main/docs/adr/0002-the-application-decides-how-to-answer-a-monitoring-system.md).  

**Use it to alert someone, not to restart the application.** When the broker is down all the instances are unhealthy, and restarting them doesn't bring it back. Besides, publishers and subscribers recover by themselves.  

If the system makes different questions, as Kubernetes does, give them different answers. This is a starting point:  

| Question | Answer with | If it fails |
|---|---|---|
| Is the process alive? (*liveness*) | An endpoint that doesn't depend on anything else, not even on these reports | The instance is restarted |
| Has it started? (*startup*) | The same. If you wait for the broker here, an instance that starts while the broker is down is restarted over and over | The instance is restarted |
| Can it receive requests? (*readiness*) | It depends on your application. A subscriber doesn't receive messages through HTTP, so its health usually doesn't matter here. If it does, all the instances stop receiving requests while the broker is down | The instance stops receiving requests |
| Is there something to solve? | `Summarize()` | Someone is alerted |

**A subscriber is `Unhealthy` while the application starts**, until it consumes. The description tells it, and since when. If the broker or the queue don't exist, it stays like that until they do. Decide what your application answers meanwhile, and after how long it is a problem.  

## Migrating to 2.0
* `HealthReport` was renamed to `FastHealthReport`, and `HealthStatus` to `FastHealthStatus`, because ASP.NET Core has types with the same names. `IHealthReport` and `IHealthReporter` keep theirs. Replace them in your code. The values, and the text of the reports, are the same.
* `ReportHealthStatus` was renamed to `ReportHealthStatusAsync`.
* `ToString()` and `Summarize()` now return a valid JSON, without spaces between names and values. In the summary, a healthy dependency is an object with its name and status, instead of the word `Healthy`.
* `Summarize()` has the description of what isn't healthy. **Check who can see it**, since it may have names of queues and error messages.
* `Summarize()` checks the whole tree, and not only the direct dependencies.
* .NET 10 is required.
