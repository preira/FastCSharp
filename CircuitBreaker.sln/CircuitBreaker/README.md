# CircuitBreaker
Circuit breaker implements a circuit breaker that releafs the de developer from implementing complex logic.

It is a flexible implementation using BreakerStrategies and BackoffStrategies to provide multiple choices when implementing a breaker for your circuit.

## Usage
Describe the circuit breaker in `appsettings.json`:  
```json
  "CircuitBreaker": {
    "Type": "CircuitBreaker",
    "Strategy": { "Type": "FailureThresholdStrategy", "Threshold": 5 },
    "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:05" }
  }
```
Register it, inject it and wrap your code:  
```csharp
using FastCSharp.Circuit.Breaker;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCircuitBreaker(builder.Configuration);
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Catalog>();

var app = builder.Build();
app.MapGet("/", (Catalog catalog) => catalog.GetAsync());
app.Run();

public class Catalog(ICircuitBreaker breaker, HttpClient client)
{
    private readonly Func<Task<string>> get = breaker.WrapAsync(() => client.GetStringAsync("https://example.com/catalog"));

    public Task<string> GetAsync() => get();
}
```
Any exception thrown by the wrapped code counts as a failure and is rethrown, and normal completion counts as a success. While the circuit is open, the wrapped code isn't executed and an `OpenCircuitException` is thrown.  

* Returning `false` is a normal completion, so it counts as a success. If the resource is to blame, throw a `CircuitException` instead.
* A cancelled call, which throws an `OperationCanceledException`, counts neither as a failure nor as a success: whoever made the call gave up, and the resource may be fine.
* A timeout of `HttpClient` counts as a failure, since its exception has a `TimeoutException` inside. If you make your own timeout with `CancelAfter`, it looks like any other cancellation: catch it and throw a `CircuitException`.

Throw a `CircuitException` when the protected resource fails. Like `OpenCircuitException`, it is a `ResourceUnavailableException`, which tells FastCSharp.RabbitSubscriber that the message isn't to blame.  

A circuit breaker is a singleton: everyone who injects it shares the same circuit. Register one for each resource you want to protect, giving the name of its configuration section, and choose it with that name:  
```csharp
builder.Services.AddCircuitBreaker(builder.Configuration, "CatalogBreaker");
builder.Services.AddCircuitBreaker(builder.Configuration, "PaymentsBreaker");

public class Payments([FromKeyedServices("PaymentsBreaker")] ICircuitBreaker breaker) { }
```

## Configuration
`Type` is one of:  

| Type | While the circuit is open |
|---|---|
| `CircuitBreaker` (default) | Calls fail immediately. |
| `BlockingCircuitBreaker` | Calls wait until the end of the backoff, and then fail. `Wrap` blocks the thread meanwhile, and `WrapAsync` doesn't. |
| `EventDrivenCircuitBreaker` | Calls fail immediately. Inject `IEventDrivenCircuitBreaker` to be notified with `OnOpen` and, at the end of the backoff, with `OnReset`. |

`Strategy` tells when to open the circuit. `FailureThresholdStrategy` tolerates `Threshold` consecutive failures and opens on the next one. With `"OpenImmediately": true` it opens on the first exception that isn't a `CircuitException`.  

Be careful with `OpenImmediately` in a subscriber: a message that causes an unexpected exception in your code, such as a `NullReferenceException`, opens the circuit for everyone, and again each time it is delivered until its delivery limit is exceeded.  

To disable a circuit breaker, set `"Enabled": false`. The wrapped code is always executed, no events are raised and your code doesn't change. It may also be set per environment, e.g. with `CircuitBreaker__Enabled=false`.  

`Backoff` tells for how long:  

| Type | Settings |
|---|---|
| `FixedBackoff` | `Duration` |
| `IncrementalBackoff` | `MinBackoff`, `Increment`, `MaxIncrements` (100 by default) |
| `RandomBackoff` | `MinBackoff`, and `Increment` as the maximum random value to add |
| `RandomIncrementalBackoff` | `MinBackoff`, `Increment` as the maximum random value to add each time, `MaxIncrements` (100 by default) |

Write the durations as `hh:mm:ss`, or `d.hh:mm:ss`: `"00:00:05"` is 5 seconds, but `"5"` is **5 days**.  

The incremental types keep growing while the resource fails, and return to `MinBackoff` on the first success.  

An incomplete configuration, or one with negative values, throws an `IncorrectInitializationException` when the circuit breaker is injected.  

