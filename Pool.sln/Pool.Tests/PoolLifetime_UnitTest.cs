using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FastCSharp.Pool.Tests;

/// <summary>
/// Everything that is created must be closed once, nothing may be kept in memory without being needed, 
/// and what outlives a request must not keep what belongs to it.
/// </summary>
public class PoolLifetime_UnitTest
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What was created and closed, as a broker would see it.
    /// </summary>
    private sealed class Resources
    {
        private readonly object sync = new();
        private int open;
        public int Created, Closed, Peak;
        public int Open { get { lock (sync) return open; } }
        public Resource New()
        {
            lock (sync)
            {
                Created++;
                Peak = Math.Max(Peak, ++open);
            }
            return new(this);
        }
        public void Close() { lock (sync) { Closed++; open--; } }
    }

    private sealed class Resource(Resources all) : IDisposable
    {
        public int Users;
        public void Dispose() => all.Close();
    }

    private sealed class Lent(Resource value, Func<Task>? close = null) : Individual<Resource>(value)
    {
        public Resource Use(object owner) => GetValue(owner);
        protected override async ValueTask CloseValueAsync()
        {
            if (close != null) await close();
            await base.CloseValueAsync();
        }
    }

    private static AsyncPool<Lent, Resource> NewPool(int maxSize, CreateAsync<Lent> create, bool gatherStats = false, TimeSpan? closeTimeout = null) => 
        new(create, NullLoggerFactory.Instance, new PoolConfig { MaxSize = maxSize, GatherStats = gatherStats, CloseTimeout = closeTimeout, DefaultWaitTimeout = Limit });

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var start = Environment.TickCount64; !condition(); await Task.Delay(20))
        {
            Assert.True(Environment.TickCount64 - start < Limit.TotalMilliseconds, $"Not in time: {what}.");
        }
    }

    private static Task Collected(string what, params WeakReference[] references) => Eventually(() =>
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return references.All(r => !r.IsAlive);
    }, $"{what} is garbage collected");

    [Fact]
    public async Task ReturningABrokenOneDoesNotWaitForItToClose()
    {
        var all = new Resources();
        var mayClose = new TaskCompletionSource();
        await using var pool = NewPool(1, () => Task.FromResult(new Lent(all.New(), () => mayClose.Task)));
        var broken = await pool.BorrowAsync(this);
        broken.IsStalled = true;
        await broken.DisposeAsync().AsTask().WaitAsync(Limit);

        Assert.Equal(0, all.Closed);
        // Meanwhile, it can't be used, and still has its place.
        Assert.Throws<InvalidOperationException>(() => broken.Use(this));
        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 50));

        mayClose.SetResult();
        Assert.NotSame(broken, await pool.BorrowAsync(this));
        Assert.Equal((1, 1), (all.Closed, all.Peak));
    }

    [Fact]
    public async Task DisposingWaitsForWhatIsClosingAndBeingCreated()
    {
        var all = new Resources();
        TaskCompletionSource mayClose = new(), mayCreate = new();
        var isFirst = true;
        var pool = NewPool(2, async () =>
        {
            if (!isFirst) await mayCreate.Task;
            isFirst = false;
            return new Lent(all.New(), () => mayClose.Task);
        });
        var broken = await pool.BorrowAsync(this);
        var request = pool.BorrowAsync(this);
        broken.IsStalled = true;
        await broken.DisposeAsync();

        var disposing = new[] { pool.DisposeAsync().AsTask(), pool.DisposeAsync().AsTask() };
        await Assert.ThrowsAsync<ObjectDisposedException>(() => request.WaitAsync(Limit));
        mayClose.SetResult();
        await Eventually(() => all.Closed == 1, "the broken one closes");
        await Task.Delay(50);
        // Even the second one, for the creation.
        Assert.DoesNotContain(disposing, d => d.IsCompleted);

        mayCreate.SetResult();
        await Task.WhenAll(disposing).WaitAsync(Limit);
        Assert.Equal((2, 2, 0), (all.Created, all.Closed, all.Open));
    }

    [Fact]
    public async Task ACreationThatHangsDoesNotPreventDisposing()
    {
        var all = new Resources();
        var mayCreate = new TaskCompletionSource();
        var pool = NewPool(1, async () => { await mayCreate.Task; return new Lent(all.New()); }, closeTimeout: TimeSpan.FromMilliseconds(100));
        _ = pool.BorrowAsync(this).ContinueWith(t => t.Exception);
        await pool.DisposeAsync().AsTask().WaitAsync(Limit);

        // It is closed even so.
        mayCreate.SetResult();
        await Eventually(() => all.Closed == 1, "what was created too late is closed");
    }

    /// <summary>
    /// Random failures of everything that may fail, at the same time.
    /// </summary>
    [Fact]
    public async Task EverythingIsClosedOnceWhateverHappens()
    {
        const int maxSize = 5;
        var all = new Resources();
        var shared = 0;
        var outcomes = new ConcurrentDictionary<string, int>();
        var pool = NewPool(maxSize, async () =>
        {
            if (Random.Shared.Next(3) == 0) await Task.Delay(Random.Shared.Next(10));
            if (Random.Shared.Next(10) == 0) throw new IOException();
            var failsToClose = Random.Shared.Next(10) == 0;
            return new Lent(all.New(), async () =>
            {
                await Task.Yield();
                if (!failsToClose) return;
                all.Close();
                throw new IOException();
            });
        }, gatherStats: true);

        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 250; i++) await UseAsync(i);
        }))).WaitAsync(TimeSpan.FromSeconds(60));
        await pool.DisposeAsync().AsTask().WaitAsync(Limit);
        // The ones that were lost depend on the garbage collector.
        await Eventually(() => { GC.Collect(); GC.WaitForPendingFinalizers(); return all.Open == 0; }, "all are closed");

        Assert.Equal(0, shared);
        Assert.Equal(all.Created, all.Closed);
        Assert.InRange(all.Peak, 1, maxSize);
        // Otherwise this wouldn't be testing what it says.
        string[] expected = ["returned", "stalled", "lost", "failed", "timeout"];
        Assert.All(expected, o => Assert.True(outcomes.ContainsKey(o), $"None {o}: {string.Join(", ", outcomes)}"));

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task UseAsync(int i)
        {
            var owner = new object();
            var outcome = "returned";
            try
            {
                var lent = await pool.BorrowAsync(owner, i % 20 == 0 ? 0 : Limit.TotalMilliseconds);
                var value = lent.Use(owner);
                if (Interlocked.Increment(ref value.Users) != 1) Interlocked.Increment(ref shared);
                if (i % 5 == 0) await Task.Yield();
                Interlocked.Decrement(ref value.Users);
                if (Random.Shared.Next(200) == 0)
                {
                    outcomes.AddOrUpdate("lost", 1, (_, n) => n + 1);
                    lent = null;
                    GC.Collect();
                    return;
                }
                if (Random.Shared.Next(10) == 0)
                {
                    lent.IsStalled = true;
                    outcome = "stalled";
                }
                await lent.DisposeAsync();
            }
            catch (IOException) { outcome = "failed"; }
            catch (TimeoutException) { outcome = "timeout"; }
            outcomes.AddOrUpdate(outcome, 1, (_, n) => n + 1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostOneOnlyGivesItsPlaceAfterClosing(bool isAlreadyClosed)
    {
        var all = new Resources();
        await using var pool = NewPool(1, () => Task.FromResult(new Lent(all.New(), () => Task.Delay(100))));
        await Lose();
        for (var i = 0; i < 100; i++)
        {
            GC.Collect();
            // What a timeout does. It must not give the place of this one before it closes.
            await pool.PurgeInUse();
            try { await (await pool.BorrowAsync(this, 1)).DisposeAsync(); break; }
            catch (TimeoutException) { /* try again */ }
        }
        Assert.Equal((2, 1), (all.Created, all.Peak));

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task Lose()
        {
            var lent = await pool.BorrowAsync(new object());
            if (isAlreadyClosed) await lent.DisposeValueAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneThatClosesItselfOnlyGivesItsPlaceAfterClosing(bool isReturned)
    {
        var all = new Resources();
        var close = new TaskCompletionSource();
        await using var pool = NewPool(1, () => Task.FromResult(new Lent(all.New(), () => close.Task)));
        var lent = await pool.BorrowAsync(this);
        var closing = lent.DisposeValueAsync();

        if (isReturned) await lent.DisposeAsync();
        else await pool.PurgeInUse();
        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 100));
        Assert.Equal((1, 1), (all.Created, pool.Count));

        close.SetResult();
        await closing;
        await (await pool.BorrowAsync(this, Limit.TotalMilliseconds)).DisposeAsync();
        Assert.Equal((2, 1), (all.Created, all.Peak));
    }

    [Fact]
    public async Task ThePoolKeepsNothingOfTheRequestsThatEnded()
    {
        var all = new Resources();
        var fails = false;
        await using var pool = NewPool(1, () => fails ? throw new IOException() : Task.FromResult(new Lent(all.New())), gatherStats: true);
        var ended = await Requests();
        await Collected("what the requests used", ended);
        Assert.Equal(0, pool.Count);

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task<WeakReference[]> Requests()
        {
            object served = new(), late = new(), failed = new();
            var context = new object();
            new AsyncLocal<object>().Value = context;
            var lent = await pool.BorrowAsync(served);
            await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(late, 20));
            lent.IsStalled = true;
            await lent.DisposeAsync();
            await Eventually(() => pool.Count == 0, "it closes");
            fails = true;
            await Assert.ThrowsAsync<IOException>(() => pool.BorrowAsync(failed));
            return [new(served), new(late), new(failed), new(context), new(lent)];
        }
    }

    [Fact]
    public async Task APoolThatIsForgottenIsCollectedAndItsIndividualsAreClosed()
    {
        var all = new Resources();
        var pool = await Forget();
        await Collected("the pool", pool);
        await Eventually(() => all.Closed == 1, "its individual is closed");

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task<WeakReference> Forget()
        {
            // Until it is reduced to the minimum, it is kept by the timer that does it.
            var forgotten = new AsyncPool<Lent, Resource>(() => Task.FromResult(new Lent(all.New())), NullLoggerFactory.Instance,
                new PoolConfig { Shrink = new() { Strategy = "Unused", Period = TimeSpan.FromMilliseconds(50) } });
            await (await forgotten.BorrowAsync(this)).DisposeAsync();
            return new(forgotten);
        }
    }

    [Fact]
    public async Task TheTimersDoNotKeepTheContextOfWhoCreatedThePool()
    {
        var (pool, context) = await Task.Run(Create);
        await Collected("the context", context);
        await pool.DisposeAsync();

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (AsyncPool<Lent, Resource>, WeakReference) Create()
        {
            var context = new object();
            new AsyncLocal<object>().Value = context;
            return (NewPool(1, () => throw new IOException(), gatherStats: true), new(context));
        }
    }
}
