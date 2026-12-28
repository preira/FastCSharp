using Cronos;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Logging;

namespace FastCSharp.Pool;

/// <summary>
/// Writes the statistics of a pool to the log on a schedule, and once more when the pool is disposed.
/// </summary>
internal sealed class PoolStatsLog : IDisposable
{
    public const string Category = "FastCSharp.Pool.Stats";
    // Longer waits are split, since timers have a limit and the clock may be adjusted meanwhile.
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(1);

    private readonly PoolStats stats;
    private readonly string poolName;
    private readonly CronExpression schedule;
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;
    private readonly ITimer timer;
    private DateTime? next;

    public PoolStatsLog(PoolStats stats, string poolName, string cron, ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        this.stats = stats;
        this.poolName = poolName;
        this.timeProvider = timeProvider;
        logger = loggerFactory.CreateLogger(Category);
        try
        {
            schedule = CronExpression.Parse(cron);
        }
        catch (Exception e) when (e is CronFormatException or ArgumentNullException)
        {
            throw new IncorrectInitializationException($"The schedule '{cron}' of the {nameof(PoolConfig.StatsLog)} of the pool '{poolName}' isn't a valid cron expression. {e.Message}", e);
        }
        next = NextFlush();
        timer = timeProvider.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Wait();
    }

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    // The schedule is in the local time of the server. It is null if the schedule never happens, such as on February 30.
    private DateTime? NextFlush() => schedule.GetNextOccurrence(Now, timeProvider.LocalTimeZone);

    private void Wait()
    {
        if (next == null) return;
        var wait = (DateTime)next - Now;
        // Rounded up, since timers truncate at milliseconds.
        wait = TimeSpan.FromMilliseconds(Math.Ceiling(Math.Clamp(wait.TotalMilliseconds, 0, MaxWait.TotalMilliseconds)));
        timer.Change(wait, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        if (Now >= next)
        {
            next = NextFlush();
            Flush();
        }
        Wait();
    }

    private void Flush()
    {
        try
        {
            // Otherwise they would be lost. They go in the next line that is written.
            if (!logger.IsEnabled(LogLevel.Information)) return;
            logger.LogInformation("{PoolStats}", stats.Flush(poolName));
        }
        catch (Exception)
        {
            // The logger failed, so there is nowhere to write this. Statistics must not stop the application.
        }
    }

    public void Dispose()
    {
        timer.Dispose();
        Flush();
    }
}
