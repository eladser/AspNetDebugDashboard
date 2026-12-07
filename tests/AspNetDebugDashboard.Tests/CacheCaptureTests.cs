using System.Buffers;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Extensions;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace AspNetDebugDashboard.Tests;

public class MemoryCacheCaptureTests
{
    private static IServiceProvider Sp(Action<DebugConfiguration>? cfg = null) =>
        CacheKit.Build(s => { s.AddMemoryCache(o => o.TrackStatistics = true); s.AddDebugDashboardCache(); }, config: cfg);

    [Fact]
    public void Miss_set_hit_and_remove_are_recorded_in_order()
    {
        var sp = Sp();
        var c = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        c.TryGetValue("a", out _).Should().BeFalse();
        c.Set("a", 1);
        c.TryGetValue("a", out var v).Should().BeTrue();
        v.Should().Be(1);
        c.Remove("a");

        var ops = req.Done();
        ops.Select(o => (o.Operation, o.Key, o.Hit)).Should().Equal(
            ("get", "a", (bool?)false), ("set", "a", null), ("get", "a", true), ("remove", "a", null));
        ops.Should().OnlyContain(o => o.Cache == "memory" && o.Provider == "memory" && o.Type == "cache" && o.DurationMs >= 0 && o.StartOffsetMs != null);
        ops.Select(o => o.StartOffsetMs!.Value).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task GetOrCreate_records_a_get_then_a_set_on_a_miss_and_just_a_get_on_a_hit()
    {
        var sp = Sp();
        var c = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        c.GetOrCreate("k", e => 5).Should().Be(5);
        (await c.GetOrCreateAsync("k2", e => Task.FromResult(6))).Should().Be(6);
        c.GetOrCreate("k", e => 9).Should().Be(5);

        req.Done().Select(o => (o.Operation, o.Key, o.Hit)).Should().Equal(
            ("get", "k", (bool?)false), ("set", "k", null),
            ("get", "k2", false), ("set", "k2", null),
            ("get", "k", true));
    }

    [Fact]
    public void Entry_options_callbacks_size_and_statistics_pass_through()
    {
        var sp = CacheKit.Build(s => { s.AddMemoryCache(o => { o.SizeLimit = 2; o.TrackStatistics = true; }); s.AddDebugDashboardCache(); });
        var c = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        var evicted = false;
        c.Set("a", 1, new MemoryCacheEntryOptions { Size = 1, PostEvictionCallbacks = { new PostEvictionCallbackRegistration { EvictionCallback = (_, _, _, _) => evicted = true } } });
        c.Set("b", 2, new MemoryCacheEntryOptions { Size = 5 });
        c.TryGetValue("b", out _).Should().BeFalse();
        c.Remove("a");
        SpinWait.SpinUntil(() => evicted, 2000).Should().BeTrue();
        c.GetCurrentStatistics().Should().NotBeNull();
        c.GetCurrentStatistics()!.TotalHits.Should().Be(0);
    }

    [Fact]
    public void Non_string_keys_are_not_recorded_but_still_work()
    {
        var sp = Sp();
        var c = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        c.Set(42, "x");
        c.TryGetValue(42, out var v).Should().BeTrue();
        v.Should().Be("x");
        c.Remove(42);

        req.Done().Should().BeEmpty();
    }

    [Fact]
    public async Task Calls_outside_a_request_record_nothing_and_work()
    {
        var sp = Sp();
        var c = sp.GetRequiredService<IMemoryCache>();
        AspNetDebugDashboard.Core.Services.DebugContext.Current.Value.Should().BeNull();
        c.Set("a", 1);
        c.TryGetValue("a", out _).Should().BeTrue();
        await Task.Run(() => c.Remove("a"));
        c.TryGetValue("a", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Work_started_inside_the_request_is_attributed_to_it_and_late_work_is_dropped()
    {
        var sp = Sp();
        var c = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        await Task.Run(() => c.Set("in-task", 1));
        Parallel.For(0, 4, i => c.TryGetValue("p" + i, out _));
        var ops = req.Done();
        ops.Should().HaveCount(5);
        ops.Select(o => o.Key).Should().Contain("in-task");

        c.Set("after", 1);
        sp.Ctx().GetActiveRequest(req.Id).Should().BeNull();
    }

    [Fact]
    public void The_per_request_cap_and_key_truncation_apply()
    {
        var sp = Sp(c => c.MaxCacheEntriesPerRequest = 3);
        var c = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        for (var i = 0; i < 10; i++) c.TryGetValue(new string('k', 300) + i, out _);

        var ops = req.Done();
        ops.Should().HaveCount(3);
        ops.Should().OnlyContain(o => o.Key.Length == 200);
    }

    [Fact]
    public void Capture_off_is_a_pass_through_with_the_same_results()
    {
        var on = Sp();
        var off = Sp(c => c.CaptureCache = false);
        object? a, b;
        using (var req = new CacheReq(on.Ctx()))
        {
            var c = on.GetRequiredService<IMemoryCache>();
            c.Set("k", "v");
            c.TryGetValue("k", out a);
            req.Done().Should().HaveCount(2);
        }
        using (var req = new CacheReq(off.Ctx()))
        {
            var c = off.GetRequiredService<IMemoryCache>();
            c.Set("k", "v");
            c.TryGetValue("k", out b);
            req.Done().Should().BeEmpty();
        }
        b.Should().Be(a);
    }
}

public class DistributedCacheCaptureTests
{
    private sealed class Boom : IDistributedCache
    {
        public byte[]? Get(string key) => throw new TimeoutException("redis down");
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => throw new TimeoutException("redis down");
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new TimeoutException("redis down");
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw new TimeoutException("redis down");
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => throw new TimeoutException("redis down");
        public Task RemoveAsync(string key, CancellationToken token = default) => throw new TimeoutException("redis down");
    }

    private static IServiceProvider Sp(bool autofac = false) =>
        CacheKit.Build(s => { s.AddDistributedMemoryCache(); s.AddDebugDashboardCache(); }, autofac);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_and_async_calls_are_recorded_and_null_is_a_miss(bool autofac)
    {
        var sp = Sp(autofac);
        var c = sp.GetRequiredService<IDistributedCache>();
        using var req = new CacheReq(sp.Ctx());

        c.Get("a").Should().BeNull();
        c.Set("a", [1, 2], new DistributedCacheEntryOptions());
        c.Get("a").Should().Equal(1, 2);
        c.Refresh("a");
        await c.RefreshAsync("a");
        (await c.GetAsync("b")).Should().BeNull();
        await c.SetAsync("b", [3], new DistributedCacheEntryOptions());
        (await c.GetAsync("b")).Should().Equal(3);
        c.Remove("a");
        await c.RemoveAsync("b");

        var ops = req.Done();
        ops.Select(o => (o.Operation, o.Key, o.Hit)).Should().Equal(
            ("get", "a", (bool?)false), ("set", "a", null), ("get", "a", true),
            ("get", "b", false), ("set", "b", null), ("get", "b", true),
            ("remove", "a", null), ("remove", "b", null));
        ops.Should().OnlyContain(o => o.Cache == "distributed" && o.Provider == "memory");
    }

    [Fact]
    public async Task Exceptions_are_recorded_and_rethrown()
    {
        var sp = CacheKit.Build(s => { s.AddSingleton<IDistributedCache, Boom>(); s.AddDebugDashboardCache(); });
        var c = sp.GetRequiredService<IDistributedCache>();
        using var req = new CacheReq(sp.Ctx());

        c.Invoking(x => x.Get("a")).Should().Throw<TimeoutException>();
        await c.Awaiting(x => x.GetAsync("b")).Should().ThrowAsync<TimeoutException>();
        c.Invoking(x => x.Set("c", [], new DistributedCacheEntryOptions())).Should().Throw<TimeoutException>();
        await c.Awaiting(x => x.RemoveAsync("d")).Should().ThrowAsync<TimeoutException>();

        var ops = req.Done();
        ops.Should().HaveCount(4);
        ops.Should().OnlyContain(o => o.Error!.StartsWith("TimeoutException") && o.Hit == null);
    }

    [Fact]
    public void A_wrapped_cache_without_the_buffer_interface_does_not_pretend_to_have_it()
    {
        var sp = Sp();
        var c = sp.GetRequiredService<IDistributedCache>();
#if NET9_0_OR_GREATER
        c.Should().NotBeAssignableTo<IBufferDistributedCache>();
#endif
        c.Should().NotBeNull();
    }

#if NET9_0_OR_GREATER
    private sealed class BufferL2 : IDistributedCache, IBufferDistributedCache
    {
        public readonly List<string> Calls = new();
        private readonly Dictionary<string, byte[]> _d = new();
        public byte[]? Get(string key) { Calls.Add("get"); return _d.GetValueOrDefault(key); }
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { Calls.Add("set"); _d[key] = value; }
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) { Set(key, value, options); return Task.CompletedTask; }
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => _d.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) { Remove(key); return Task.CompletedTask; }
        public bool TryGet(string key, IBufferWriter<byte> destination)
        {
            Calls.Add("tryget");
            if (!_d.TryGetValue(key, out var v)) return false;
            destination.Write(v);
            return true;
        }
        public ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default) => new(TryGet(key, destination));
        public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options) { Calls.Add("bufset"); _d[key] = value.ToArray(); }
        public ValueTask SetAsync(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options, CancellationToken token = default) { Set(key, value, options); return default; }
    }

    [Fact]
    public async Task The_buffer_interface_is_forwarded_and_recorded_when_the_inner_has_it()
    {
        var inner = new BufferL2();
        var sp = CacheKit.Build(s => { s.AddSingleton<IDistributedCache>(inner); s.AddDebugDashboardCache(); });
        var c = sp.GetRequiredService<IDistributedCache>().Should().BeAssignableTo<IBufferDistributedCache>().Subject;
        using var req = new CacheReq(sp.Ctx());

        var w = new ArrayBufferWriter<byte>();
        (await c.TryGetAsync("a", w)).Should().BeFalse();
        await c.SetAsync("a", new ReadOnlySequence<byte>(new byte[] { 7, 8 }), new DistributedCacheEntryOptions());
        c.TryGet("a", w).Should().BeTrue();
        w.WrittenSpan.ToArray().Should().Equal(7, 8);

        inner.Calls.Should().Equal("tryget", "bufset", "tryget");
        req.Done().Select(o => (o.Operation, o.Hit)).Should().Equal(("get", (bool?)false), ("set", null), ("get", true));
    }
