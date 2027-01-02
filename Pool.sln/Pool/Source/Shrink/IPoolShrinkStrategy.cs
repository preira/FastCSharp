namespace FastCSharp.Pool;

/// <summary>
/// How a pool was used during the last period.
/// </summary>
/// <param name="MinSize">The minimum size of the pool. The strategy never reduces it below that.</param>
/// <param name="MaxSize">The maximum size of the pool.</param>
/// <param name="Size">How many individuals there are now.</param>
/// <param name="PeakInUse">The highest number of individuals in use at the same time, at any moment of the period.</param>
public readonly record struct PoolUsage(int MinSize, int MaxSize, int Size, int PeakInUse);

/// <summary>
/// Decides when to reduce a pool that grew beyond its minimum size, to release resources.
/// </summary>
public interface IPoolShrinkStrategy
{
    /// <summary>
    /// Called at the end of each period, while the pool is larger than its minimum size.
    /// </summary>
    /// <returns>
    /// How many individuals to close, 0 to keep them all. Only the available ones are closed, and never below the minimum size 
    /// nor below how many were in use at the same time since this was called.
    /// </returns>
    int GetExcess(PoolUsage usage);
}

/// <summary>
/// Returns to the minimum size once the need for individuals settles below it: 
/// during the whole period, the individuals in use were less than a fraction of the minimum size, or none.
/// </summary>
/// <param name="loadThreshold">The fraction of the minimum size below which the load is low.</param>
public class LowLoadShrinkStrategy(double loadThreshold) : IPoolShrinkStrategy
{
    /// <inheritdoc/>
    public int GetExcess(PoolUsage usage)
    {
        var isLow = usage.PeakInUse == 0 || usage.PeakInUse < usage.MinSize * loadThreshold;
        return isLow ? usage.Size - usage.MinSize : 0;
    }
}

/// <summary>
/// Closes the individuals that weren't needed at any moment of the period, whatever the load is.
/// </summary>
public class UnusedShrinkStrategy : IPoolShrinkStrategy
{
    /// <inheritdoc/>
    public int GetExcess(PoolUsage usage) => usage.Size - usage.PeakInUse;
}

/// <summary>
/// Combines the other two: returns to the minimum size as soon as the load is low during one period, as LowLoad does. 
/// While it isn't, closes the individuals that weren't needed at any moment of the last periods, as Unused does.
/// </summary>
/// <param name="loadThreshold">The fraction of the minimum size below which the load is low.</param>
/// <param name="unusedPeriods">How many periods in a row an individual must be unnecessary, when the load isn't low.</param>
public class CombinedShrinkStrategy(double loadThreshold, int unusedPeriods) : IPoolShrinkStrategy
{
    private readonly LowLoadShrinkStrategy lowLoad = new(loadThreshold);
    private readonly Queue<int> peaks = new();

    /// <inheritdoc/>
    public int GetExcess(PoolUsage usage)
    {
        peaks.Enqueue(usage.PeakInUse);
        if (peaks.Count > unusedPeriods) peaks.Dequeue();

        var excess = lowLoad.GetExcess(usage);
        if (excess > 0 || peaks.Count < unusedPeriods) return excess;
        return usage.Size - peaks.Max();
    }
}
