using System.Collections.Concurrent;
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

    /// <summary>The oldest connection has the lowest number.</summary>
    public long Number => number;

    /// <summary>
    /// How many channels it has, including the ones being created. It is only closed when there are none.
    /// </summary>
    public int Channels { get; set; }

    /// <summary>
    /// It isn't needed: its channels are closed when they are returned, and then the connection too.
    /// </summary>
    public bool IsDraining { get => isDraining; set => isDraining = value; }

    public bool IsClosing { get; set; }
    public Task Closed => closed.Task;

    /// <summary>
    /// It could not be opened, or was lost and doesn't recover by itself.
    /// </summary>
    public bool IsLost => isFailed || (!isRecoverable && value is { IsOpen: false });
    public bool IsOpen => value is { IsOpen: true };

    /// <summary>
    /// The exchanges and queues that are known to exist.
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
                return value = await open();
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
