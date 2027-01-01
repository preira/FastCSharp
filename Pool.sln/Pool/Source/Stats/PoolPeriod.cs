using System.Text.Json;

namespace FastCSharp.Pool;

internal enum PoolEvent { Request, Hit, Return, Error, Purge, Wait, Timeout, Disposed, SizeChange }

/// <summary>
/// What happened in the pool during a period of time.
/// </summary>
internal sealed class PoolPeriod : IPoolStats
{
    private readonly long[] counts;
    private int minSize;
    private int maxSize;
    private DateTime lastEvent;
    public DateTime PeriodStart { get; }

    public PoolPeriod(DateTime start, int size)
    {
        counts = new long[Enum.GetValues<PoolEvent>().Length];
        PeriodStart = lastEvent = start;
        minSize = maxSize = size;
    }

    private PoolPeriod(PoolPeriod other)
    {
        counts = [.. other.counts];
        (PeriodStart, lastEvent, minSize, maxSize) = (other.PeriodStart, other.lastEvent, other.minSize, other.maxSize);
    }

    public PoolPeriod Copy() => new(this);

    public void Add(PoolEvent poolEvent, int count, int size, DateTime now)
    {
        counts[(int)poolEvent] += count;
        minSize = Math.Min(minSize, size);
        maxSize = Math.Max(maxSize, size);
        lastEvent = now;
    }

    private long this[PoolEvent poolEvent] => counts[(int)poolEvent];
    private double Ratio(PoolEvent poolEvent) => (double)this[poolEvent] / Math.Max(1, RequestCount);

    public long RequestCount => this[PoolEvent.Request];
    public double HitRatio => Ratio(PoolEvent.Hit);
    public double ReturnRatio => Ratio(PoolEvent.Return);
    public double ErrorRatio => Ratio(PoolEvent.Error);
    public double PurgeRatio => Ratio(PoolEvent.Purge);
    public double WaitRatio => Ratio(PoolEvent.Wait);
    public double TimeoutRatio => Ratio(PoolEvent.Timeout);
    public double DisposedRatio => Ratio(PoolEvent.Disposed);
    public double SizeChangeEventsRatio => Ratio(PoolEvent.SizeChange);
    public double SizeChangeEventsPerMinute => this[PoolEvent.SizeChange] / Math.Max(1, (lastEvent - PeriodStart).TotalMinutes);
    public double MaxSize => maxSize;
    public double MinSize => minSize;

    public JsonDocument ToJson() => JsonSerializer.SerializeToDocument(ToReport());

    /// <summary>
    /// Counts instead of ratios, so that several periods or pools can be added.
    /// </summary>
    public Dictionary<string, object> ToReport() => new()
    {
        ["start"] = PeriodStart,
        ["requests"] = RequestCount,
        ["hits"] = this[PoolEvent.Hit],
        ["misses"] = RequestCount - this[PoolEvent.Hit],
        ["waits"] = this[PoolEvent.Wait],
        ["timeouts"] = this[PoolEvent.Timeout],
        ["errors"] = this[PoolEvent.Error],
        ["returns"] = this[PoolEvent.Return],
        ["disposed"] = this[PoolEvent.Disposed],
        ["purges"] = this[PoolEvent.Purge],
        ["sizeChanges"] = this[PoolEvent.SizeChange],
        ["minSize"] = minSize,
        ["maxSize"] = maxSize
    };
}
