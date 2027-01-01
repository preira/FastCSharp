using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace FastCSharp.Pool.Tests;

public class Pool_UnitTest
{
    static ILoggerFactory TestLoggerFactory => LoggerFactory.Create(builder =>
        {
            builder
                .AddFilter("Microsoft", LogLevel.Warning)
                .AddFilter("System", LogLevel.Warning)
                .AddFilter("NonHostConsoleApp.Program", LogLevel.Debug)
                .SetMinimumLevel(LogLevel.Trace)
                .AddConsole();
        });

    [Fact]
    public async Task CreateNewPool()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () =>
            {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 1,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }
            );

        var item = await pool.BorrowAsync(this);
        Assert.Equal(0, item.Value(this));
        var report = pool.ReportHealthStatusAsync();
        Assert.NotNull(report);
        Assert.NotNull(report.ToString());
    }

    [Fact]
    public async Task CreateNewPoolWithDefferedInit()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () =>
            {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 5,
                MaxSize = 10,
                Initialize = true,
                GatherStats = false,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }
            );
        await Task.Delay(200); // Simulate some delay before borrowing
        Assert.Equal(5, pool.Count);
        var item = await pool.BorrowAsync(this);
        Assert.InRange(item.Value(this), 0, 5);

        item.DisposeValue();
        await pool.PurgeInUse(); // Purge in-use items to reset the pool
        Assert.Equal(4, pool.Count);
        
        pool.Dispose(); // Dispose the pool
        Assert.Throws<AggregateException>(() => pool.BorrowAsync(this).Wait());
    }

    [Fact]
    public async Task CallPoolFromOneOwnerAndUseByDifferentOwnerFails()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 1,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }

            );

        var item = await new Owner().BorrowAsync(pool);
        Assert.Throws<InvalidOperationException>(() => new Owner().Use(item));
    }

    [Fact]
    public async Task CallPoolAndDeclareStalledItem()
    {

        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 1,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }

            );

        var item = await new Owner().BorrowAsync(pool);
        item.SetStalled();

        await item.DisposeAsync();

        var owner = new Owner();
        item = await owner.BorrowAsync(pool);
        Assert.Equal(count-1, item.Value(owner));
    }

    [Fact]
    public async Task DisposeItemAndTryToUse()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 1,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }

            );

        var owner = new Owner();
        var item = await owner.BorrowAsync(pool);
        item.DisposeValue();
        Assert.Throws<ObjectDisposedException>(() => owner.Use(item));
    }

    [Fact]
    public async Task ReturnsItemAndTryToUseAndRetrieveSameFromPool()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 7,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }
            );

        var owner = new Owner();
        // not using using here, so we can explicitly dispose it
        var item = await owner.BorrowAsync(pool);
        int value = item.Value(owner); // it is locked to this owner
        await item.DisposeAsync(); // returns to pool

        await using var item2 = await owner.BorrowAsync(pool);

        Assert.Equal(value, item2.Value(owner));
    }

    [Fact]
    public async Task DisposeItemAndTryToUseAndRetrieveSameFromPool()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 7,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }
            );

        var owner = new Owner();
        // not using using here, so we can explicitly dispose it
        var item = await owner.BorrowAsync(pool);
        int value = item.Value(owner); // it is locked to this owner
        item.DisposeValue(); // Disposes the value without returning to pool
        await using var item2 = await owner.BorrowAsync(pool);
        Assert.NotEqual(value, item2.Value(owner));
    }

    [Fact]
    public async Task CallPoolMultipleTimes()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            }, 
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 7,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }
            );

        for(int i = 0; i < 100; i++)
        {
            await using var item = await pool.BorrowAsync(this, 10000);
            Assert.InRange(item.Value(this), 0, 10);
        }
        Assert.InRange(pool.Count, 1, 10);
    }

    [Fact]
    public void CallPoolMultipleTimesMultipleThreadsAndOwners()
    {
        int count = 0;
        ConcurrentStack<Exception> exceptions = new();
        var pool = new AsyncPool<Item, Int>(
            async () =>
            {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = Interlocked.Increment(ref count)
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 7,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }

            );
        Thread[] threads = new Thread[10];
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i] = new Thread(() =>
            {
                try
                {
                    var owner = new Owner();
                    for (int j = 0; j < 1000; j++)
                    {
                        owner.BorrowAndUseAsync(pool).Wait();
                        Thread.SpinWait(1000 * Random.Shared.Next(1, 10));
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Push(ex);
                }
            });
        }
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
            Assert.Equal(ThreadState.Stopped, thread.ThreadState);
        }
        // var stats = JsonSerializer.Serialize(pool.FullStatsReport);
        Assert.InRange(pool.Count, 1, 10);
        Assert.Empty(exceptions);

        Assert.NotNull(pool.Stats);
        Assert.NotNull(pool.Stats.ToJson());
        Assert.NotNull(pool.FullStatsReport);
    }

    [Fact]
    public void CallPoolWithMoreThreadsThanIndividuals()
    {
        int count = 0;
        int minPoolSize = 7;
        int MaxPoolSize = 10;
        int threadCount = 12;
        ConcurrentStack<Exception> exceptions = new();
        var pool = new AsyncPool<Item, Int>(
            async () =>
            {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = Interlocked.Increment(ref count)
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = minPoolSize,
                MaxSize = MaxPoolSize,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }
            );
        DateTime start = DateTime.UtcNow;
        Thread[] threads = new Thread[threadCount];
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i] = new Thread(() =>
            {
                try
                {
                    var owner = new Owner();
                    for (int j = 0; j < 100; j++)
                    {
                        owner.BorrowAndUseWithRandomSpinWaitAsync(pool).Wait();
                        Thread.SpinWait(100 * Random.Shared.Next(1, 10));
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Push(ex);
                }
            });
        }
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }

        Assert.NotNull(pool.Stats);
        IPoolStats stats = pool.Stats;

        // Assert.Fail(JsonSerializer.Serialize(stats.ToJson()));
        Assert.InRange(stats.HitRatio, 0, 1);
        Assert.InRange(stats.ReturnRatio, 0, 1);
        Assert.Equal(0, stats.ErrorRatio);
        Assert.InRange(stats.PurgeRatio, 0, 1);
        Assert.InRange(stats.WaitRatio, 0, 1);
        Assert.Equal(0, stats.TimeoutRatio);
        Assert.InRange(stats.DisposedRatio, 0, 1);
        Assert.Equal(0, stats.MinSize);
        Assert.InRange(stats.MaxSize, 1, MaxPoolSize);
        Assert.True(stats.PeriodStart < start, $"PeriodStart: {stats.PeriodStart} (should be before {start})");

        Assert.InRange(pool.Count, 1, 10);



        Assert.Empty(exceptions);
    }

    [Fact]
    public async Task MakeUseOfPoolSize()
    {
        int count = 0;
        int largeTimeout = 10000; // 10 seconds
        var pool = new AsyncPool<Item, Int>(
            async () =>
            {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 7,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }

            );

        var items = new Queue<Item>();
        // Count = 5
        for (int i = 0; i < 5; i++)
        {
            var item = await pool.BorrowAsync(this, largeTimeout);
            items.Enqueue(item);
            Assert.InRange(item.Value(this), 0, 5);
        }
        Assert.Equal(5, pool.Count);

        // Count = Count + 5
        for (int i = 0; i < 5; i++)
        {
            var item = await pool.BorrowAsync(this, largeTimeout);
            items.Enqueue(item);
            Assert.InRange(item.Value(this), 5, 10);
        }
        Assert.Equal(10, pool.Count);

        // Count = Count(10) [available = 5; inUse = 5]
        for (int i = 0; i < 5; i++)
        {
            await items.Dequeue().DisposeAsync();
        }
        Assert.Equal(10, pool.Count);

        // Count = Count(10) [available = 9; inUse = 1]
        // Returning doesn't reduce the pool. See PoolShrink_UnitTest.
        for (int i = 0; i < 4; i++)
        {
            await items.Dequeue().DisposeAsync();
        }
        Assert.Equal(10, pool.Count);

        // Count = Count(10) [available = 2; inUse = 8]
        for (int i = 0; i < 7; i++)
        {
            var item = await pool.BorrowAsync(this, largeTimeout);
            items.Enqueue(item);
        }
        Assert.Equal(10, pool.Count);

        // Count = Count + 2(10) [available = 0; inUse = 10]
        for (int i = 0; i < 2; i++)
        {
            var item = await pool.BorrowAsync(this, largeTimeout);
            items.Enqueue(item);
        }
        Assert.Equal(10, pool.Count);
        Assert.Equal(10, items.Count);

        // Count = 10 [available = 0; inUse = 10]
        // Try to borrow more than available items
        await Assert.ThrowsAsync<TimeoutException>(async () => await pool.BorrowAsync(this, 1));

        // Count = 10 [available = 10; inUse = 0]
        foreach (var item in items)
        {
            await item.DisposeAsync();
        }
        Assert.Equal(10, pool.Count);
        Assert.Equal(10, count);
    }
    
    [Fact]
    public async Task CallPoolMultipleTimesAndOwners()
    {
        int count = 0;
        var pool = new AsyncPool<Item, Int>(
            async () => {
                await Task.Yield();
                return new Item(
                    new Int
                    {
                        Value = count++
                    }
                );
            },
            TestLoggerFactory,
            new PoolConfig
            {
                MinSize = 1,
                MaxSize = 10,
                Initialize = false,
                GatherStats = true,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000)
            }

            );

        for(int i = 0; i < 100; i++)
        {
            await new Owner().BorrowAndUseAsync(pool);
        }
        Assert.InRange(pool.Count, 1, 10);
    }

    private static AsyncPool<Item, Int> NewPool(int maxSize, Func<Task<Item>>? create = null) => new(
        () => create?.Invoke() ?? Task.FromResult(new Item(new Int())), TestLoggerFactory, new PoolConfig { MinSize = maxSize, MaxSize = maxSize });

    [Fact]
    public async Task AWaitingRequestIsWokenWhenAnIndividualIsReturned()
    {
        await using var pool = NewPool(1);
        var item = await pool.BorrowAsync(this);
        var other = new Owner();
        var waiting = pool.BorrowAsync(other, 60000);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        await item.DisposeAsync();

        Assert.Same(item, await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        // It belongs to the new owner only.
        Assert.Equal(0, item.Value(other));
        Assert.Throws<InvalidOperationException>(() => item.Value(this));
    }

    [Fact]
    public async Task AllTheWaitingRequestsAreServedWhileThePoolGrows()
    {
        await using var pool = NewPool(5, async () => { await Task.Delay(20); return new Item(new Int()); });
        // None is returned, so each request needs a new individual.
        var items = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => pool.BorrowAsync(new Owner(), 60000))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, items.Distinct().Count());
    }

    [Fact]
    public async Task WaitingRequestsAreWokenWhenThePoolIsDisposed()
    {
        var pool = NewPool(1);
        await using var item = await pool.BorrowAsync(this);
        var waiting = Enumerable.Range(0, 3).Select(_ => pool.BorrowAsync(new Owner(), 60000)).ToList();
        await Task.Delay(50);

        await pool.DisposeAsync();

        foreach (var request in waiting) await Assert.ThrowsAsync<ObjectDisposedException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ACreationSlowerThanTheTimeoutServesTheNextRequest()
    {
        var created = 0;
        var mayCreate = new TaskCompletionSource();
        await using var pool = NewPool(1, async () => { created++; await mayCreate.Task; return new Item(new Int()); });
        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 50)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, pool.Count);

        var next = pool.BorrowAsync(this, 60000);
        mayCreate.SetResult();

        Assert.NotNull(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, created);
    }

    [Fact]
    public async Task ACancelledRequestGivesUpAndDoesNotDelayTheNextOnes()
    {
        var limit = TimeSpan.FromSeconds(5);
        var created = 0;
        var mayCreate = new TaskCompletionSource();
        await using var pool = NewPool(1, async () => { created++; await mayCreate.Task; return new Item(new Int()); });
        using var cancellation = new CancellationTokenSource();
        var creating = pool.BorrowAsync(this, 60000, cancellation.Token);
        var waiting = pool.BorrowAsync(this, 60000, cancellation.Token);
        var next = pool.BorrowAsync(this, 60000);

        cancellation.Cancel();
        foreach (var request in new[] { creating, waiting })
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(limit));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        Assert.False(next.IsCompleted);
        // What it was creating goes to the next one.
        mayCreate.SetResult();
        await (await next.WaitAsync(limit)).DisposeAsync();
        Assert.Equal(1, created);

        // Even if there is one available.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.BorrowAsync(this, 60000, cancellation.Token).WaitAsync(limit));
        await (await pool.BorrowAsync(this).WaitAsync(limit)).DisposeAsync();
    }

    [Fact]
    public async Task ACreationThatFailsAfterTheTimeoutGivesItsPlaceToAnother()
    {
        var attempts = 0;
        var mayFail = new TaskCompletionSource();
        await using var pool = NewPool(1, async () =>
        {
            if (Interlocked.Increment(ref attempts) > 1) return new Item(new Int());
            await mayFail.Task;
            throw new IOException("broker down");
        });
        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 50));
        var next = pool.BorrowAsync(this, 60000);
        mayFail.SetResult();
        // The error belongs to a request that gave up.
        Assert.NotNull(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public async Task ARequestThatIsCreatingGetsTheFirstOneAvailable()
    {
        var created = 0;
        var mayCreate = new TaskCompletionSource();
        await using var pool = NewPool(2, async () =>
        {
            if (Interlocked.Increment(ref created) > 1) await mayCreate.Task;
            return new Item(new Int());
        });
        var item = await pool.BorrowAsync(this);
        var second = pool.BorrowAsync(this, 60000);
        await Task.Delay(50);
        await item.DisposeAsync();

        Assert.Same(item, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        mayCreate.SetResult();
        Assert.NotSame(item, await pool.BorrowAsync(this, 5000));
        Assert.Equal(2, created);
    }

    [Fact]
    public async Task NoMoreAreCreatedThanTheRequestsNeed()
    {
        for (var round = 0; round < 20; round++)
        {
            var created = 0;
            await using var pool = NewPool(100, async () => { Interlocked.Increment(ref created); await Task.Delay(Random.Shared.Next(1, 20)); return new Item(new Int()); });
            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => pool.BorrowAsync(new Owner(), 60000))).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(20, created);
        }
    }

    [Fact]
    public async Task EveryRequestGetsTheErrorOfItsOwnCreation()
    {
        var number = 0;
        await using var pool = NewPool(5, async () =>
        {
            var mine = Interlocked.Increment(ref number);
            await Task.Yield();
            throw new IOException(mine.ToString());
        });
        // More requests than places, so some only create after others fail. None may be left sleeping.
        var errors = await Task.WhenAll(Enumerable.Range(0, 200).Select(async _ =>
            (await Assert.ThrowsAsync<IOException>(() => pool.BorrowAsync(new Owner(), 60000))).Message)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(200, errors.Distinct().Count());
        Assert.Equal(0, pool.Count);
    }

    [Fact]
    public async Task IndividualsAreCreatedAtTheSameTime()
    {
        var started = 0;
        var allStarted = new TaskCompletionSource();
        // None is created until the 5 are being created.
        await using var pool = NewPool(5, async () =>
        {
            if (Interlocked.Increment(ref started) == 5) allStarted.SetResult();
            await allStarted.Task;
            return new Item(new Int());
        });
        var items = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => pool.BorrowAsync(new Owner(), 60000))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, items.Distinct().Count());
        // It doesn't grow beyond the maximum.
        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 1));
        Assert.Equal(5, started);
    }

    [Fact]
    public async Task ACreationErrorIsThrownToTheRequestAndGivesItsPlaceToAnother()
    {
        var attempts = 0;
        var firstMayFail = new TaskCompletionSource();
        var othersMayCreate = new TaskCompletionSource();
        await using var pool = NewPool(1, async () =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                await othersMayCreate.Task;
                return new Item(new Int());
            }
            await firstMayFail.Task;
            throw new IOException("broker down");
        });
        var first = pool.BorrowAsync(this);
        var second = pool.BorrowAsync(this, 60000);
        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        firstMayFail.SetResult();

        Assert.Equal("broker down", (await Assert.ThrowsAsync<IOException>(() => first)).Message);
        // Before that, the first request would get it instead of the error, since it is the oldest.
        othersMayCreate.SetResult();
        Assert.NotNull(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, attempts);
        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public async Task AnIndividualCreatedAfterThePoolIsDisposedIsDisposedToo()
    {
        var mayCreate = new TaskCompletionSource();
        var item = new Item(new Int());
        var pool = NewPool(1, async () => { await mayCreate.Task; return item; });
        var request = pool.BorrowAsync(this);

        await pool.DisposeAsync();
        // The request doesn't wait for the creation.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));

        mayCreate.SetResult();
        for (var i = 0; i < 100 && !item.IsDisposed; i++) await Task.Delay(50);
        Assert.True(item.IsDisposed);
    }

    [Fact]
    public async Task NoRequestIsForgottenUnderContention()
    {
        await using var pool = NewPool(3);
        ConcurrentDictionary<Item, int> inUse = new();
        var served = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(n => Task.Run(async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                var item = await pool.BorrowAsync(new Owner(), 60000);
                Assert.True(inUse.TryAdd(item, n), "Two owners have the same individual.");
                if (i % 10 == 0) await Task.Yield();
                if (i % 25 == 0) item.SetStalled();
                inUse.TryRemove(item, out _);
                await item.DisposeAsync();
                Interlocked.Increment(ref served);
            }
        }))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(50 * 200, served);
        Assert.InRange(pool.Count, 0, 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeWaitsForTheValuesToCloseOnce(bool asyncDispose)
    {
        var closed = 0;
        var pool = new AsyncPool<SlowItem, Int>(
            () => Task.FromResult(new SlowItem(async () => { await Task.Delay(100); Interlocked.Increment(ref closed); })),
            TestLoggerFactory,
            new PoolConfig { MinSize = 3, MaxSize = 3 });
        var available = await pool.BorrowAsync(this);
        var inUse = await pool.BorrowAsync(this);
        await available.DisposeAsync();

        if (asyncDispose) await pool.DisposeAsync(); else pool.Dispose();
        await pool.DisposeAsync();
        Assert.Equal(1, closed);

        await inUse.DisposeAsync();
        await inUse.DisposeAsync();
        Assert.Equal(2, closed);
    }

    private static AsyncPool<Item, Int> NewPool(int maxSize) => 
        new(() => Task.FromResult(new Item(new Int())), TestLoggerFactory, new PoolConfig { MaxSize = maxSize });

    [Fact]
    public async Task RequestsAreServedByOrderOfArrival()
    {
        await using var pool = NewPool(1);
        var item = await pool.BorrowAsync(this);
        var waiting = Enumerable.Range(0, 10).Select(_ => pool.BorrowAsync(this, 60000)).ToList();
        for (var served = 0; waiting.Count > 0; served++)
        {
            await item.DisposeAsync();
            // Whoever arrives later must not overtake the ones that are waiting, even if they didn't wake up yet.
            if (served == 5) waiting.Add(pool.BorrowAsync(this, 60000));
            item = await waiting[0].WaitAsync(TimeSpan.FromSeconds(5));
            waiting.RemoveAt(0);
            await Task.Delay(5);
            Assert.DoesNotContain(waiting, w => w.IsCompleted);
        }
    }

    [Fact]
    public async Task ARequestThatGivesUpGivesItsTurn()
    {
        await using var pool = NewPool(1);
        var item = await pool.BorrowAsync(this);
        var first = pool.BorrowAsync(this, 50);
        var second = pool.BorrowAsync(this, 60000);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => first);
        Assert.Contains("Of 1, 1 are in use, 0 being created and 0 being closed. There are 1 other requests waiting.", error.Message);
        await item.DisposeAsync();
        Assert.Same(item, await second.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task InitializationNeverExceedsTheMaximum()
    {
        var created = 0;
        await using var pool = new AsyncPool<Item, Int>(
            async () => { Interlocked.Increment(ref created); await Task.Delay(100); return new Item(new Int()); },
            TestLoggerFactory, new PoolConfig { MinSize = 5, MaxSize = 5, Initialize = true });
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => pool.BorrowAsync(this, 60000))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, created);
        Assert.Equal(5, pool.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedCreationIsLoggedOnceAndGivesItsPlace(bool initialize)
    {
        var logs = new Mock<ILogger>();
        logs.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logs.Object);
        await using var pool = new AsyncPool<Item, Int>(() => throw new IOException(), factory.Object, new PoolConfig { MinSize = 1, Initialize = initialize });
        if (!initialize) await Assert.ThrowsAsync<IOException>(() => pool.BorrowAsync(this));
        for (var i = 0; i < 100 && pool.Count > 0; i++) await Task.Delay(20);

        Assert.Equal(0, pool.Count);
        Assert.Equal(initialize ? LogLevel.Critical : LogLevel.Warning, Assert.Single(logs.Invocations, i => i.Method.Name == "Log").Arguments[0]);
    }

    [Fact]
    public async Task WhatOutlivesARequestDoesNotKeepItsContext()
    {
        var context = new AsyncLocal<string?>();
        var seen = new ConcurrentQueue<string?>();
        var strategy = new Mock<IPoolShrinkStrategy>();
        strategy.Setup(s => s.GetExcess(It.IsAny<PoolUsage>())).Returns(() => { seen.Enqueue(context.Value); return 0; });
        await using var pool = new AsyncPool<Item, Int>(
            () => { seen.Enqueue(context.Value); return Task.FromResult(new Item(new Int())); },
            TestLoggerFactory, new PoolConfig { Shrink = new() { Period = TimeSpan.FromMilliseconds(50) } }, null, strategy.Object);
        context.Value = "request";
        await (await pool.BorrowAsync(this)).DisposeAsync();
        for (var i = 0; i < 100 && seen.Count < 2; i++) await Task.Delay(20);

        Assert.InRange(seen.Count, 2, int.MaxValue);
        Assert.All(seen, Assert.Null);
    }

    [Fact]
    public async Task TheOwnerCanNotUseWhatItReturned()
    {
        await using var pool = NewPool(1);
        var item = await pool.BorrowAsync(this);
        item.Value(this);
        await item.DisposeAsync();
        Assert.Throws<InvalidOperationException>(() => item.Value(this));
        Assert.Throws<InvalidOperationException>(() => item.Value(null!));

        Assert.Same(item, await pool.BorrowAsync(this));
        item.Value(this);
    }

    [Fact]
    public async Task TheOwnerIsAnObjectAndNotAThread()
    {
        await using var pool = NewPool(1);
        var item = await pool.BorrowAsync(this);
        var threads = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            // New threads, so that they are certainly different.
            var thread = new Thread(() => { item.Value(this); lock (threads) threads.Add(Environment.CurrentManagedThreadId); });
            thread.Start();
            thread.Join();
        }
        Assert.Equal(3, threads.Count);

        // Returned by another thread as well.
        await Task.Factory.StartNew(() => item.DisposeAsync().AsTask(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        Assert.Same(item, await pool.BorrowAsync(new Owner()));
    }

    private class SlowItem(Func<Task> close) : Individual<Int>(new Int())
    {
        protected override async ValueTask CloseValueAsync() => await close();
    }

}

class Item : Individual<Int>
{
    public Item(Int value) : base(value)
    {
    }

    public int Value(object owner)
    {
        return GetValue(owner).Value;
    }

    public void SetStalled()
    {
        IsStalled = true;
    }

    public void DisposeValue()
    {
        DisposeValueAsync().AsTask().Wait();
    }
}
class Int : IDisposable
{
    public int Value { get; set; }

    public void Dispose()
    {
        // throw new NotImplementedException();
    }
}

class Owner
{
    public async Task<int> BorrowAndUseAsync(IAsyncPool<Item> pool)
    {
        await using var item = await pool.BorrowAsync(this);
        return item.Value(this);
    }
    public async Task<int> BorrowAndUseWithRandomSpinWaitAsync(IAsyncPool<Item> pool)
    {
        await using var item = await pool.BorrowAsync(this);
        Thread.SpinWait(10*Random.Shared.Next(1, 10));
        return item.Value(this);
    }
    public async Task<Item> BorrowAsync(IAsyncPool<Item> pool)
    {
        var item = await pool.BorrowAsync(this);
        return item;
    }
    public void Use(Item item)
    {
        item.Value(this);
    }   
}