# Pool
Object Pool composed by individuals that can be used and reused. When disposed, individuals are returned to the pool making this an easy to use, Thread safe object pool.

## Configuration
`PoolConfig` has the following settings:  

| Setting | |
|---|---|
| `Name` | Identifies the pool in the log |
| `MinSize`, `MaxSize` | How many individuals to keep, and how many there may be at most |
| `DefaultWaitTimeout` | How long to wait for an individual before throwing a `TimeoutException`, 1 second by default |
| `Initialize` | Whether to create `MinSize` individuals at once, instead of when needed |
| `GatherStats` | Whether to gather statistics, `true` by default |
| `StatsLog` | When to write the statistics to the log |

## Statistics
`Stats` has the totals since the pool was created. `FullStatsReport` is a JSON document with the total and the history of the last 60 seconds, 60 minutes, 24 hours, 31 days, 12 months and every year:  
```json
{
  "total": { "start": "2026-12-01T09:12:44Z", "requests": 1200, "hits": 1190, "misses": 10, "waits": 10, "timeouts": 0, "errors": 0, "returns": 1200, "disposed": 0, "purges": 0, "sizeChanges": 5, "minSize": 0, "maxSize": 5 },
  "seconds": [ ],
  "minutes": [ { "start": "2026-12-01T10:15:00Z", "requests": 20, "hits": 20 } ],
  "hours": [ ], "days": [ ], "months": [ ], "years": [ ]
}
```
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
Each pool writes one line of JSON with the level `Information` and the category `FastCSharp.Pool.Stats`, which you can send to its own file or silence in the configuration of the log. It has the `total` since the previous line and the counts by hour. Nothing is cleared from `FullStatsReport`.  

Keep in mind that:  
* The schedule has 5 fields and is in the local time of the server, which in containers is usually UTC.
* An invalid schedule throws an `IncorrectInitializationException` when the pool is created.
* Only the last 24 hours have detail by hour. With a longer interval between lines, the total is still complete but part of the detail is lost.
* When a line isn't written on the hour, that hour is incomplete, and appears again, complete, in the next one. Add the totals of several lines, not their hours.
* If the process is killed, what happened since the last line is lost.

## Waiting for an individual
When all the individuals are in use, a request sleeps, without using a thread, until one is returned or there is room for a new one. It throws a `TimeoutException` if that takes too long, or an `ObjectDisposedException` if the pool is disposed meanwhile. The one waiting the longest is woken first, but a new request may still get ahead of it.  

## Lost individuals
Always dispose an individual, preferably with `await using`. When a request times out, the pool replaces the individuals that were garbage collected without being returned, and logs a warning.  

## Migrating to 3.0
* `FullStatsReport` has a new format, with the history of each window.
* The classes `PoolStats`, `PoolStatsPeriod` and `CurrentTimeFrames` are no longer public. Use `IPoolStats` and `FullStatsReport`.
* Requests waiting for an individual when the pool is disposed throw an `ObjectDisposedException` at once, instead of a `TimeoutException` later.
* Override `CloseValueAsync()` instead of calling `DisposeValue(bool)` to close the value of an individual.
* .NET 10 is required.
