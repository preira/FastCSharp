# FastCSharp's Health Checks
Uses the health of FastCSharp publishers, subscribers, circuit breakers and pools in the [health checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks) of .NET and ASP.NET Core.  

It is optional: without it, every component still has its own [`ReportHealthStatusAsync`](https://github.com/preira/FastCSharp/blob/main/Observability.sln/Observability/README.md).  

## Usage
```Console
dotnet add package FastCSharp.HealthChecks
```
Give each health check a name, and the component to check:  
```csharp
builder.Services.AddSingleton<OrdersWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<OrdersWorker>());

builder.Services.AddHealthChecks()
    .AddFastCSharp("orders-publisher", services => services.GetRequiredService<IAsyncPublisher<Order>>())
    .AddFastCSharp("orders-subscriber", services => services.GetRequiredService<OrdersWorker>().Subscriber)
    .AddFastCSharp("orders-circuit", services => services.GetRequiredService<ICircuitBreaker>());
...
app.MapHealthChecks("/health");
```
```csharp
public class OrdersWorker(ISubscriber<Order> subscriber) : BackgroundService
{
    public ISubscriber<Order> Subscriber => subscriber;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => subscriber.RegisterAsync(ProcessAsync, stoppingToken);
}
```
**Check the subscriber that is consuming, as above.** Each injected `ISubscriber<T>` is a new one, so `services.GetRequiredService<ISubscriber<Order>>()` would always be `Unhealthy`: no one called its `RegisterAsync`.  

## Before using it in a monitoring system
**An `Unhealthy` check answers 503 by default, and the system may restart the application.** That doesn't bring the broker back, and a subscriber is `Unhealthy` while the application starts. What to answer, and to which question, is [up to your application](https://github.com/preira/FastCSharp/blob/main/Observability.sln/Observability/README.md#using-it-in-a-monitoring-system). Separate the questions with tags:  
```csharp
builder.Services.AddHealthChecks()
    .AddFastCSharp("orders-publisher", services => services.GetRequiredService<IAsyncPublisher<Order>>(), tags: ["alert"]);
...
// Is the process alive? It doesn't depend on anything else.
app.MapHealthChecks("/live", new() { Predicate = _ => false });
// Is there something to solve? To alert someone, and not to restart.
app.MapHealthChecks("/alert", new() { Predicate = check => check.Tags.Contains("alert") });
```

## What is reported
| Component | Health check |
|---|---|
| `Healthy` | `Healthy` |
| `Degraded` | `Degraded`, which answers 200 by default |
| `Saturated`, only in pools | `Degraded`: it works, but the next ones have to wait |
| `Unhealthy`, `Inexistent` | `Unhealthy`, or the `failureStatus` that you choose |

* The `Description` is the one of the component, with the reason.
* The `Data` has its dependencies, such as `Saturated: ...` for the pool of a publisher. **They don't change the status.**
* By default, the endpoint only answers the status. **If you write the descriptions or the data, check who can see them**: they may have names of queues and error messages.

To choose the status yourself, e.g. to know when the publisher has no channels available:  
```csharp
.AddFastCSharp("orders-publisher", services => services.GetRequiredService<IAsyncPublisher<Order>>(), report => report.Status switch
{
    FastHealthStatus.Healthy when report.Dependencies.Values.Any(d => d.Status == FastHealthStatus.Saturated) => HealthStatus.Degraded,
    FastHealthStatus.Healthy => HealthStatus.Healthy,
    FastHealthStatus.Degraded => HealthStatus.Degraded,
    _ => HealthStatus.Unhealthy
})
```
If the application works without the component, use `failureStatus: HealthStatus.Degraded`. To limit how long a check may take, use `timeout`.  
