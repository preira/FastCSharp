using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace FastCSharp.Pool.Tests;

public class PoolStats_UnitTest
{
    private static readonly string[] Windows = ["seconds", "minutes", "hours", "days", "months", "years"];

    private static AsyncPool<Item, Int> NewPool(PoolConfig config, TimeProvider? time = null, ILoggerFactory? logs = null) => 
        new(() => Task.FromResult(new Item(new Int())), logs ?? NullLoggerFactory.Instance, config, time);

    private static async Task Use(AsyncPool<Item, Int> pool, object owner) => await (await pool.BorrowAsync(owner)).DisposeAsync();

    private static long Sum(JsonElement periods, string count) => periods.EnumerateArray().Sum(p => p.GetProperty(count).GetInt64());

    [Fact]
    public async Task EachWindowKeepsItsLastPeriods()
    {
        FakeTimeProvider time = new(new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var pool = NewPool(new() { MinSize = 1, MaxSize = 1 }, time);

        // One request per hour, during almost 3 years.
        const int Hours = 1000 * 24;
        for (var i = 0; i < Hours; i++)
        {
            await Use(pool, this);
            time.Advance(TimeSpan.FromHours(1));
        }
        // One request per second, during 2 hours.
        for (var i = 0; i < 7200; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Use(pool, this);
        }

        var report = pool.FullStatsReport!.RootElement;
        Assert.Equal([60, 60, 24, 31, 12, 3], Windows.Select(w => report.GetProperty(w).GetArrayLength()));
        Assert.Equal(60, Sum(report.GetProperty("seconds"), "requests"));
        // The current minute has just started.
        Assert.Equal(59 * 60 + 1, Sum(report.GetProperty("minutes"), "requests"));
        Assert.Equal(Hours + 7200, Sum(report.GetProperty("years"), "requests"));
        Assert.Equal(Hours + 7200, report.GetProperty("total").GetProperty("requests").GetInt64());
        Assert.Equal(1, report.GetProperty("total").GetProperty("misses").GetInt64());
        Assert.Equal(1, Sum(report.GetProperty("years"), "misses"));
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), report.GetProperty("years")[0].GetProperty("start").GetDateTime());
    }

    [Fact]
    public async Task OldPeriodsExpireWithoutNewRequests()
    {
        FakeTimeProvider time = new(new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var pool = NewPool(new() { MinSize = 1, MaxSize = 1 }, time);
        await Use(pool, this);

        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal([1, 1, 1, 1, 1, 1], Windows.Select(w => pool.FullStatsReport!.RootElement.GetProperty(w).GetArrayLength()));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([0, 1, 1, 1, 1, 1], Windows.Select(w => pool.FullStatsReport!.RootElement.GetProperty(w).GetArrayLength()));
        time.Advance(TimeSpan.FromDays(31));
        Assert.Equal([0, 0, 0, 0, 1, 1], Windows.Select(w => pool.FullStatsReport!.RootElement.GetProperty(w).GetArrayLength()));

        await Use(pool, this);
        Assert.Equal([1, 1, 1, 1, 2, 1], Windows.Select(w => pool.FullStatsReport!.RootElement.GetProperty(w).GetArrayLength()));
    }

    [Fact]
    public async Task ARequestThatWaitsCountsOnce()
    {
        await using var pool = NewPool(new() { MinSize = 1, MaxSize = 1 });
        await using var item = await pool.BorrowAsync(this);

        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 50));

        Assert.Equal(2, pool.Stats!.RequestCount);
        Assert.Equal(0, pool.Stats.HitRatio);
        // The first one created its individual instead of waiting.
        Assert.Equal(0.5, pool.Stats.WaitRatio);
        Assert.Equal(0.5, pool.Stats.TimeoutRatio);
    }

    [Fact]
    public async Task FlushesToTheLogOnScheduleAndWhenDisposed()
    {
        LogCollector logs = new();
        FakeTimeProvider time = new(new(2024, 1, 1, 20, 30, 0, TimeSpan.Zero));
        // 02:00 in the server is 00:00 UTC.
        time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("server", TimeSpan.FromHours(2), "server", "server"));
        var pool = NewPool(new() { Name = "orders", MinSize = 1, MaxSize = 1 }, time, logs);

        await Use(pool, this);
        time.Advance(TimeSpan.FromHours(1));
        await Use(pool, this);
        await Use(pool, this);
        time.Advance(new TimeSpan(2, 29, 59));
        Assert.Empty(logs.Stats);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(logs.Stats);
        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(2, logs.Stats.Count);
        time.Advance(TimeSpan.FromHours(10));
        await Use(pool, this);
        await pool.DisposeAsync();
        await pool.DisposeAsync();
        time.Advance(TimeSpan.FromDays(3));

        var flushes = logs.Stats.Select(s => JsonDocument.Parse(s).RootElement).ToList();
        Assert.Equal([3, 0, 1], flushes.Select(f => f.GetProperty("total").GetProperty("requests").GetInt64()));
        Assert.Equal([1, 2], flushes[0].GetProperty("hours").EnumerateArray().Select(h => h.GetProperty("requests").GetInt64()));
        Assert.All(flushes, f => Assert.Equal("orders", f.GetProperty("pool").GetString()));
        // Each one starts where the previous ended.
        Assert.Equal(flushes[0].GetProperty("end").GetDateTime(), flushes[1].GetProperty("total").GetProperty("start").GetDateTime());
        Assert.Equal(flushes[1].GetProperty("end").GetDateTime(), flushes[2].GetProperty("total").GetProperty("start").GetDateTime());
    }

    [Theory]
    [InlineData("0 */6 * * *", true, true, 4)]
    [InlineData("*/30 * * * *", true, true, 48)]
    [InlineData("0 0 30 2 *", true, true, 0)]
    [InlineData("0 2 * * *", false, true, 0)]
    [InlineData("0 2 * * *", true, false, 0)]
    public void TheScheduleIsConfigurable(string schedule, bool isEnabled, bool gatherStats, int flushesPerDay)
    {
        LogCollector logs = new();
        FakeTimeProvider time = new();
        var pool = NewPool(new() { MaxSize = 1, GatherStats = gatherStats, StatsLog = new() { Enabled = isEnabled, Schedule = schedule } }, time, logs);

        for (var i = 0; i < 24 * 60; i++) time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(flushesPerDay, logs.Stats.Count);
        GC.KeepAlive(pool);
    }

    [Theory]
    [InlineData("0 25 * * *")]
    [InlineData("every day")]
    [InlineData("")]
    public void AnInvalidScheduleThrows(string schedule)
    {
        var error = Assert.Throws<IncorrectInitializationException>(() => NewPool(new() { Name = "orders", MaxSize = 1, StatsLog = new() { Schedule = schedule } }));
        Assert.Contains("orders", error.Message);
        Assert.Contains($"'{schedule}'", error.Message);
    }

    [Fact]
    public async Task WhatHappensWhileTheLevelOfTheLogIsDisabledGoesInTheNextLine()
    {
        LogCollector logs = new() { IsOn = false };
        FakeTimeProvider time = new();
        await using var pool = NewPool(new(), time, logs);
        for (var i = 0; i < 10; i++) await Use(pool, this);
        time.Advance(TimeSpan.FromDays(1));
        Assert.Empty(logs.Stats);

        logs.IsOn = true;
        for (var i = 0; i < 3; i++) await Use(pool, this);
        time.Advance(TimeSpan.FromDays(1));
        var line = JsonDocument.Parse(Assert.Single(logs.Stats)).RootElement;
        Assert.Equal(13, line.GetProperty("total").GetProperty("requests").GetInt64());
    }

    [Fact]
    public async Task EachLostIndividualIsCounted()
    {
        await using var pool = NewPool(new() { MaxSize = 3 });
        for (var i = 0; i < 3; i++) await (await pool.BorrowAsync(this)).DisposeValueAsync();
        await pool.PurgeInUse();
        Assert.Equal(1, pool.Stats!.PurgeRatio);
        Assert.Equal(0, pool.Count);
    }

    [Fact]
    public async Task ACreationThatFailsIsNotCountedInTheSize()
    {
        FakeTimeProvider time = new();
        var creations = new Queue<Task<Item>>();
        var failing = new TaskCompletionSource<Item>();
        creations.Enqueue(failing.Task);
        creations.Enqueue(Task.FromResult(new Item(new Int())));
        await using var pool = new AsyncPool<Item, Int>(() => { lock (creations) return creations.TryDequeue(out var creation) ? creation : throw new IOException(); }, NullLoggerFactory.Instance, null, time);
        // The first request gets the one that is created, whoever started it. The other may still try a third one, which also fails.
        var requests = new[] { pool.BorrowAsync(this, 5000), pool.BorrowAsync(this, 5000) };
        await await Task.WhenAny(requests);
        var report = await pool.ReportHealthStatusAsync();
        Assert.Contains("There are 2 individuals of a maximum of 5: 1 in use, 0 available, 1 being created and 0 being closed.", report.Description);

        failing.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => Task.WhenAll(requests));
        time.Advance(TimeSpan.FromMinutes(1));
        await (await requests.Single(r => r.IsCompletedSuccessfully)).DisposeAsync();
        var minute = pool.FullStatsReport!.RootElement.GetProperty("minutes").EnumerateArray().Last();
        Assert.Equal((1, 1), (minute.GetProperty("minSize").GetInt32(), minute.GetProperty("maxSize").GetInt32()));
    }

    [Fact]
    public async Task AStalledIndividualIsReplacedAfterThePoolWasFull()
    {
        await using var pool = NewPool(new() { MinSize = 1, MaxSize = 1 });
        var stalled = await pool.BorrowAsync(this);
        await Assert.ThrowsAsync<TimeoutException>(() => pool.BorrowAsync(this, 50));
        stalled.SetStalled();
        await stalled.DisposeAsync();

        await using var item = await pool.BorrowAsync(this, 5000);
        Assert.NotSame(stalled, item);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostIndividualsAreReplaced(bool gatherStats)
    {
        await using var pool = NewPool(new() { MinSize = 1, MaxSize = 1, GatherStats = gatherStats });
        // In another thread, since this method would keep a reference until it ends.
        await Task.Run(() => Lose(pool));
        await Task.Delay(50);
        GC.Collect();
        GC.WaitForPendingFinalizers();

        await using var item = await pool.BorrowAsync(this, 5000);
        Assert.NotNull(item);
        Assert.Equal(1, pool.Count);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task Lose(AsyncPool<Item, Int> pool) => _ = await pool.BorrowAsync(new object());
    }

    private sealed class LogCollector : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<string> Stats { get; } = new();
        public ILogger CreateLogger(string categoryName) => categoryName == "FastCSharp.Pool.Stats" ? this : NullLogger.Instance;
        public void AddProvider(ILoggerProvider provider) { /* not used */ }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => IsOn;
        public bool IsOn { get; set; } = true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => 
            Stats.Enqueue(formatter(state, exception));
        public void Dispose() { /* nothing to dispose */ }
    }
}
