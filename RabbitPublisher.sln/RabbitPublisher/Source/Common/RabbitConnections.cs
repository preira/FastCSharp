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
    // How many channels fit in a connection. The broker may accept fewer than what is configured, which is only known after opening one.
    private int capacity = maxChannels;
    // Something changed that may give room to a channel.
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Count { get { lock (sync) return connections.Count; } }

    /// <summary>
    /// Why the broker isn't accepting messages. Otherwise, null.
    /// </summary>
    public string? BlockedReason { get { lock (sync) return connections.Select(c => c.BlockedReason).FirstOrDefault(r => r != null); } }

    /// <summary>
    /// Fails if no connection is accepting messages, without waiting for a channel.
    /// </summary>
    public void ThrowIfBlocked()
    {
        lock (sync)
        {
            var active = connections.Where(c => !c.IsClosing && !c.IsLost).ToList();
            if (active.TrueForAll(c => c.BlockedReason != null)) active.FirstOrDefault()?.ThrowIfBlocked();
        }
    }

    /// <summary>
    /// Whether there is a connection to the broker. Opens one if there is none.
    /// </summary>
    public async Task<bool> IsConnectedAsync(TimeSpan timeout)
    {
        RabbitConnection connection;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            CloseLost();
            if (connections.Any(c => c.IsOpen && !c.IsClosing)) return true;
            // The newest one may still be opening.
            connection = connections.LastOrDefault(c => !c.IsLost && !c.IsClosing) ?? Add();
        }
        await connection.Opening.WaitAsync(timeout);
        return connection.IsOpen;
    }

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
    /// Reserves room for a channel, in a connection that is open. It must be released, even if the channel isn't created. 
    /// If all the connections are full, waits until there is room.
    /// </summary>
    public async Task<RabbitConnection> ReserveAsync()
    {
        while (true)
        {
            RabbitConnection? connection;
            Task change;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                change = changed.Task;
                connection = FindRoom();
                if (connection != null)
                {
                    connection.IsDraining = false;
                    connection.Channels++;
                }
            }

            if (connection == null) await change;
            else if (await FitsAsync(connection)) return connection;
        }
    }

    /// <summary>
    /// Calls to this method <b>MUST</b> come with a lock.
    /// </summary>
    private RabbitConnection? FindRoom()
    {
        CloseLost();
        var available = connections.Where(c => !c.IsClosing && !c.IsLost && c.Channels < capacity).ToList();
        // The least busy. One that is draining is needed after all, and it is better than opening another.
        return available.Where(c => !c.IsDraining).MinBy(c => c.Load) ?? available.FirstOrDefault()
            // One that is closing still counts, for a few seconds at most.
            ?? (connections.Count(c => !c.IsLost) < maxSize ? Add() : null);
    }

    /// <summary>
    /// Waits for the connection to open. Then the limit of the broker is known, and there may be no room for the channel after all.
    /// </summary>
    private async Task<bool> FitsAsync(RabbitConnection connection)
    {
        IConnection value;
        try
        {
            value = await connection.Opening;
        }
        catch
        {
            await ReleaseAsync(connection);
            throw;
        }

        lock (sync)
        {
            if (value.ChannelMax > 0 && value.ChannelMax < capacity)
            {
                logger.LogWarning("The connections will have up to {ChannelMax} channels, which is the limit of the broker, instead of the {MaxChannels} of MaxChannels.", 
                    value.ChannelMax, capacity);
                capacity = value.ChannelMax;
            }
            if (connection.Channels <= capacity) return true;
            connection.Channels--;
            return false;
        }
    }

    private void CloseLost()
    {
        foreach (var lost in connections.Where(c => c.IsLost && c.Channels == 0).ToList()) Close(lost);
    }

    /// <summary>
    /// Wakes up who is waiting for room.
    /// </summary>
    private void Pulse()
    {
        changed.TrySetResult();
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// From now on no more channels are created, and whoever is waiting for room gives up.
    /// </summary>
    public void RejectRequests()
    {
        lock (sync)
        {
            disposed = true;
            Pulse();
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
            Pulse();
            if (connection.Channels > 0 || connection.IsClosing || !(connection.IsDraining || connection.IsLost)) return;
            Close(connection);
        }
        await connection.Closed;
    }

    /// <summary>
    /// Called by the pool of channels at the end of each period. Decides how many connections there should be, 
    /// and never closes channels by itself: the pool closes the ones of the connections that are draining.
    /// </summary>
    int IPoolShrinkStrategy.GetExcess(PoolUsage usage)
    {
        lock (sync)
        {
            var active = connections.Where(c => !c.IsDraining && !c.IsClosing && !c.IsLost).ToList();
            if (disposed || active.Count <= minSize) return 0;

            // How many connections would have been enough.
            var needed = Math.Min(active.Count, (usage.PeakInUse + capacity - 1) / capacity);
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
            lock (sync)
            {
                connections.Remove(connection);
                Pulse();
            }
            connection.SetClosed();
        }
    }
}
