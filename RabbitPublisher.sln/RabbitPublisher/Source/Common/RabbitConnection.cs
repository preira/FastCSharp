using System.Collections.Concurrent;
using FastCSharp.Exceptions;
using FastCSharp.RabbitCommon;
using RabbitMQ.Client;

namespace FastCSharp.RabbitPublisher.Common;

/// <summary>
/// A connection shared by several channels. Its state belongs to RabbitConnections, and only changes with its lock.
/// </summary>
internal sealed class RabbitConnection(long number, bool isRecoverable)
{
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile IConnection? value;
    private volatile bool isDraining;
    private volatile bool isFailed;
    private volatile string? blockedReason;
    private volatile int channels;
    private int available;

    /// <summary>The oldest connection has the lowest number.</summary>
    public long Number => number;

    /// <summary>
    /// How many channels it has, including the ones being created. It is only closed when there are none.
    /// </summary>
    public int Channels { get => channels; set => channels = value; }

    /// <summary>
    /// The connection with the lowest value is used first: the one with fewer channels in use, including the ones being created. 
    /// One that is down, or blocked, comes last. Otherwise, since it fails fast, it would seem free and get all the messages.
    /// </summary>
    public int Load => value is { IsOpen: false } || blockedReason != null ? int.MaxValue : channels - Volatile.Read(ref available);

    /// <summary>One of its channels became available, or no longer is.</summary>
    public void OnAvailabilityChanged(bool isAvailable) => Interlocked.Add(ref available, isAvailable ? 1 : -1);

    /// <summary>
    /// It isn't needed: its channels are closed when they are returned, and then the connection too.
    /// </summary>
    public bool IsDraining { get => isDraining; set => isDraining = value; }

    public bool IsClosing { get; set; }
    public Task Closed => closed.Task;

    /// <summary>
    /// It could not be opened, or was lost and doesn't recover by itself. If it can't recover because of a permanent error, 
    /// another one is opened for the next message, which gets that error, or works if it was corrected meanwhile.
    /// </summary>
    public bool IsLost => isFailed || (!isRecoverable && value is { IsOpen: false });
    public bool IsOpen => value is { IsOpen: true };

    /// <summary>
    /// Why the broker isn't accepting messages from this connection, e.g. because it is low on memory. Otherwise, null.
    /// </summary>
    public string? BlockedReason => blockedReason;

    public void ThrowIfBlocked()
    {
        if (blockedReason is { } reason) throw new ResourceUnavailableException($"The broker isn't accepting messages: {reason}.");
    }

    /// <summary>
    /// The exchanges and queues that are known to exist. Forgotten when the connection is lost.
    /// </summary>
    public ConcurrentDictionary<(string Exchange, string? Queue), bool> Destinations { get; } = new();

    /// <summary>The same task for all the channels that are waiting for the connection.</summary>
    public Task<IConnection> Opening { get; private set; } = null!;

    public void Open(Func<Task<IConnection>> open)
    {
        Opening = Task.Run(async () =>
        {
            try
            {
                var opened = await open();
                opened.ConnectionRecoveryErrorAsync += (_, args) =>
                {
                    if (RabbitErrors.AsPermanent(args.Exception, "") != null) isFailed = true;
                    return Task.CompletedTask;
                };
                // The broker only tells it after the first message that it doesn't accept.
                opened.ConnectionBlockedAsync += (_, args) =>
                {
                    blockedReason = args.Reason;
                    return Task.CompletedTask;
                };
                opened.ConnectionUnblockedAsync += (_, _) =>
                {
                    blockedReason = null;
                    return Task.CompletedTask;
                };
                // When it recovers, it is a new connection to the broker.
                opened.ConnectionShutdownAsync += (_, _) =>
                {
                    blockedReason = null;
                    Destinations.Clear();
                    return Task.CompletedTask;
                };
                return value = opened;
            }
            catch
            {
                isFailed = true;
                throw;
            }
        });
        // There may be no one waiting for it.
        _ = Opening.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    public void SetClosed() => closed.TrySetResult();
}