#endif

    [RedisFact]
    public async Task Redis_reports_its_provider_and_round_trips()
    {
        var conn = Environment.GetEnvironmentVariable("REDIS_CONNECTION")!;
        var sp = CacheKit.Build(s =>
        {
            s.AddStackExchangeRedisCache(o => { o.Configuration = conn; o.InstanceName = "cachetest:" + Guid.NewGuid() + ":"; });
            s.AddDebugDashboardCache();
        });
        var c = sp.GetRequiredService<IDistributedCache>();
        using var req = new CacheReq(sp.Ctx());

        (await c.GetAsync("a")).Should().BeNull();
        await c.SetAsync("a", [1, 2, 3], new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
        (await c.GetAsync("a")).Should().Equal(1, 2, 3);
        await c.RemoveAsync("a");

        var ops = req.Done();
        ops.Select(o => (o.Operation, o.Hit)).Should().Equal(("get", (bool?)false), ("set", null), ("get", true), ("remove", null));
        ops.Should().OnlyContain(o => o.Cache == "distributed" && o.Provider == "redis");
    }

    [RedisFact]
    public async Task Hybrid_over_redis_has_its_L2_on_and_only_the_hybrid_calls_show()
    {
        var conn = Environment.GetEnvironmentVariable("REDIS_CONNECTION")!;
        var sp = CacheKit.Build(s =>
        {
            s.AddStackExchangeRedisCache(o => { o.Configuration = conn; o.InstanceName = "cachetest:" + Guid.NewGuid() + ":"; });
            s.AddHybridCache();
            s.AddDebugDashboardCache();
        });
        using var events = new HybridL2Events();
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        await h.GetOrCreateAsync("k", _ => ValueTask.FromResult("v"));
        await h.GetOrCreateAsync("k", _ => ValueTask.FromResult("v"));

        events.L2.Should().BeGreaterThan(0);
#if NET9_0_OR_GREATER
        req.Done().Select(o => (o.Cache, o.Hit)).Should().Equal(("hybrid", (bool?)false), ("hybrid", true));
#else
        // net8 has no HybridCache decorator, and its L1/L2 calls must not show up as memory or redis
        req.Done().Should().BeEmpty();
#endif
    }
}