## Your own strategies
Extend `BreakerStrategy` to decide when to open the circuit, or implement `IBackoffStrategy` to decide for how long. Give them a name and choose it in the configuration, with your settings in `Options`:  
```csharp
// Opens when too many of the last calls failed.
public class FailureRateStrategy(int calls, double maxRate, IBackoffStrategy backoff) : BreakerStrategy
{
    private readonly Queue<bool> results = new();

    public override void RegisterSucess()
    {
        Register(isFailure: false);
        backoff.Reset();
        Breaker?.Close();
    }
    public override void RegisterFailure()
    {
        if (!Register(isFailure: true)) return;
        // Otherwise a single failure would open it again after the recovery.
        results.Clear();
        Breaker?.Open(backoff.Duration);
    }
    public override void RegisterUncontrolledFailure() => RegisterFailure();

    private bool Register(bool isFailure)
    {
        results.Enqueue(isFailure);
        if (results.Count > calls) results.Dequeue();
        return results.Count == calls && results.Count(failed => failed) > calls * maxRate;
    }
}

builder.Services.AddBreakerStrategy("FailureRate", (services, config, backoff) => 
    new FailureRateStrategy(config.Options!.GetValue<int>("Calls"), config.Options!.GetValue<double>("MaxRate"), backoff));
builder.Services.AddCircuitBreaker(builder.Configuration);
```
```json
"Strategy": { "Type": "FailureRate", "Options": { "Calls": 20, "MaxRate": 0.5 } }
```
* `AddBackoffStrategy` does the same for a backoff, and `AddCircuitBreakerType` for a circuit breaker, which may extend `CircuitBreaker`, `BlockingCircuitBreaker`, `EventDrivenCircuitBreaker` or `AbstractBreaker`. To do something with the calls that aren't allowed, override `OnRejected` and, if it waits, `OnRejectedAsync` too.
* Return a new instance each time: they have state, and each circuit breaker needs its own.
* A strategy, and its backoff, is called by one thread at a time and with the circuit locked, so it must be fast and needs no locks of its own.
* `RegisterSucess` must close the circuit. Otherwise, after a backoff it would never go back to normal.

## After the backoff
* A single call is allowed, to test the resource: the circuit closes if it succeeds, and opens again if it fails, whatever the threshold. If the test takes longer than the backoff, another call is allowed and the result of the first one is ignored.
* What the other calls do meanwhile depends on the type:

  | Type | `Wrap` | `WrapAsync` |
  |---|---|---|
  | `CircuitBreaker` | Fails immediately | Fails immediately |
  | `BlockingCircuitBreaker` | Fails immediately | Waits for the result of the test |
  | `EventDrivenCircuitBreaker` | Fails immediately | Waits for the result of the test |

  Those that wait are executed if the test succeeds. If it fails they aren't, and throw an `OpenCircuitException`: immediately, or at the end of the new backoff with a `BlockingCircuitBreaker`. This way a subscriber doesn't keep returning messages to the queue.
* Calls that started before the circuit opened are ignored, whether they succeed or fail.
* `ReportHealthStatusAsync` reports `Unhealthy` while the circuit is open, `Degraded` after the backoff and until a test succeeds, and `Healthy` when it is closed.

## Events
`OnOpen` and `OnReset` accept asynchronous listeners, which return a `Task`:  
```csharp
circuit.OnOpen += async _ => await subscriber.UnSubscribeAsync();
circuit.OnReset += async _ => await subscriber.ResetAsync();
```
* They are called in the order of the changes, but the circuit breaker doesn't wait for them to end. A slow one, such as a subscriber waiting for its queue, doesn't delay the others.
* `OnReset` may be called before the listeners of `OnOpen` end, if they take longer than the backoff. The subscribers of FastCSharp handle it: the last call wins. If yours can't overlap, synchronize them.
* If one fails, the error is logged, and neither the other listeners nor the circuit are affected.
* The protected call doesn't wait for them, nor gets their errors.
* The part of a listener before its first `await` does delay the others, so don't block there.

## Circuit Breaker Workflows

### 1. BlockingCircuitBreaker with FailureThresholdStrategy

```mermaid
flowchart TD
    A[Start Request] --> B{Is Circuit Open?}
    B -- Yes --> W[Wait for the End of the Backoff]
    W --> C[Throw OpenCircuitException]
    B -- No --> D[Execute Callback]
    D --> E{Exception Thrown?}
    E -- No --> F[Register Success]
    F --> G[Return Result]
    E -- Yes --> H{Is CircuitException?}
    H -- Yes --> I[Register Failure]
    H -- No --> J[Register Uncontrolled Failure]
    I --> K{Failure Threshold Exceeded?}
    J --> K
    K -- Yes --> L["`Open Circuit 
                    (Start of the Backoff)`"]
    K -- No --> M[Rethrow the Exception]
    L --> M
```

### 2. EventDrivenCircuitBreaker with FailureThresholdStrategy

