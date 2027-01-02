# FastCSharp.Pool
Reuse objects that are expensive to create, such as connections, instead of creating one for each request. An asynchronous and thread-safe object pool for .NET.  

* Waits for an object without using a thread, up to a timeout, and can be cancelled.
* Never has more than the maximum size, and [shrinks](#reducing-the-pool) when the load drops.
* [Replaces](#broken-individuals) the objects that break, and the ones that were never returned.
* Has [statistics](#statistics) and a health report.

Each object of the pool is called an individual. Requires .NET 10.  

## Usage
```Console
dotnet add package FastCSharp.Pool
```
Extend `Individual` with what can be done with the value, and create a pool that knows how to create it. This is the `Program.cs` of a project created with `dotnet new worker`:  
```csharp
using System.Net.Sockets;
using FastCSharp.Pool;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<Printer>();
builder.Services.AddSingleton<IAsyncPool<Connection>>(services => new AsyncPool<Connection, TcpClient>(
    async () =>
    {
        var client = new TcpClient();
        await client.ConnectAsync(builder.Configuration["Printer:Host"]!, builder.Configuration.GetValue<int>("Printer:Port"));
        return new Connection(client);
    },
    services.GetRequiredService<ILoggerFactory>(),
    builder.Configuration.GetSection("Printer:Pool").Get<PoolConfig>()));
using var host = builder.Build();
await host.Services.GetRequiredService<Printer>().PrintAsync("Hello"u8.ToArray());

// Lends a connection. Never gives the value to the caller, who could use it after returning it.
public class Connection(TcpClient client) : Individual<TcpClient>(client)
{
    public async Task SendAsync(object owner, byte[] data)
    {
        try
        {
            await GetValue(owner).GetStream().WriteAsync(data);
        }
        catch (IOException)
        {
            // The pool closes it, instead of lending it again.
            IsStalled = true;
            throw;
        }
    }
}

public class Printer(IAsyncPool<Connection> pool)
{
    public async Task PrintAsync(byte[] data)
    {
        // Returned to the pool at the end of the method.
        await using var connection = await pool.BorrowAsync(this);
        await connection.SendAsync(this, data);
    }
}
```
```json
{
  "Printer": {
    "Host": "192.168.1.20",
    "Port": 9100,
    "Pool": { "Name": "Printer", "MinSize": 1, "MaxSize": 10, "DefaultWaitTimeout": "00:00:02" }
  }
}
```
The pool is shared, so register it as a singleton. When the application stops, it closes the values.  

### Who owns an individual
The owner is the object given to `BorrowAsync`, usually `this`, until it returns the individual. It isn't the thread: after an `await`, the code may go on in another thread and still is the owner.  
* Any other object that tries to use it gets an `InvalidOperationException`, and so does the owner after returning it.
* The pool gives an individual to one request at a time. If an owner makes several requests, each one gets a different individual, but the pool can't tell apart who uses which: they all have the same owner. Keep each individual in a local variable, as in the example.

**The ownership doesn't make the value thread safe.** The pool doesn't prevent an owner from using the same individual in several tasks at the same time, nor notices it. Many values don't support it, such as a channel of RabbitMQ.  

### Patterns to follow and to avoid

| Do | Avoid | Because |
|---|---|---|
| Borrow one individual for each operation, in a local variable, with `await using` | Keeping an individual in a field, or in a singleton | Several requests would use it at the same time, and it would never be returned |
| Share the pool, or the object that borrows from it, among tasks | Sharing an individual among tasks, e.g. with `Task.WhenAll` or `Parallel.ForEachAsync` | Most values can only do one operation at a time |
| `await` everything that uses the individual before returning it | Starting an operation without `await` (`_ = connection.SendAsync(...)`) | It would go on after the individual was lent to someone else |
| Return what you have before borrowing again | Borrowing a second individual while holding the first | With the pool full, each task waits for what the others hold, until the timeout |
| Return it once, and forget it | Calling `DisposeAsync` again later | It would be taken from its new owner. See [Lost individuals](#lost-individuals) |
| Hold it only while using it | Holding it during slow work that doesn't need it, such as calling another service | The others wait for it |
| Set `IsStalled` when the value fails | Returning a broken value | It would be lent again |

Moving to another thread after an `await` is fine, since only one operation at a time uses the individual.  

## Configuration
`PoolConfig` has the following settings:  

| Setting | |
|---|---|
| `Name` | Identifies the pool in the log of the statistics and in the health report |
| `MinSize`, `MaxSize` | How many individuals to keep when [reducing the pool](#reducing-the-pool), 0 by default, and how many there may be at most, 5 by default or `MinSize` if it is higher |
| `DefaultWaitTimeout` | How long a request waits for an individual before throwing a `TimeoutException`, 1 second by default |
| `Shrink` | When to reduce the pool, after growing beyond `MinSize`. See [Reducing the pool](#reducing-the-pool) |
| `CloseTimeout` | How long an individual may take to close, 10 seconds by default |
| `Initialize` | Whether to create `MinSize` individuals at once, instead of when needed |
| `GatherStats` | Whether to gather statistics, `true` by default |
| `StatsLog` | When to write the statistics to the log |

Write the durations as `hh:mm:ss`, or `d.hh:mm:ss`: `"00:00:30"` is 30 seconds, but `"30"` is **30 days**.  

## Statistics
`Stats` has the totals since the pool was created. `FullStatsReport` is a JSON document with the total and the history of the last 60 seconds, 60 minutes, 24 hours, 31 days, 12 months and every year:  
```json
{
  "total": { "start": "2026-12-01T09:12:44Z", "requests": 1200, "hits": 1190, "misses": 10, "waits": 5, "timeouts": 0, "errors": 0, "returns": 1200, "disposed": 0, "purges": 0, "sizeChanges": 5, "minSize": 0, "maxSize": 5 },
  "seconds": [ ],
  "minutes": [ { "start": "2026-12-01T10:15:00Z", "requests": 20, "hits": 20 } ],
  "hours": [ ], "days": [ ], "months": [ ], "years": [ ]
}
```
* `misses` are the requests that found no individual available. Of those, `waits` are the ones that had to wait because the pool was full.
* Each period has the same counts as the total (some were omitted above). Counts can be added, so any interval can be calculated, such as a week from its days.
* Periods when nothing happened are left out.
* All dates are UTC.
* The memory used is fixed, no matter how many requests there are.
* The statistics are kept in memory: they belong to one instance of the application and are lost when it stops. That is what the log is for.

### Writing the statistics to the log
While gathering statistics, the pool also writes them to the log every day at 02:00, and once more when it is disposed. Choose another moment with a cron expression, or disable it:  
```json
"Pool": {
  "GatherStats": true,
  "StatsLog": { "Enabled": true, "Schedule": "0 2 * * *" }
}
```
Each pool writes one line of JSON with the level `Information` and the category `FastCSharp.Pool.Stats`, which you can send to its own file or silence in the configuration of the log. It has the `total` since the previous line and the counts by hour. While that level is disabled nothing is written, and the next line includes what happened meanwhile. Nothing is cleared from `FullStatsReport`.  

Keep in mind that:  
* The schedule has 5 fields and is in the local time of the server, which in containers is usually UTC.
* An invalid schedule throws an `IncorrectInitializationException` when the pool is created.
* Only the last 24 hours have detail by hour. With a longer interval between lines, the total is still complete but part of the detail is lost.
* When a line isn't written on the hour, that hour is incomplete, and appears again, complete, in the next one. Add the totals of several lines, not their hours.
* If the process is killed, what happened since the last line is lost.

## Getting an individual
The requests are served by order of arrival: whoever returns an individual and borrows again waits behind the ones that were already waiting.  

A request gets one that is available. If there is none, it sleeps, without using a thread, until there is:  
* **Below `MaxSize`**, the request starts the creation of a new individual. Several can be created at the same time, so the pool grows as fast as needed. The request gets the first one available, whether it is the new one or one that was returned meanwhile.
* **At `MaxSize`**, the request waits until an individual is returned or there is room for a new one.

No more are created than the requests need at the same time.  

The one returned longest ago is lent first. Override `Priority` in the individual to lend others first: the lowest value goes first, and it may change at any time. Override `OnAvailabilityChanged` to know when an individual becomes available, or no longer is.  

If one of them throws, the error is logged and the individual is still lent, since it only affects the order: with `Priority`, it is the last one. If the individual must be closed instead, set `IsStalled`. See [Broken individuals](#broken-individuals).  

The request ends in one of these ways:  

| What happens | The request |
|---|---|
| An individual is available within the timeout | Gets it |
| The creation it started fails within the timeout, and there is no other individual available for it | Throws the error of the creation |
| The timeout is reached | Throws a `TimeoutException`, whose message tells how many are in use, being created and being closed, and how many requests are waiting |
| The `CancellationToken` given to `BorrowAsync` is cancelled | Throws an `OperationCanceledException` |
| The pool is disposed | Throws an `ObjectDisposedException` |

**The timeout, or the cancellation, limits the request and not the creation**, which goes on. The individual stays in the pool for the next requests, so a slow creation isn't wasted. If it fails after the timeout, the error is only logged. The creation should have its own timeout, because it takes a place in the pool until it ends.  

**The next requests wait for a creation that is still going on**, instead of starting another one. When the resource is just slow, this avoids overloading it with more creations. But if a creation hangs and the requests come one at a time, they all reach the timeout until it ends, even if there is room in the pool: one more reason for the creation to have its own timeout.  

The creation runs without the context of the request, such as its log scopes, its trace and the values in an `AsyncLocal`, since the individual outlives the request.  

## Reducing the pool
A returned individual is always kept, since closing it could mean creating another one in the next request. When the pool is larger than `MinSize`, a strategy is asked at the end of each `Period` how many individuals are in excess. They are closed one at a time, starting with the ones that would be lent last and, among equals, the one returned longest ago. If the load rises meanwhile, it stops at the highest number in use at the same time.  

The pool is never reduced below `MinSize`, **but `MinSize` isn't a guarantee**: broken and lost individuals are only replaced when a request needs it. If all of them break, the pool may even be empty, until the next requests create others.  

| `Strategy` | Reduces the pool when | To |
|---|---|---|
| `LowLoad` | During the whole period, the individuals in use were less than `LoadThreshold` × `MinSize`, or none | `MinSize` |
| `Unused` | There are individuals that weren't needed at any moment of the period | The highest number that was in use at the same time |
| `Combined` (default) | Like `LowLoad`, after one period of low load. Otherwise, there are individuals that weren't needed at any moment of the last `UnusedPeriods` | `MinSize` with a low load. Otherwise, the highest number that was in use at the same time |

```json
"Pool": {
  "MinSize": 5, "MaxSize": 20,
  "Shrink": { "Strategy": "Combined", "Period": "00:01:00", "LoadThreshold": 0.8, "UnusedPeriods": 10 }
}
```
These are the default values: this pool returns to 5 after a whole minute with less than 4 in use. With a higher load, it closes what wasn't needed for 10 minutes.  

* **`LowLoad` keeps what a peak created while the load is above the threshold.** In the example, after a peak of 20, a constant use of 5 keeps the 20. `Combined` doesn't.
* With a `MinSize` of 1 or 0, `LowLoad` only reduces the pool after a period without any use.
* `Unused` reacts in one period whatever the load is, so peaks that repeat after more than a `Period` create individuals again. `Combined` waits for `UnusedPeriods` in a row, 10 minutes by default, before closing what a peak created.
* It may take up to two periods, since the current one may include the end of the peak.

### Your own strategy
Implement `IPoolShrinkStrategy`, give it a name and choose it in the configuration, with your settings in `Options`:  
```csharp
// Closes a few at a time.
public class GradualStrategy(int step) : IPoolShrinkStrategy
{
    public int GetExcess(PoolUsage usage) => Math.Min(step, usage.Size - usage.PeakInUse);
}

builder.Services.AddPoolShrinkStrategy("Gradual", (services, config) => new GradualStrategy(config.Options!.GetValue<int>("Step")));
```
```json
"Shrink": { "Strategy": "Gradual", "Options": { "Step": 2 } }
```
Without dependency injection, pass it to the constructor of `AsyncPool`.  

### When closing hangs
An individual keeps its place in the pool until it is closed, so there are never more than `MaxSize`. If it takes longer than `CloseTimeout`, a warning is logged and the place is given to another one. The strategy closes one individual at a time and stops if it hangs, so the others stay available.  

## Disposing the pool
Dispose the pool when the application stops, preferably with `DisposeAsync`. If it is registered as a singleton, the container does it.  
* The requests that are waiting get an `ObjectDisposedException`.
* The available individuals are closed. `DisposeAsync` waits for them, and also for the ones that were already being closed or created, so that none is left open. Each one has up to `CloseTimeout` to close, and so do the creations to end. After that a warning is logged.
* **It doesn't wait for the ones in use**, which are closed when their owners return them. Stop using the pool before disposing it.

A pool that is forgotten without being disposed is only garbage collected, and its individuals closed, after being reduced to `MinSize`. Its statistics stay in memory, and are still written to the log.  

## Lost individuals
Always dispose an individual, preferably with `await using`. If one is garbage collected without being returned, the pool closes it, gives its place to another one and logs a warning. When that happens is up to the garbage collector, and until then it takes a place in the pool.  

Returning an individual that is already available does nothing. **Don't return it again later**: the pool lends the same object to others, so it would be taken from its new owner.  

## What outlives a request
An individual is created, reduced and closed by the pool, in the background. So it must not use anything that belongs to a request:  
* The function that creates it, and `CloseValueAsync`, must not use scoped services: the scope may have already ended. In the example of [Usage](#usage), the services come from the application, because the pool is a singleton.
* The pool doesn't give them the context of the request, such as its log scopes, its trace and the values in an `AsyncLocal`, nor keeps a reference to the owner after the individual is returned.
* Don't keep the value outside of the individual, nor let the individual give it to the owner: it would be used after being lent to someone else.

## Broken individuals
Set `IsStalled`, or override it to calculate it, when an individual stops working. The pool closes it, instead of lending it again, both when it is returned and when it was already available. Whoever returns it doesn't wait for it to close, but its place is only given to another one after that. The available ones are checked when they are about to be lent and, while the pool is larger than `MinSize`, at the end of each `Period` of `Shrink`. If your `IsStalled` throws, the error is logged and the individual is closed.  

## Migrating to 3.0
* The synchronous `Pool`, `IPool` and `Borrow`, of version 1, no longer exist. Use `AsyncPool`, `IAsyncPool` and `await BorrowAsync`, give the pool a function that creates the individuals asynchronously, and return them with `await using` instead of `using`.
* `AsyncPool` is `sealed`, and its `ReturnAsync` and `PurgeInUse` are no longer public. Return an individual with its `DisposeAsync`. The pool already looks for the lost ones by itself.
* Returning a stalled individual doesn't wait for it to close.
* `DisposeAsync` waits for everything that the pool was closing or creating.
* `BorrowAsync` accepts a `CancellationToken`. Other implementations of `IAsyncPool`, and mocks, must accept it too.
* The requests are served by order of arrival. Before, a new request could overtake the ones that were waiting, which could reach the timeout.
* With `Initialize`, the pool no longer creates more than `MaxSize` individuals if it is used while starting.
* The function that creates the individuals no longer has the context of the request, such as the values in an `AsyncLocal`.
* After returning an individual, its owner gets an `InvalidOperationException` when trying to use it. It used to work until it was lent to another one.
* The health report has the `Name` of the pool, if it is configured, instead of the name of the class. Its description tells how many individuals are in use, available, being created and being closed.
* `PoolConfig.MinSize` and `MaxSize` are now `int?`. What is missing in the configuration has the default value, instead of 0.
* Returning an individual twice no longer closes it while it is available.
* A returned individual is no longer closed when more than 80% of `MinSize` are available. See [Reducing the pool](#reducing-the-pool).
* `FullStatsReport` has a new format, with the history of each window.
* The classes `PoolStats`, `PoolStatsPeriod` and `CurrentTimeFrames` are no longer public. Use `IPoolStats` and `FullStatsReport`.
* Requests waiting for an individual when the pool is disposed throw an `ObjectDisposedException` at once, instead of a `TimeoutException` later.
* Override `CloseValueAsync()` instead of calling `DisposeValue(bool)` to close the value of an individual.
* .NET 10 is required.
