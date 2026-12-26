using FastCSharp.Pool;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace FastCSharp.RabbitPublisher.Common;

/// <summary>
/// Shares the connections among the channels. A connection is only opened when the others have no room for more channels, 
/// and is only closed when it has none. The channels are managed by a pool, and this is its strategy to shrink: 
/// it reduces the connections, which take their channels with them.
/// </summary>
internal sealed class RabbitConnections(
    Func<Task<IConnection>> open, bool isRecoverable, int minSize, int maxSize, int maxChannels, IPoolShrinkStrategy strategy, ILogger logger) : IPoolShrinkStrategy
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private readonly object sync = new();
    // From the oldest to the newest.
    private readonly List<RabbitConnection> connections = new();
    private long lastNumber;
    private bool disposed;

    public int Count { get { lock (sync) return connections.Count; } }

    /// <summary>
    /// Opens the minimum of connections, before they are needed.
    /// </summary>
    public void Initialize()
    {
        lock (sync)
        {
            while (connections.Count < minSize) Add();
        }
    }

    /// <summary>
    /// Reserves room for a channel. It must be released, even if the channel isn't created.
    /// </summary>
    public async Task<RabbitConnection> ReserveAsync()
    {
        while (true)
        {
            Task closing = Task.CompletedTask;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                foreach (var lost in connections.Where(c => c.IsLost && c.Channels == 0).ToList()) Close(lost);

                var available = connections.Where(c => !c.IsClosing && !c.IsLost && c.Channels < maxChannels).ToList();
                // The oldest first, so that the newest become unnecessary when the load is low. 
                // One that is draining is needed after all, and it is better than opening another.
                var connection = available.Find(c => !c.IsDraining) ?? available.FirstOrDefault();

                if (connection == null)
                {
                    var closings = connections.Where(c => c.IsClosing).Select(c => c.Closed).ToList();
                    if (connections.Count(c => !c.IsLost) < maxSize || closings.Count == 0) connection = Add();
                    // Closing takes a few seconds at most.
                    else closing = Task.WhenAny(closings);
                }

                if (connection != null)
                {
                    connection.IsDraining = false;
                    connection.Channels++;
                    return connection;
                }
            }
            await closing;
        }
    }

    /// <summary>
    /// Releases the room of a channel that was closed. The last one of a connection that isn't needed closes it.
    /// </summary>
    public async Task ReleaseAsync(RabbitConnection connection)
    {
        lock (sync)
        {
            connection.Channels--;
            if (connection.Channels > 0 || connection.IsClosing || !(connection.IsDraining || connection.IsLost)) return;
            Close(connection);
        }
        await connection.Closed;
    }

    /// <summary>
    /// Called by the pool of channels at the end of each period. Decides how many connections there should be, 
    /// and never closes channels by itself: the pool closes the ones of the connections that are draining.
    /// </summary>
    int IPoolShrinkStrategy.GetExcess(PoolUsage channels)
    {
        lock (sync)
        {
            var active = connections.Where(c => !c.IsDraining && !c.IsClosing && !c.IsLost).ToList();
            if (disposed || active.Count <= minSize) return 0;

            // How many connections would have been enough.
            var needed = Math.Min(active.Count, (channels.PeakInUse + maxChannels - 1) / maxChannels);
            var excess = Math.Min(strategy.GetExcess(new(minSize, maxSize, active.Count, needed)), active.Count - minSize);
            if (excess > 0) Drain(active.TakeLast(excess));
            return 0;
        }
    }

    /// <summary>
    /// Waits for the channels in use to be returned, up to the timeout, and closes all the connections.
    /// </summary>
    public async Task CloseAsync(TimeSpan timeout)
    {
        List<RabbitConnection> all;
        lock (sync)
        {
            disposed = true;
            all = connections.ToList();
            Drain(all);
        }
        await Task.WhenAll(all.Select(c => c.Closed)).WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        lock (sync)
        {
            foreach (var connection in all.Where(c => !c.IsClosing))
            {
                logger.LogWarning("Closing a connection with {Count} channels in use. What they are publishing may not be confirmed.", connection.Channels);
                Close(connection);
            }
        }
        await Task.WhenAll(all.Select(c => c.Closed));
    }

    private RabbitConnection Add()
    {
        var connection = new RabbitConnection(++lastNumber, isRecoverable);
        connections.Add(connection);
        connection.Open(open);
        return connection;
    }

    private void Drain(IEnumerable<RabbitConnection> unnecessary)
    {
        foreach (var connection in unnecessary)
        {
            connection.IsDraining = true;
            if (connection.Channels == 0) Close(connection);
        }
    }

    private void Close(RabbitConnection connection)
    {
        if (connection.IsClosing) return;
        connection.IsClosing = true;
        _ = Task.Run(() => CloseValueAsync(connection));
    }

    /// <summary>
    /// Closes the connection, waiting for the broker to acknowledge it. Otherwise the broker may see it as a connection loss. 
    /// But an unresponsive broker must not prevent the application from stopping, nor from opening another connection.
    /// </summary>
    private async Task CloseValueAsync(RabbitConnection connection)
    {
        try
        {
            var value = await connection.Opening.WaitAsync(CloseTimeout);
            try
            {
                if (value.IsOpen) await value.CloseAsync().WaitAsync(CloseTimeout);
            }
            finally
            {
                await value.DisposeAsync().AsTask().WaitAsync(CloseTimeout);
            }
        }
        catch (Exception) when (connection.Opening.IsFaulted)
        {
            // There is nothing to close, and whoever asked for it got the error.
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not close the connection gracefully.");
            // It may still be opening.
            if (!connection.Opening.IsCompleted) _ = connection.Opening.ContinueWith(task => task.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
        finally
        {
            lock (sync) connections.Remove(connection);
            connection.SetClosed();
        }
    }
}