public class HybridCaptureTests
{
    private static IServiceProvider Sp(bool autofac = false, Action<DebugConfiguration>? cfg = null) =>
        CacheKit.Build(s => { s.AddControllersWithViews(); s.AddHybridCache(); s.AddDebugDashboardCache(); }, autofac, cfg);

#if NET9_0_OR_GREATER
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Miss_then_hit_and_no_inner_L1_calls_leak_out(bool autofac)
    {
        var sp = Sp(autofac);
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        var runs = 0;
        for (var i = 0; i < 3; i++)
            (await h.GetOrCreateAsync("k", _ => { runs++; return ValueTask.FromResult(i); })).Should().Be(0);
        runs.Should().Be(1);

        var ops = req.Done();
        ops.Select(o => (o.Cache, o.Operation, o.Key, o.Hit)).Should().Equal(
            ("hybrid", "get-or-create", "k", (bool?)false), ("hybrid", "get-or-create", "k", true), ("hybrid", "get-or-create", "k", true));
    }

    [Fact]
    public async Task Twenty_callers_on_one_key_run_the_factory_once_and_report_one_miss()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        var runs = 0;
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() => h.GetOrCreateAsync("hot", async ct =>
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(100, ct);
            return 1;
        }).AsTask())).ToArray();
        await Task.WhenAll(tasks);

        runs.Should().Be(1);
        var ops = req.Done();
        ops.Should().HaveCount(20);
        ops.Count(o => o.Hit == false).Should().Be(1);
        ops.Count(o => o.Hit == true).Should().Be(19);
    }

    [Fact]
    public async Task A_throwing_factory_is_recorded_and_the_exception_reaches_the_caller()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        await h.Awaiting(x => x.GetOrCreateAsync<int>("bad", _ => throw new InvalidOperationException("nope")).AsTask())
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("nope");

        var e = req.Done().Should().ContainSingle().Subject;
        e.Operation.Should().Be("get-or-create");
        e.Error.Should().StartWith("InvalidOperationException");
        e.Hit.Should().BeNull();
    }

    [Fact]
    public async Task Cache_calls_the_app_makes_inside_a_factory_are_recorded()
    {
        var sp = CacheKit.Build(s => { s.AddControllersWithViews(); s.AddHybridCache(); s.AddDebugDashboardCache(); });
        var h = sp.GetRequiredService<HybridCache>();
        var mem = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        await h.GetOrCreateAsync("outer", async _ =>
        {
            mem.TryGetValue("inner", out _);
            await Task.Yield();
            mem.Set("inner", 1);
            return 1;
        });

        req.Done().Select(o => (o.Cache, o.Operation, o.Key)).Should().BeEquivalentTo(new[]
        {
            ("memory", "get", "inner"), ("memory", "set", "inner"), ("hybrid", "get-or-create", "outer"),
        });
    }

    // With a cancelable token HybridCache queues the factory on the thread pool without the
    // caller's ExecutionContext, which used to drop the request (and the SQL and logs inside).
    [Fact]
    public async Task A_factory_run_with_a_cancelable_token_keeps_the_request()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        var mem = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());
        using var cts = new CancellationTokenSource();

        string? seen = null;
        await h.GetOrCreateAsync("outer", async _ =>
        {
            seen = DebugContext.Current.Value?.RequestId;
            await Task.Yield();
            mem.Set("inner", 1);
            return 1;
        }, cancellationToken: cts.Token);

        seen.Should().Be(req.Id);
        req.Done().Select(o => (o.Cache, o.Operation, o.Key)).Should().BeEquivalentTo(new[]
        {
            ("memory", "set", "inner"), ("hybrid", "get-or-create", "outer"),
        });
    }

    [Fact]
    public async Task Set_remove_and_remove_by_tag_are_recorded_and_work()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        await h.SetAsync("a", 1, tags: ["t1"]);
        await h.RemoveByTagAsync("t1");
        var runs = 0;
        await h.GetOrCreateAsync("a", _ => { runs++; return ValueTask.FromResult(2); });
        runs.Should().Be(1);
        await h.RemoveAsync("a");
        await h.RemoveAsync(["x", "y"]);
        await h.GetOrCreateAsync("a", _ => { runs++; return ValueTask.FromResult(3); });
        runs.Should().Be(2);

        req.Done().Select(o => (o.Operation, o.Key)).Should().Equal(
            ("set", "a"), ("remove-tag", "t1"), ("get-or-create", "a"), ("remove", "a"),
            ("remove", "x"), ("remove", "y"), ("get-or-create", "a"));
    }

    [Fact]
    public async Task The_interpolated_key_overload_is_recorded()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        var n = 7;
        await h.GetOrCreateAsync($"item-{n}", _ => ValueTask.FromResult(1));

        req.Done().Select(o => o.Key).Should().Equal("item-7");
    }

    [Fact]
    public async Task Outside_a_request_the_hybrid_cache_works_and_records_nothing()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        (await h.GetOrCreateAsync("k", _ => ValueTask.FromResult(5))).Should().Be(5);
        (await h.GetOrCreateAsync("k", _ => ValueTask.FromResult(6))).Should().Be(5);
    }

    [Fact]
    public async Task Capture_off_gives_the_same_values_and_records_nothing()
    {
        var sp = Sp(cfg: c => c.CaptureCache = false);
        var h = sp.GetRequiredService<HybridCache>();
        using var req = new CacheReq(sp.Ctx());

        (await h.GetOrCreateAsync("k", _ => ValueTask.FromResult(5))).Should().Be(5);
        (await h.GetOrCreateAsync("k", _ => ValueTask.FromResult(6))).Should().Be(5);
        req.Done().Should().BeEmpty();
    }
#endif

    [Fact]
    public async Task On_every_target_the_hybrid_cache_still_works_after_the_call()
    {
        var sp = Sp();
        var h = sp.GetRequiredService<HybridCache>();
        (await h.GetOrCreateAsync("k", _ => ValueTask.FromResult(5))).Should().Be(5);
    }
}
