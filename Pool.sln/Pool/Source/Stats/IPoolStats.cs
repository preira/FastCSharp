using System.Text.Json;

namespace FastCSharp.Pool;

/// <summary>
/// What happened in a pool during a period. The ratios are the number of events divided by the number of requests.
/// </summary>
public interface IPoolStats
{
    /// <summary>How many individuals were requested.</summary>
    public long RequestCount { get; }
    /// <summary>Requests that got an individual that was already available.</summary>
    public double HitRatio { get; }
    /// <summary>Individuals that were returned in working order.</summary>
    public double ReturnRatio { get; }
    /// <summary>Individuals that couldn't be created.</summary>
    public double ErrorRatio { get; }
    /// <summary>Individuals that were lost: garbage collected without being returned.</summary>
    public double PurgeRatio { get; }
    /// <summary>Requests that had to wait because the pool was full.</summary>
    public double WaitRatio { get; }
    /// <summary>Requests that gave up after waiting too long.</summary>
    public double TimeoutRatio { get; }
    /// <summary>Individuals that were closed.</summary>
    public double DisposedRatio { get; }
    /// <summary>Changes of the size of the pool.</summary>
    public double SizeChangeEventsRatio { get; }
    /// <summary>Changes of the size of the pool, per minute.</summary>
    public double SizeChangeEventsPerMinute { get; }
    /// <summary>The highest number of individuals that there were.</summary>
    public double MaxSize { get; }
    /// <summary>The lowest number of individuals that there were.</summary>
    public double MinSize { get; }
    /// <summary>The start of the period, in UTC.</summary>
    public DateTime PeriodStart { get; }
    /// <summary>The same as counts instead of ratios, so that several periods or pools can be added.</summary>
    public JsonDocument ToJson();
}
