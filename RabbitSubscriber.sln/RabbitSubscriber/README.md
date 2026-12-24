# FastCSharp's RabbitMQ Subscriber  
RabbitSubscriber provides a simple approach for subscribing to a RabbitMQ queue.  
It is a wrapper around the [RabbitMQ.Client](https://www.nuget.org/packages/RabbitMQ.Client/) library.

## Usage  
Create a new worker project.
```Console
dotnet new worker -o BasicSubscriber
cd .\BasicSubscriber\
dotnet add package FastCSharp.RabbitSubscriber
```

Add the following configuration to `appsettings.json`.  
```json
  "RabbitConfig": {
    "Connections": {
      "MAIN": { "HostName": "localhost", "UserName": "guest", "Password": "guest" }
    },
    "Subscribers": [
      {
        "Connection": "MAIN",
        "Queues": { "DIRECT_QUEUE": { "Name": "test.direct.q", "PrefetchCount": 1 } }
      }
    ]
  }
```

Go to the Rabbit Management UI and create a new queue named `test.direct.q`. You may bind it to the `amq.direct` exchange if you want to publish messages with a Publisher.

Replace the code in `Program.cs` with the one below.  
```csharp   
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddRabbitSubscriber<string>(builder.Configuration, "DIRECT_QUEUE");
builder.Services.AddHostedService<Worker>();
builder.Build().Run();
```
Replace the code in `Worker.cs` with the one below.  
```csharp
using FastCSharp.Subscriber;

public class Worker(ISubscriber<string> subscriber, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await subscriber.RegisterAsync((message) =>
        {
            logger.LogInformation("Received {Message}", message);
            return Task.FromResult(true);
        }).WaitAsync(stoppingToken);
    }
}
```
`RegisterAsync` keeps trying until the broker is available, and `WaitAsync` lets the application stop meanwhile.  

All set. Run the project with `dotnet run`.  

Now you can go to the Rabbit Management UI and publish a message to the `test.direct.q` queue. Remember to enclose the message in double quotes (e.g. `"Hello World"`).

### Several queues with the same message type
Register each queue and choose one with its key:  
```csharp
public class Worker([FromKeyedServices("DIRECT_QUEUE")] ISubscriber<string> subscriber) : BackgroundService
```

## Configuration
See [FastCSharp.RabbitCommon](https://github.com/preira/FastCSharp/blob/main/RabbitCommon.sln/RabbitCommon/README.md) for the whole configuration: several clusters, several virtual hosts and other kinds of credentials, such as OAuth 2 tokens.  

## Adding a Circuit Breaker

Add the following package to the project:
```Console
dotnet add package FastCSharp.CircuitBreaker
```

Add the following configuration to `appsettings.json`.  
```json
  "CircuitBreaker": {
    "Type": "EventDrivenCircuitBreaker",
    "Strategy": { "Type": "FailureThresholdStrategy", "Threshold": 5 },
    "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:05" }
  }
```
Register the circuit breaker in `Program.cs`.  
```csharp
builder.Services.AddCircuitBreaker(builder.Configuration);
```
Replace the code in `Worker.cs` with the one below.  
```csharp
using FastCSharp.Circuit.Breaker;
using FastCSharp.Subscriber;

public class Worker(ISubscriber<string> subscriber, IEventDrivenCircuitBreaker circuit, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        circuit.OnOpen += async (sender) => await subscriber.UnSubscribeAsync();
        circuit.OnReset += async (sender) => await subscriber.ResetAsync();

        var onMessage = circuit.WrapAsync<bool, string?>((message) =>
        {
            logger.LogInformation("Received {Message}", message);
            return Task.FromResult(true);
        });
        await subscriber.RegisterAsync((message) => onMessage(message)).WaitAsync(stoppingToken);
    }
}
```

### Breaking down subscriber flux control 

The subscriber can be stopped by calling:
```csharp 
await subscriber.UnSubscribeAsync();
```
This is a useful callback when a circuit breaker is triggered and the ```OnOpen``` or ```OnBreak``` events are fired.  

The subscriber can be reset by calling:
```csharp 
await subscriber.ResetAsync();
```
This is a useful callback when a circuit breaker is triggered and the ```OnReset``` event is fired.  


Check the FastCSharp.CircuitBreaker package for more information on circuit breakers.  

## Migrating to 4.0
* Subscribers are only available through dependency injection and there is no factory: replace `new RabbitSubscriberFactory(...)` and `NewSubscriber<T>("QUEUE")` with `services.AddRabbitSubscriber<T>(configuration, "QUEUE")`, and inject `ISubscriber<T>`. The container disposes it.
* The section `RabbitSubscriberConfig` was replaced with `RabbitConfig`. Move the hosts and credentials to `Connections`, `VirtualHost` to `VHost` in `Subscribers`, and the queues to `Subscribers`.
* `ChannelMax` was being ignored when set in the configuration and is now applied.
* `NetworkRecoveryInterval` defaults to the RabbitMQ.Client value, 5 seconds, instead of 10.
* .NET 10 is required.