```mermaid
flowchart TD
    A[Start Request] --> B{Is Circuit Open?}
    B -- Yes --> C[Throw OpenCircuitException]
    B -- No --> D[Execute Callback]
    D --> E{Exception Thrown?}
    E -- No --> F[Register Success]
    F --> G[Return Result]
    E -- Yes --> H{Is CircuitException?}
    H -- Yes --> I[Register Failure]
    H -- No --> J[Register Uncontrolled Failure]
    I --> K{Failure Threshold Exceeded?}
    J --> K
    K -- Yes --> L["`Open Circuit 
                    (Trigger OnOpen Event)`"]
    K -- No --> M[Rethrow the Exception]
    L --> M
    L --> O[Start Backoff Timer]
    O --> N["´After Backoff, Try to Close 
            (Trigger OnReset Event)`"]
```

### 3. CircuitBreaker (Base) with FailureThresholdStrategy

```mermaid
flowchart TD
    A[Start Request] --> B{Is Circuit Open?}
    B -- Yes --> C[Throw OpenCircuitException]
    B -- No --> D[Execute Callback]
    D --> E{Exception Thrown?}
    E -- No --> F[Register Success]
    F --> G[Return Result]
    E -- Yes --> H{Is CircuitException?}
    H -- Yes --> I[Register Failure]
    H -- No --> J[Register Uncontrolled Failure]
    I --> K{Failure Threshold Exceeded?}
    J --> K
    K -- Yes --> L[Open Circuit]
    K -- No --> M[Rethrow the Exception]
    L --> M
```

> **Legend:**  
> - "CircuitException" refers to controlled exceptions (e.g., expected failures).  
> - "Uncontrolled Failure" refers to unexpected exceptions (e.g., runtime errors).  
> - "Backoff" is determined by the configured BackoffStrategy.

### Sequence Diagram: Successful Request

```mermaid
sequenceDiagram
    participant Client
    participant Breaker
    participant Callback

    Client->>Breaker: Wrap(callback)
    Breaker->>Breaker: Check if circuit is open
    alt Circuit Closed
        Breaker->>Callback: Execute callback
        Callback-->>Breaker: Return result
        Breaker-->>Client: Return result
    else Circuit Open
        Breaker-->>Client: Throw OpenCircuitException
    end
```

### Sequence Diagram: Failure and Circuit Opens

```mermaid
sequenceDiagram
    participant Client
    participant Breaker
    participant Callback

    Client->>Breaker: Wrap(callback)
    Breaker->>Breaker: Check if circuit is open
    alt Circuit Closed
        Breaker->>Callback: Execute callback
        Callback-->>Breaker: Throw Exception
        Breaker->>Breaker: Register failure
        Breaker->>Breaker: Check failure threshold
        opt Threshold Exceeded
            Breaker->>Breaker: Open circuit
        end
        Breaker-->>Client: Rethrow Exception
    else Circuit Open
        Breaker-->>Client: Throw OpenCircuitException
    end
```

### Sequence Diagram: Circuit Half-Open and Recovery

```mermaid
sequenceDiagram
    participant Client
    participant Breaker
    participant Callback

    Breaker->>Breaker: After backoff, set HALF_CLOSED
    Client->>Breaker: Wrap(callback)
    Breaker->>Breaker: Check if circuit is half-closed
    Breaker->>Callback: Execute callback
    Callback-->>Breaker: Return result
    Breaker->>Breaker: Register success
    Breaker->>Breaker: Close circuit
    Breaker-->>Client: Return result
```

## Migrating to 4.0
* `WrapAsync` of a `BlockingCircuitBreaker` no longer blocks the thread while the circuit is open, so it returns at once: await its result. It also waits while the resource is being tested, instead of failing.
* Negative values in the configuration throw an exception. They used to be accepted, and with a negative duration the circuit didn't stay open.
* Cancelled calls no longer count as failures. See [Usage](#usage) if you make your own timeouts with `CancelAfter`.
* The listeners of `OnOpen` and `OnReset` return a `Task`, instead of `void`. Asynchronous ones don't change. In the others, add `return Task.CompletedTask`.
* Circuit breakers are only available through dependency injection. `CircuitBreakerFactory` and `CircuitBreakerBuilder` were removed, and the circuit breakers can't be created with `new`. Use `services.AddCircuitBreaker(configuration)` and inject `ICircuitBreaker` or `IEventDrivenCircuitBreaker`.
* Custom strategies, backoffs and circuit breakers are added to the services. See [Your own strategies](#your-own-strategies). A `BreakerStrategy` now has access to its `Breaker`, without which it could not open the circuit.
* A missing configuration section used to disable the circuit breaker with a warning. It now throws an exception: use `"Enabled": false` instead.
* .NET 10 is required.
