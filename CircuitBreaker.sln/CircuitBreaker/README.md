# FastCSharp.CircuitBreaker
Stop calling a resource that is down, such as an HTTP API or a database, and give it time to recover. This circuit breaker for .NET is described in the configuration and used through dependency injection.  

* Opens after a number of consecutive failures, and tests the resource with a single call before closing.
* Has fixed, incremental and random backoffs, and accepts [your own strategies](#your-own-strategies).
* Has [events](#events) to alert someone or to pause something else, and a health report.
* Pauses a [FastCSharp.RabbitSubscriber](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md) while the circuit is open, [without changing its code](#in-a-subscriber).

Requires .NET 10. It doesn't retry by itself.  

## Should you use one?
No FastCSharp package uses a circuit breaker unless you do, because the library can't tell which failures matter in your application, nor how many are normal. See [why](https://github.com/preira/FastCSharp/blob/main/docs/adr/0001-circuit-breakers-are-chosen-by-the-application.md). **Choose the strategy with your own data**: how often the resource fails when it is healthy, how long its failures last, and how much it costs to try.  

| | Without a circuit breaker | With one |
|---|---|---|
| Intermittent failures | Each one costs only its own attempt | With a low `Threshold`, each one may stop everything. In our test, with 10% of failures and a backoff of 5 seconds, a subscriber went from about 1000 messages per second to **3** with a `Threshold` of 0. With 5 it made no difference |
| The resource is down | It gets all the attempts, which may prevent it from recovering. In a subscriber, the same message is delivered over and over, about 150 times per second in our test | It gets one attempt per backoff |
| Recovery | Noticed by the next attempt | Noticed only at the end of the backoff |
| Calls that don't need the resource | Not affected | They fail as well if they use the same circuit. In a subscriber, all the messages wait |
| Noticing the failure | By the errors of each call | By the health, `OnOpen` and the log. The calls that aren't made don't leave errors of the resource |

* The failures that count are the **consecutive** ones of everyone who shares the circuit. With many calls at the same time, one success among them starts again from 0.
* Use one circuit for each resource. Otherwise one that is down stops the calls to the others.
* To compare, set `"Enabled": false`: the code doesn't change.

## Usage
```Console
dotnet add package FastCSharp.CircuitBreaker
```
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
* An `InvalidMessageException`, of `FastCSharp.Exceptions`, counts neither as a failure nor as a success: the message is to blame, and not the resource.
* A timeout of `HttpClient` counts as a failure, since its exception has a `TimeoutException` inside. If you make your own timeout with `CancelAfter`, **it looks like any other cancellation and the circuit never opens**: in our test, not even after 50 in a row. Catch it and throw a `CircuitException`, or set `CountCancellations`.
* To count all the cancelled calls as failures, set `"CountCancellations": true`, next to `Strategy`. Don't do it if the calls are also cancelled by who made them, such as an HTTP request that the client abandons: a few of them would open the circuit to everyone.

Throw a `CircuitException` when the protected resource fails. Like `OpenCircuitException`, it is a `ResourceUnavailableException`, which tells FastCSharp.RabbitSubscriber that the message isn't to blame, so it **doesn't count towards the delivery limit** of the queue. Any other exception also opens the circuit, and does count. See [Choosing the exception](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#choosing-the-exception).  

The `RetryAfter` of an `OpenCircuitException` is what remains of the backoff. The subscribers of FastCSharp stop receiving messages until then, by themselves. The [events](#events) are for whatever else your application does when the circuit opens.  

### Several resources
A circuit breaker is a singleton: everyone who injects it shares the same circuit. Register one for each resource you want to protect, giving the name of its configuration section, and choose it with that name:  
```csharp
builder.Services.AddCircuitBreaker(builder.Configuration, "CatalogBreaker");
builder.Services.AddCircuitBreaker(builder.Configuration, "PaymentsBreaker");

public class Payments([FromKeyedServices("PaymentsBreaker")] ICircuitBreaker breaker) { }
```

### In a subscriber
To protect the whole callback of a subscriber, name the circuit breaker in the configuration of its queue. The worker doesn't change. To protect only a part of it, or several resources, wrap them as above. See [how to choose](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#adding-a-circuit-breaker).  

**Wrapping the same code twice with the same circuit, such as in both places, counts as one call.** The inner one tells the result.  

## Configuration
`Type` is one of:  

| Type | While the circuit is open |
|---|---|
| `CircuitBreaker` (default) | Calls fail immediately. |
| `BlockingCircuitBreaker` | Calls wait until the end of the backoff, and then fail. `Wrap` blocks the thread meanwhile, and `WrapAsync` doesn't. |
| `EventDrivenCircuitBreaker` | Calls fail immediately. Inject `IEventDrivenCircuitBreaker` to be notified with `OnOpen`, with `OnReset` at the end of the backoff, and with `OnClose` when the resource is back. See [Events](#events). |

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

The section name identifies the circuit breaker in the logs and in the health report.  

### Configuration errors
A wrong configuration throws an `IncorrectInitializationException`, whose message tells what to correct and is also logged as an error. That is the case of missing, negative or invalid values, and of unknown settings, such as `OpenImmediatly`, which would otherwise be ignored.  

The configuration is only read when the circuit breaker is injected for the first time. To find the errors when the application starts, instead of in the first request, ask for it before running:  
```csharp
var app = builder.Build();
app.Services.GetRequiredService<ICircuitBreaker>();
// Or, if there are several:
app.Services.GetRequiredKeyedService<ICircuitBreaker>("PaymentsBreaker");
app.Run();
```

## Your own strategies
Give your type a name, which can't be the one of a built-in type, and choose it in the configuration:  

| To decide | Create | Add it with | Choose it in |
|---|---|---|---|
| When to open the circuit | A class that extends `BreakerStrategy` | `AddBreakerStrategy` | `Strategy:Type` |
| For how long | A class that implements `IBackoffStrategy` | `AddBackoffStrategy` | `Backoff:Type` |
| What to do with the calls that aren't allowed | A class that extends `CircuitBreaker`, `BlockingCircuitBreaker`, `EventDrivenCircuitBreaker` or `AbstractBreaker` | `AddCircuitBreakerType` | `Type` |

The settings of a strategy or of a backoff go in its `Options`. This example has the three:  
```csharp
// Opens when too many of the last calls failed.
public class FailureRateStrategy(int calls, double maxRate, IBackoffStrategy backoff) : BreakerStrategy
{
    private readonly Queue<bool> results = new();
    private bool isRecovering;

    public override void RegisterSucess()
    {
        isRecovering = false;
        Register(isFailure: false);
        backoff.Reset();
        Breaker?.Close();
    }
    public override void RegisterFailure()
    {
        // While recovering, it is the test after the backoff that failed.
        if (!Register(isFailure: true) && !isRecovering) return;
        isRecovering = true;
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

// Doubles each time, up to a maximum.
public class DoublingBackoff(TimeSpan min, TimeSpan max) : IBackoffStrategy
{
    private int times;

    // Read once each time the circuit opens.
    public TimeSpan Duration
    {
        get
        {
            var duration = min * Math.Pow(2, times);
            if (duration >= max) return max;
            times++;
            return duration;
        }
    }
    public void Reset() => times = 0;
}

// Counts the calls that weren't allowed.
public class CountingBreaker(BreakerStrategy strategy) : CircuitBreaker(strategy)
{
    private int rejected;
    public int Rejected => rejected;

    protected override void OnRejected() => Interlocked.Increment(ref rejected);
}

builder.Services.AddBreakerStrategy("FailureRate", (services, config, backoff) => 
    new FailureRateStrategy(config.Options!.GetValue<int>("Calls"), config.Options!.GetValue<double>("MaxRate"), backoff));
builder.Services.AddBackoffStrategy("Doubling", (services, config) => 
    new DoublingBackoff(config.MinBackoff!.Value, config.Options!.GetValue<TimeSpan>("Max")));
builder.Services.AddCircuitBreakerType("Counting", (services, strategy) => new CountingBreaker(strategy));
builder.Services.AddCircuitBreaker(builder.Configuration);
```
```json
{
  "CircuitBreaker": {
    "Type": "Counting",
    "Strategy": { "Type": "FailureRate", "Options": { "Calls": 20, "MaxRate": 0.5 } },
    "Backoff": { "Type": "Doubling", "MinBackoff": "00:00:05", "Options": { "Max": "00:01:00" } }
  }
}
```
* `RegisterFailure` is called when a call throws a `CircuitException`, `RegisterUncontrolledFailure` when it throws any other exception, and `RegisterSucess` when it ends normally. None is called for cancelled calls, nor for those that started before the circuit opened.
* `Breaker` is only available after the constructor of the strategy.
* It is the strategy that calls `Reset` on its backoff, usually on a success.
* When the test after the backoff fails, the circuit opens again even if the strategy doesn't open it, but for the same time as before. For the backoff to grow, open it with a new `Duration`, as in the example.
* `OnRejected` is called without locks, by several threads at a time. If yours waits, override `OnRejectedAsync` too, so that `WrapAsync` doesn't block a thread.
* To inject `IEventDrivenCircuitBreaker`, extend `EventDrivenCircuitBreaker`.
* With `"Enabled": false`, your strategy and backoff aren't created, but your type of circuit breaker is.
* Return a new instance each time: they have state, and each circuit breaker needs its own.
* A strategy, and its backoff, is called by one thread at a time and with the circuit locked, so it must be fast and needs no locks of its own.
* `RegisterSucess` must close the circuit. Otherwise, after a backoff it would never go back to normal.

## Other libraries
To use the circuit breaker of another library, such as [Polly](https://www.pollydocs.org/), implement `ICircuitBreaker` with it:  
```csharp
public class PollyBreaker(string name, ResiliencePipeline pipeline, CircuitBreakerStateProvider state) : ICircuitBreaker
{
    public bool IsOpen => state.CircuitState is CircuitState.Open or CircuitState.Isolated;

    public Func<TInput, Task<TResult>> WrapAsync<TResult, TInput>(Func<TInput, Task<TResult>> callback) => async input =>
    {
        try { return await pipeline.ExecuteAsync(async _ => await callback(input)); }
        catch (BrokenCircuitException e) { throw Rejected(e); }
    };

    public Func<Task<TResult>> WrapAsync<TResult>(Func<Task<TResult>> callback)
    {
        var wrapped = WrapAsync<TResult, object?>(_ => callback());
        return () => wrapped(null);
    }

    public Func<TResult> Wrap<TResult>(Func<TResult> callback) => () =>
    {
        try { return pipeline.Execute(callback); }
        catch (BrokenCircuitException e) { throw Rejected(e); }
    };

    public Func<bool> Wrap(Action callback) => Wrap(() => { callback(); return true; });

    public Task<IHealthReport> ReportHealthStatusAsync() => Task.FromResult<IHealthReport>(
        new FastHealthReport(name, IsOpen ? FastHealthStatus.Unhealthy : FastHealthStatus.Healthy, $"Circuit is {state.CircuitState}"));

    // With RetryAfter, the subscribers stop receiving messages meanwhile.
    private OpenCircuitException Rejected(BrokenCircuitException e) => new($"The circuit '{name}' is open.", e) { RetryAfter = e.RetryAfter };
}
```
Register it with a name, as a **singleton**, since everyone who uses the resource must share the circuit:  
```csharp
var state = new CircuitBreakerStateProvider();
var pipeline = new ResiliencePipelineBuilder().AddCircuitBreaker(new() { StateProvider = state }).Build();
builder.Services.AddKeyedSingleton<ICircuitBreaker>("OrdersApi", new PollyBreaker("OrdersApi", pipeline, state));
```
It may then be injected with that name, or chosen in the queue of a subscriber, like the ones of this package. Wrapping the same code twice with it is up to that library.  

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
Use them to react to the state of the circuit, e.g. to alert someone, to use an alternative, or to pause something else. They are available in the `EventDrivenCircuitBreaker`.  

| Event | When | Argument |
|---|---|---|
| `OnOpen` | The circuit opens, **and each time it opens again** because the resource is still down, once per backoff | `CircuitOpened`, with the name of the circuit, `IsReopening`, `Since` and `Backoff` |
| `OnReset` | At the end of the backoff, **before testing the resource**, which may still be down | The circuit breaker |
| `OnClose` | A test succeeded: the resource is back | `CircuitClosed`, with the name of the circuit, `Since` and `Duration` |

**To alert someone**, ignore the times that it opens again:  
```csharp
circuit.OnOpen += async opened => { if (!opened.IsReopening) await alerts.SendAsync($"{opened.CircuitBreaker} is down"); };
circuit.OnClose += async closed => await alerts.ClearAsync($"{closed.CircuitBreaker} is back after {closed.Duration}");
```
**To pause something else**, such as a subscriber that doesn't use the circuit itself, don't ignore them:  
```csharp
circuit.OnOpen += async _ => await subscriber.UnSubscribeAsync();
circuit.OnReset += async _ => await subscriber.ResetAsync();
```
**Resume with `OnReset`, and not with `OnClose`.** The circuit only closes after a call succeeds. If what makes the calls waits for `OnClose`, there is no call and it waits forever.  

About the listeners, which return a `Task`:  
* They are called in the order of the changes, but the circuit breaker doesn't wait for them to end. A slow one, such as a subscriber waiting for its queue, doesn't delay the others.
* `OnReset` may be called before the listeners of `OnOpen` end, if they take longer than the backoff. The subscribers of FastCSharp handle it: the last call wins. If yours can't overlap, synchronize them.
* If one fails, the error is logged, and neither the other listeners nor the circuit are affected.
* The protected call doesn't wait for them, nor gets their errors.
* The part of a listener before its first `await` does delay the others, so don't block there.

## Log
All the types of circuit breaker log when the circuit opens and when it is still open after a test, as a `Warning`, and when it closes, as `Information`. While the resource is down that is one warning per backoff. To hide them, raise the level of the category, e.g. `"FastCSharp.Circuit.Breaker": "Error"` in `Logging:LogLevel`.  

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
    O --> N["`After Backoff, Try to Close 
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
* An `InvalidMessageException`, which is new, doesn't count as a failure.
* `CircuitException` and `OpenCircuitException` are a `ResourceUnavailableException`. **In a subscriber, they no longer count towards the delivery limit of the queue.** See [Migrating FastCSharp.RabbitSubscriber](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md#migrating-to-40).
* `WrapAsync` of a `BlockingCircuitBreaker` no longer blocks the thread while the circuit is open, so it returns at once: await its result. It also waits while the resource is being tested, instead of failing.
* A call inside another one of the same circuit counts once. Before, each one counted, and with a `CircuitBreaker` the circuit never closed again.
* The backoff doesn't depend on the clock of the machine. Before, if it was set back one hour, an open circuit stayed open for one more hour.
* Unknown settings in the configuration throw an exception, including any comment written as a setting. They used to be ignored.
* An unknown `Type` of circuit breaker throws an exception. It used to be replaced by a `CircuitBreaker`.
* The health report has the name of the configuration section, instead of the name of the class.
* Negative values in the configuration throw an exception. They used to be accepted, and with a negative duration the circuit didn't stay open.
* Cancelled calls no longer count as failures. If you make your own timeouts with `CancelAfter`, the circuit no longer opens because of them: set `"CountCancellations": true` to keep the previous behaviour. See [Usage](#usage).
* The listeners of `OnOpen` and `OnReset` return a `Task`, instead of `void`. Asynchronous ones don't change. In the others, add `return Task.CompletedTask`.
* The argument of `OnOpen` is a `CircuitOpened` instead of the circuit breaker. Listeners that don't use it don't change.
* **`OnClose` is new, and isn't the one of `CircuitBreakerBuilder`**, which was called at the end of the backoff, without testing the resource. Replace that one with `OnReset`. A subscriber that is resumed with the new `OnClose` stays paused forever.
* Other implementations of `IEventDrivenCircuitBreaker`, such as the ones for tests, need the new event.
* The log tells when the circuit opens, is still open and closes. See [Log](#log).
* Circuit breakers are only available through dependency injection. `CircuitBreakerFactory` and `CircuitBreakerBuilder` were removed, and the circuit breakers can't be created with `new`. Use `services.AddCircuitBreaker(configuration)` and inject `ICircuitBreaker` or `IEventDrivenCircuitBreaker`.
* Custom strategies, backoffs and circuit breakers are added to the services. See [Your own strategies](#your-own-strategies). A `BreakerStrategy` now has access to its `Breaker`, without which it could not open the circuit.
* A missing configuration section used to disable the circuit breaker with a warning. It now throws an exception: use `"Enabled": false` instead.
* .NET 10 is required.
