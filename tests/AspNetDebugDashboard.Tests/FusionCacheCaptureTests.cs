using AspNetDebugDashboard.Capture.Cache;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Serialization.SystemTextJson;

namespace AspNetDebugDashboard.Tests;

public class FusionCacheCaptureTests : IAsyncLifetime
{
    private FusionCacheObserver? _observer;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_observer is not null) await _observer.StopAsync(default);
    }

    private async Task<IServiceProvider> Start(Action<IServiceCollection> setup, Action<DebugConfiguration>? cfg = null)
    {
        var sp = CacheKit.Build(s => { setup(s); s.AddSingleton(x => new CacheRecorder(x)); }, config: cfg);
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Development");
        var options = sp.GetRequiredService<IOptions<DebugConfiguration>>();
        options.Value.AllowedEnvironments = new() { "*" };
        _observer = new FusionCacheObserver(sp.GetRequiredService<CacheRecorder>(), sp.Ctx(), options, env.Object);
        await _observer.StartAsync(default);
        return sp;
    }

    [Fact]
    public async Task Operations_are_recorded_with_the_cache_name_and_hit_flag()
    {
        var sp = await Start(s => { s.AddFusionCache("main"); s.AddFusionCache("second"); });
        var p = sp.GetRequiredService<IFusionCacheProvider>();
        var main = p.GetCache("main");
        var second = p.GetCache("second");
        using var req = new CacheReq(sp.Ctx());

        await main.GetOrSetAsync("a", _ => Task.FromResult(1));
        await main.GetOrSetAsync("a", _ => Task.FromResult(2));
        await main.SetAsync("b", 3);
        await main.TryGetAsync<int>("zzz");
        await main.RemoveAsync("b");
        await second.GetOrSetAsync("c", _ => Task.FromResult(4));

        var ops = req.Done();
        ops.Where(o => o.Provider == "main").Select(o => (o.Operation, o.Key, o.Hit)).Should().Equal(
            ("get-or-create", "a", (bool?)false), ("get-or-create", "a", true),
            ("set", "b", null), ("get", "zzz", false), ("remove", "b", null));
        ops.Single(o => o.Provider == "second").Key.Should().Be("c");
        ops.Should().OnlyContain(o => o.Cache == "fusion" && o.DurationMs != null && o.StartOffsetMs != null);
    }

    [Fact]
    public async Task Internal_fc_keys_are_dropped()
    {
        var sp = await Start(s => s.AddFusionCache("main"));
        var c = sp.GetRequiredService<IFusionCacheProvider>().GetCache("main");
        using var req = new CacheReq(sp.Ctx());

        await c.SetAsync("tagged", 1, tags: ["t1"]);
        await c.RemoveByTagAsync("t1");
        await c.GetOrSetAsync("after", _ => Task.FromResult(1), tags: ["t1"]);

        var ops = req.Done();
        ops.Should().NotContain(o => o.Key.StartsWith("__fc:"));
        ops.Select(o => o.Key).Should().Contain(["tagged", "after"]);
    }

    [Fact]
    public async Task Its_L2_calls_are_not_counted_a_second_time_but_calls_in_the_factory_are()
    {
        var sp = await Start(s =>
        {
            s.AddSingleton<IDistributedCache, DictL2>();
            s.AddMemoryCache();
            s.AddFusionCache("main").WithSerializer(new FusionCacheSystemTextJsonSerializer()).WithRegisteredDistributedCache();
            s.AddDebugDashboardCache();
        });
        var c = sp.GetRequiredService<IFusionCacheProvider>().GetCache("main");
        var mem = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        await c.GetOrSetAsync("k", async _ => { mem.Set("inner", 1); return "v"; });
        await c.SetAsync("k2", "v");
        await Task.Delay(200);

        var ops = req.Done();
        ops.Should().NotContain(o => o.Cache == "distributed");
        ops.Where(o => o.Cache == "memory").Select(o => o.Key).Should().Equal("inner");
        ops.Where(o => o.Cache == "fusion").Select(o => o.Key).Should().BeEquivalentTo(["k", "k2"]);
    }

    [Fact]
    public async Task Nothing_is_recorded_outside_a_request()
    {
        var sp = await Start(s => s.AddFusionCache("main"));
        var c = sp.GetRequiredService<IFusionCacheProvider>().GetCache("main");

        (await c.GetOrSetAsync("k", _ => Task.FromResult(1))).Should().Be(1);
        sp.Ctx().GetActiveRequest("none").Should().BeNull();
    }

    [Fact]
    public async Task Capture_off_leaves_the_listener_unattached()
    {
        var sp = await Start(s => s.AddFusionCache("main"), c => c.CaptureCache = false);
        var c = sp.GetRequiredService<IFusionCacheProvider>().GetCache("main");
        using var req = new CacheReq(sp.Ctx());

        await c.GetOrSetAsync("k", _ => Task.FromResult(1));
        req.Done().Should().BeEmpty();
    }

    [Fact]
    public async Task Without_fusioncache_in_the_app_the_observer_starts_and_stops_quietly()
    {
        var sp = await Start(s => s.AddMemoryCache());
        var m = sp.GetRequiredService<IMemoryCache>();
        using var req = new CacheReq(sp.Ctx());

        m.Set("k", 1);
        req.Done().Should().BeEmpty();
    }
}
