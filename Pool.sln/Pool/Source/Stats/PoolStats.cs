using System.Text.Json;

namespace FastCSharp.Pool;

/// <summary>
/// Counts the events of a pool since it was created, and in the last 60 seconds, 60 minutes, 24 hours, 31 days, 
/// 12 months and every year. The memory used doesn't depend on the number of events. All the dates are UTC.
/// </summary>
internal sealed class PoolStats
{
    private readonly Lock _lock = new();
    private readonly TimeProvider timeProvider;
    private readonly PoolPeriod total;
    private readonly PoolWindow hours = new("hours", 24, t => t.Date.AddHours(t.Hour), (t, n) => t.AddHours(n));
    private readonly PoolWindow[] windows;
    private PoolPeriod sinceFlush;
    private int size;

    public PoolStats(TimeProvider timeProvider)
    {
        this.timeProvider = timeProvider;
        total = new(Now, size);
        sinceFlush = new(Now, size);
        windows =
        [
            new("seconds", 60, t => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, t.Kind), (t, n) => t.AddSeconds(n)),
            new("minutes", 60, t => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, t.Kind), (t, n) => t.AddMinutes(n)),
            hours,
            new("days", 31, t => t.Date, (t, n) => t.AddDays(n)),
            new("months", 12, t => t.Date.AddDays(1 - t.Day), (t, n) => t.AddMonths(n)),
            new("years", null, t => t.Date.AddDays(1 - t.DayOfYear), (t, n) => t.AddYears(n))
        ];
    }

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    public void Add(PoolEvent poolEvent, int count = 1)
    {
        lock (_lock)
        {
            var now = Now;
            total.Add(poolEvent, count, size, now);
            sinceFlush.Add(poolEvent, count, size, now);
            foreach (var window in windows) window.Current(now, size).Add(poolEvent, count, size, now);
        }
    }

    public void AddRequest(bool isHit)
    {
        lock (_lock)
        {
            Add(PoolEvent.Request);
            if (isHit) Add(PoolEvent.Hit);
        }
    }

    public void UpdateSize(int newSize)
    {
        lock (_lock)
        {
            if (size == newSize) return;
            size = newSize;
            Add(PoolEvent.SizeChange);
        }
    }

    public IPoolStats Total { get { lock (_lock) return total.Copy(); } }

    /// <summary>
    /// The total and all the windows, without the periods when nothing happened.
    /// </summary>
    public JsonDocument ToJson()
    {
        lock (_lock)
        {
            var now = Now;
            Dictionary<string, object> report = new() { ["total"] = total.ToReport() };
            foreach (var window in windows) report[window.Name] = window.ToReport(now);
            return JsonSerializer.SerializeToDocument(report);
        }
    }

    /// <summary>
    /// What happened since the previous flush, in total and by hour. The windows aren't cleared.
    /// </summary>
    public string Flush(string poolName)
    {
        lock (_lock)
        {
            var now = Now;
            var flushed = sinceFlush;
            sinceFlush = new(now, size);
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["pool"] = poolName,
                ["end"] = now,
                ["total"] = flushed.ToReport(),
                [hours.Name] = hours.ToReport(now, flushed.PeriodStart)
            });
        }
    }
}

/// <summary>
/// The last periods with the same length, such as the last 60 minutes.
/// </summary>
/// <param name="name">What the periods are, such as "minutes".</param>
/// <param name="length">How many periods to keep, or null to keep them all.</param>
/// <param name="startOf">The start of the period a date belongs to.</param>
/// <param name="add">Adds a number of periods to a date.</param>
internal sealed class PoolWindow(string name, int? length, Func<DateTime, DateTime> startOf, Func<DateTime, int, DateTime> add)
{
    private readonly Queue<PoolPeriod> periods = new();
    private PoolPeriod? current;
    public string Name => name;

    public PoolPeriod Current(DateTime now, int size)
    {
        // The clock may go back, when it is adjusted: the current period goes on.
        if (current != null && now < add(current.PeriodStart, 1)) return current;

        current = new(startOf(now), size);
        periods.Enqueue(current);
        RemoveOld(now);
        return current;
    }

    private void RemoveOld(DateTime now)
    {
        if (length == null) return;
        var oldest = add(startOf(now), 1 - (int)length);
        while (periods.TryPeek(out var period) && period.PeriodStart < oldest) periods.Dequeue();
        if (periods.Count == 0) current = null;
    }

    public List<Dictionary<string, object>> ToReport(DateTime now, DateTime? from = null)
    {
        RemoveOld(now);
        return periods.Where(p => from == null || p.PeriodStart >= startOf((DateTime)from)).Select(p => p.ToReport()).ToList();
    }
}
