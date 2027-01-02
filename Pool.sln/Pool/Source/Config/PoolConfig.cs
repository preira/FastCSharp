namespace FastCSharp.Pool;

/// <summary>
/// The settings of a pool.
/// </summary>
public class PoolConfig
{
    /// <summary>
    /// Identifies the pool in the log of the statistics and in the health report.
    /// </summary>
    public string? Name { get; set; }
    /// <summary>
    /// How many individuals to keep when reducing the pool. There may be fewer, if they break or weren't needed yet. By default 0, or 1 for the connections of a publisher.
    /// </summary>
    public int? MinSize { get; set; }
    /// <summary>
    /// How many individuals there may be at most. By default 5, or MinSize if it is higher.
    /// </summary>
    public int? MaxSize { get; set; }
    /// <summary>Whether to create MinSize individuals at once, instead of when they are needed. Disabled by default.</summary>
    public bool? Initialize { get; set; }
    /// <summary>Whether to gather statistics. By default true, or false for the channels of a publisher.</summary>
    public bool? GatherStats { get; set; }
    /// <summary>
    /// When to write the statistics to the log. Only applies when gathering them.
    /// </summary>
    public PoolStatsLogConfig? StatsLog { get; set; }
    /// <summary>
    /// How long a request may take to get an individual, 1 second by default.
    /// </summary>
    public TimeSpan? DefaultWaitTimeout { get; set; }
    /// <summary>
    /// When to reduce the pool, after growing beyond MinSize.
    /// </summary>
    public PoolShrinkConfig? Shrink { get; set; }
    /// <summary>
    /// How long an individual may take to close, 10 seconds by default. Meanwhile it still takes its place in the pool. 
    /// After that, the place is given to another one.
    /// </summary>
    public TimeSpan? CloseTimeout { get; set; }
}

/// <summary>
/// When to write the statistics to the log.
/// </summary>
public class PoolStatsLogConfig
{
    /// <summary>Whether to write them. Enabled by default.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// A cron expression with 5 fields, in the local time of the server. By default, every day at 02:00.
    /// </summary>
    public string Schedule { get; set; } = "0 2 * * *";
}
