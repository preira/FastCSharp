using System.Runtime.CompilerServices;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace FastCSharp.Pool.Tests;

public class PoolShrink_UnitTest
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(60);
    private readonly FakeTimeProvider time = new();
    private int created;

    private sealed class Value(Task? close = null) : IDisposable, IAsyncDisposable
    {
        public int Closing;
        public void Dispose() => throw new NotSupportedException();
        public async ValueTask DisposeAsync() { Interlocked.Increment(ref Closing); if (close != null) await close; }
    }
    private sealed class Resource(Value value) : Individual<Value>(value)
    {
        public Value Inner => value;
        public long Rank;
        public int Available;
        public bool IsFaulty;
        // Only this one throws. Otherwise, all of them.
        public string? Faulty;
        private T Check<T>(T result, [CallerMemberName] string name = "") => 
            IsFaulty && (Faulty ?? name) == name ? throw new InvalidOperationException("faulty") : result;
        public override bool IsStalled { get => Check(base.IsStalled); set => base.IsStalled = value; }
        protected internal override long Priority => Check(Rank);
        protected internal override void OnAvailabilityChanged(bool isAvailable) => Available += Check(isAvailable ? 1 : -1);
    }

    // Individuals are created in the background, which in a busy machine may take longer than the default of 1 second.
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private AsyncPool<Resource, Value> NewPool(int min, int max, PoolShrinkConfig? shrink = null, Task? close = null, IPoolShrinkStrategy? strategy = null) => new(
        () => { Interlocked.Increment(ref created); return Task.FromResult(new Resource(new Value(close))); },
        NullLoggerFactory.Instance, new PoolConfig { MinSize = min, MaxSize = max, Shrink = shrink, DefaultWaitTimeout = WaitTimeout }, time, strategy);

    private static async Task<List<Resource>> Use(AsyncPool<Resource, Value> pool, int count)
    {
        List<Resource> items = new();
        for (var i = 0; i < count; i++) items.Add(await pool.BorrowAsync(pool));
        return items;
    }

    private static async Task Return(IEnumerable<Resource> items)
    {
        foreach (var item in items) await item.DisposeAsync();
    }

    // Enough for what the pool does in the background, even in a busy machine.
    private static readonly TimeSpan Background = TimeSpan.FromMilliseconds(400);

    private async Task PassPeriod()
    {
        time.Advance(Period);
        // The pool is reduced in the background.
        await Task.Delay(Background);
    }

    [Fact]
    public async Task IndividualsAreKeptWhileTheLoadVaries()
    {
        await using var pool = NewPool(1, 5);
        for (var i = 0; i < 20; i++)
        {
            await Return(await Use(pool, i % 5 + 1));
            time.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(5, created);
    }

    [Fact]
    public async Task ReturnsToTheMinimumOnceTheLoadSettlesBelowIt()
    {
        await using var pool = NewPool(5, 20);
        await Return(await Use(pool, 20));
        // This period includes the peak.
        await PassPeriod();
        Assert.Equal(20, pool.Count);

        // 80% of the minimum isn't low.
        var items = await Use(pool, 4);
        await PassPeriod();
        await Return(items);
        await PassPeriod();
        Assert.Equal(20, pool.Count);

        // A single moment above the threshold is enough to wait for another period.
        items = await Use(pool, 3);
        time.Advance(Period / 2);
        await Return(await Use(pool, 1));
        time.Advance(Period / 2);
        await Task.Delay(Background);
        Assert.Equal(20, pool.Count);

        await PassPeriod();
        Assert.Equal(5, pool.Count);
        await PassPeriod();
        Assert.Equal(5, pool.Count);
        await Return(items);

        // And again, after another peak.
        await Return(await Use(pool, 8));
        Assert.Equal(8, pool.Count);
        await PassPeriod();
        await PassPeriod();
        Assert.Equal(5, pool.Count);
    }

    [Theory]
    [InlineData("LowLoad", 10)]
    [InlineData("Unused", 6)]
    [InlineData("Combined", 6)]
    public async Task TheStrategyIsConfigurable(string strategy, int expected)
    {
        await using var pool = NewPool(2, 10, new() { Strategy = strategy, UnusedPeriods = 2 });
        await Return(await Use(pool, 10));
        await PassPeriod();
        var items = await Use(pool, 6);
        await PassPeriod();
        await PassPeriod();
        Assert.Equal(expected, pool.Count);
        await Return(items);
        await PassPeriod();
        await PassPeriod();
        Assert.Equal(2, pool.Count);
    }

    [Fact]
    public void CombinedReactsAtOnceToALowLoadAndLaterToUnusedIndividuals()
    {
        var strategy = new PoolShrinkConfig { Strategy = "Combined", UnusedPeriods = 3 }.NewStrategy();
        int excess(int size, int peak) => strategy.GetExcess(new(5, 20, size, peak));

        Assert.Equal(0, excess(20, 20));
        Assert.Equal(0, excess(20, 6));
        Assert.Equal(0, excess(20, 6));
        // The peak of 20 is now older than 3 periods.
        Assert.Equal(12, excess(20, 8));
        // A new peak starts again.
        Assert.Equal(0, excess(15, 15));
        Assert.Equal(0, excess(15, 4));
        // Less than 80% of the minimum.
        Assert.Equal(10, excess(15, 3));
        Assert.Throws<IncorrectInitializationException>(() => new PoolShrinkConfig { UnusedPeriods = 0 }.NewStrategy());
    }

    [Fact]
    public async Task ClosesOneAtATimeAndStopsIfItHangs()
    {
        var close = new TaskCompletionSource();
        var pool = NewPool(1, 4, close: close.Task);
        var items = await Use(pool, 4);
        await Return(items);
        await PassPeriod();
        await PassPeriod();

        // The one that is closing keeps its place.
        Assert.Equal(1, items.Sum(i => i.Inner.Closing));
        Assert.Equal(4, pool.Count);
        // The others are available.
        await Return(await Use(pool, 3));
        Assert.Equal(4, created);

        time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(Background);
        Assert.Equal(1, items.Sum(i => i.Inner.Closing));
        Assert.Equal(3, pool.Count);

        close.SetResult();
        await PassPeriod();
        await PassPeriod();
        Assert.Equal(1, pool.Count);
        await pool.DisposeAsync();
    }

    [Fact]
    public async Task ClosesTheOnesThatWouldBeLentLast()
    {
        await using var pool = NewPool(2, 5, new() { Strategy = "Unused" });
        var items = await Use(pool, 5);
        foreach (var (item, rank) in items.Zip([2, 1, 3, 2, 2])) item.Rank = rank;
        await Return(items);
        await PassPeriod();
        await PassPeriod();

        // Among those with 2, the ones that were returned first.
        Assert.Equal([1, 0, 1, 1, 0], items.Select(i => i.Inner.Closing));
    }

    [Fact]
    public async Task StopsClosingIfTheLoadRisesMeanwhile()
    {
        var close = new TaskCompletionSource();
        await using var pool = NewPool(1, 10, new() { Strategy = "Unused" }, close.Task);
        var items = await Use(pool, 10);
        await Return(items);
        await PassPeriod();
        await PassPeriod();
        Assert.Equal(1, items.Sum(i => i.Inner.Closing));

        await Return(await Use(pool, 6));
        close.SetResult();
        await Task.Delay(Background);
        Assert.Equal(6, pool.Count);
        await Return(await Use(pool, 6));
        Assert.Equal(10, created);
    }

    [Fact]
    public async Task APoolWhereAllBreakRecoversWithTheNextRequests()
    {
        await using var pool = NewPool(2, 2);
        var items = await Use(pool, 2);
        items[0].IsStalled = true;
        await Return(items);
        items[1].IsStalled = true;
        await PassPeriod();
        // The one that broke while available is only found when it is needed.
        Assert.Equal((1, 0), (pool.Count, items[1].Inner.Closing));

        var others = await Use(pool, 2);
        Assert.Empty(items.Intersect(others));
        Assert.Equal((2, 4), (pool.Count, created));
        Assert.All(items, i => Assert.Equal(1, i.Inner.Closing));
        await Return(others);
    }

    [Fact]
    public async Task ALostIndividualIsClosedBeforeBeingReplaced()
    {
        var close = new TaskCompletionSource();
        await using var pool = NewPool(1, 1, close: close.Task);
        var value = await Task.Run(() => Lose(pool));
        var waiting = pool.BorrowAsync(this, 60000);
        for (var i = 0; i < 50 && value.Closing == 0; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(20);
        }
        Assert.Equal(1, value.Closing);
        Assert.False(waiting.IsCompleted);

        close.SetResult();
        Assert.NotSame(value, (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Inner);
        Assert.Equal(1, pool.Count);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<Value> Lose(AsyncPool<Resource, Value> pool) => (await pool.BorrowAsync(new object())).Inner;
    }

    [Fact]
    public async Task ReturningTwiceDoesNothing()
    {
        await using var pool = NewPool(1, 2);
        var item = await pool.BorrowAsync(this);
        await item.DisposeAsync();
        await item.DisposeAsync();

        Assert.Equal(0, item.Inner.Closing);
        Assert.Same(item, await pool.BorrowAsync(this));
        // It wasn't made available twice.
        Assert.NotSame(item, await pool.BorrowAsync(this));
    }

    [Fact]
    public async Task TheAvailableOnesAreLentByPriorityAndThenByOrderOfReturn()
    {
        await using var pool = NewPool(0, 4);
        var items = await Use(pool, 4);
        (items[0].Rank, items[1].Rank, items[2].Rank, items[3].Rank) = (2, 1, 2, 1);
        await Return([items[0], items[3], items[2], items[1]]);

        Assert.Equal([items[3], items[1], items[0], items[2]], await Use(pool, 4));

        // It may change while they are available.
        await Return(items);
        items[2].Rank = 0;
        Assert.Same(items[2], await pool.BorrowAsync(this));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIndividualThatThrowsDoesNotBlockThePool(bool isAvailable)
    {
        await using var pool = NewPool(0, 2);
        var items = await Use(pool, 2);
        items[0].IsFaulty = !isAvailable;
        await items[0].DisposeAsync();
        items[0].IsFaulty = true;

        // It was closed, and its place given to another one.
        var other = await pool.BorrowAsync(this).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotSame(items[0], other);
        Assert.Equal(1, items[0].Inner.Closing);
        await Return([items[1], other]);
        await PassPeriod();
        Assert.InRange(pool.Count, 0, 2);
    }

    [Fact]
    public async Task AnIndividualThatFailsToTellItsPriorityIsTheLastOne()
    {
        await using var pool = NewPool(0, 2);
        var items = await Use(pool, 2);
        items[0].Faulty = nameof(Individual<Value>.Priority);
        items[0].IsFaulty = true;
        items[1].Rank = 100;
        await Return(items);

        Assert.Same(items[1], await pool.BorrowAsync(this));
        Assert.Same(items[0], await pool.BorrowAsync(this));
        Assert.Equal((2, 0), (created, items[0].Inner.Closing));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIndividualThatFailsToHandleItsAvailabilityIsStillLent(bool isReturned)
    {
        await using var pool = NewPool(0, 1);
        var item = (await Use(pool, 1))[0];
        item.Faulty = nameof(Individual<Value>.OnAvailabilityChanged);
        // When it becomes available, or only when it is lent.
        item.IsFaulty = isReturned;
        await item.DisposeAsync();
        item.IsFaulty = !isReturned;

        // There is no place for another one, and no place was lost.
        for (var i = 0; i < 3; i++)
        {
            Assert.Same(item, await pool.BorrowAsync(this));
            item.IsFaulty = true;
            await item.DisposeAsync();
        }
        Assert.Equal((1, 1, 0), (created, pool.Count, item.Inner.Closing));
    }

    [Fact]
    public async Task AnIndividualKnowsWhetherItIsAvailable()
    {
        await using var pool = NewPool(0, 3);
        var items = await Use(pool, 3);
        Assert.All(items, i => Assert.Equal(0, i.Available));
        await Return(items);
        Assert.All(items, i => Assert.Equal(1, i.Available));
        // Closed when it was available, when it is about to be lent and when it is returned.
        items[2].IsStalled = true;
        await PassPeriod();
        items[0].IsStalled = true;
        Assert.Same(items[1], await pool.BorrowAsync(this));
        items[1].IsStalled = true;
        await items[1].DisposeAsync();
        // The one that was about to be lent is closed in the background.
        for (var i = 0; i < 250 && items.Any(item => item.Inner.Closing == 0); i++) await Task.Delay(20);
        Assert.All(items, i => Assert.Equal((0, 1), (i.Available, i.Inner.Closing)));
    }

    [Fact]
    public async Task TheOnesThatStallWhileAvailableAreClosedAtTheEndOfThePeriod()
    {
        await using var pool = NewPool(0, 3);
        var items = await Use(pool, 3);
        await Return(items);
        items[1].IsStalled = true;
        await PassPeriod();

        Assert.Equal([0, 1, 0], items.Select(i => i.Inner.Closing));
        Assert.Equal(2, pool.Count);
    }

    [Fact]
    public async Task AnIndividualThatStallsWhileAvailableIsNotLent()
    {
        await using var pool = NewPool(1, 1);
        var item = await pool.BorrowAsync(this);
        await item.DisposeAsync();
        item.IsStalled = true;

        Assert.NotSame(item, await pool.BorrowAsync(this, 5000));
        Assert.Equal(1, item.Inner.Closing);
        Assert.Equal(1, pool.Count);
    }

    [Theory]
    [InlineData(null, null, 0, 5)]
    [InlineData("2", null, 2, 5)]
    [InlineData("8", null, 8, 8)]
    [InlineData(null, "3", 0, 3)]
    public void MissingSizesHaveDefaults(string? min, string? max, int expectedMin, int expectedMax)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Pool:MinSize"] = min, ["Pool:MaxSize"] = max, ["Pool:DefaultWaitTimeout"] = "00:00:05"
        }).Build().GetSection("Pool").Get<PoolConfig>();
        using var pool = new AsyncPool<Resource, Value>(() => Task.FromResult(new Resource(new Value())), NullLoggerFactory.Instance, config);
        Assert.Equal((expectedMin, expectedMax), (pool.MinSize, pool.MaxSize));
        Assert.Equal(TimeSpan.FromSeconds(5), pool.DefaultTimeout);
    }

    [Fact]
    public async Task AStalledIndividualOnlyGivesItsPlaceAfterClosing()
    {
        var close = new TaskCompletionSource();
        await using var pool = NewPool(1, 1, close: close.Task);
        var stalled = await pool.BorrowAsync(this);
        stalled.IsStalled = true;
        var returning = stalled.DisposeAsync().AsTask();
        var waiting = pool.BorrowAsync(this, 60000);
        await Task.Delay(Background);
        Assert.False(waiting.IsCompleted);

        close.SetResult();
        Assert.NotSame(stalled, await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        await returning;
        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public async Task ThePoolRecoversIfEveryIndividualHangsWhileClosing()
    {
        var pool = NewPool(2, 2, close: new TaskCompletionSource().Task);
        var items = await Use(pool, 2);
        items.ForEach(i => i.IsStalled = true);
        var returning = items.Select(i => i.DisposeAsync().AsTask()).ToList();
        var waiting = new[] { pool.BorrowAsync(this, 60000), pool.BorrowAsync(this, 60000) };
        await Task.Delay(Background);
        Assert.Equal(2, created);

        time.Advance(TimeSpan.FromSeconds(10));

        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(returning).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, created);
        Assert.Equal(2, pool.Count);
    }

    private sealed class Greedy : IPoolShrinkStrategy
    {
        public PoolUsage Last;
        public int GetExcess(PoolUsage usage) { Last = usage; return usage.PeakInUse > 3 ? throw new InvalidOperationException() : int.MaxValue; }
    }

    [Fact]
    public async Task AStrategyCanNotEmptyNorBreakThePool()
    {
        var strategy = new Greedy();
        await using var pool = NewPool(2, 6, strategy: strategy);
        await Return(await Use(pool, 5));
        await PassPeriod();
        Assert.Equal(new PoolUsage(2, 6, 5, 5), strategy.Last);
        Assert.Equal(5, pool.Count);

        var items = await Use(pool, 3);
        await PassPeriod();
        await PassPeriod();
        // Those in use aren't touched.
        Assert.Equal(3, pool.Count);
        await Return(items);
    }

    [Fact]
    public void ACustomStrategyIsChosenInTheConfiguration()
    {
        var services = new ServiceCollection();
        services.AddPoolShrinkStrategy("Mine", (_, config) => new LowLoadShrinkStrategy(config.Options!.GetValue<double>("X")));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Shrink:Strategy"] = "Mine", ["Shrink:Period"] = "00:00:30", ["Shrink:Options:X"] = "0.5"
        }).Build();
        var config = configuration.Get<PoolConfig>()!.Shrink!;
        using var provider = services.BuildServiceProvider();

        var strategy = config.NewStrategy(provider);

        Assert.IsType<CombinedShrinkStrategy>(new PoolShrinkConfig().NewStrategy());
        Assert.Equal(TimeSpan.FromSeconds(30), config.Period);
        Assert.Equal(6, strategy.GetExcess(new(4, 10, 10, 1)));
        Assert.Equal(0, strategy.GetExcess(new(4, 10, 10, 2)));
        Assert.Throws<IncorrectInitializationException>(() => config.NewStrategy());
        services.AddPoolShrinkStrategy("Unused", (_, _) => new LowLoadShrinkStrategy(1));
        using var repeated = services.BuildServiceProvider();
        Assert.Contains("Give yours another name", Assert.Throws<IncorrectInitializationException>(() => new PoolShrinkConfig { Strategy = "Unused" }.NewStrategy(repeated)).Message);
        Assert.IsType<CombinedShrinkStrategy>(new PoolShrinkConfig().NewStrategy(repeated));
        Assert.Contains("Combined, LowLoad or Unused", Assert.Throws<IncorrectInitializationException>(() => new PoolShrinkConfig { Strategy = "lowload" }.NewStrategy()).Message);
        Assert.Throws<IncorrectInitializationException>(() => new PoolShrinkConfig { Period = TimeSpan.Zero }.NewStrategy());
        Assert.Throws<IncorrectInitializationException>(() => new PoolShrinkConfig { LoadThreshold = 80 }.NewStrategy());
    }
}
