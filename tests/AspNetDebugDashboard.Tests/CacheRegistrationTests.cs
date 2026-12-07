using Autofac.Extensions.DependencyInjection;
using AspNetDebugDashboard.Capture.Cache;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AspNetDebugDashboard.Tests;

public class CacheRegistrationTests
{
    private static void AppCaches(IServiceCollection s)
    {
        s.AddMemoryCache();
        s.AddStackExchangeRedisCache(o => o.Configuration = "localhost:1");
        s.AddHybridCache();
    }

    private static void Dashboard(IServiceCollection s) =>
        s.AddDebugDashboard(o => o.DatabasePath = $":memory:{Guid.NewGuid()}");

    private static IServiceProvider Build(IServiceCollection s, bool autofac)
    {
        if (!autofac) return s.BuildServiceProvider();
        var f = new AutofacServiceProviderFactory();
        return f.CreateServiceProvider(f.CreateBuilder(s));
    }

    // the dashboard registers MVC, which brings IMemoryCache and a MemoryDistributedCache,
    // so it can come before or after the app's own caches
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Wraps_every_cache_whichever_order_the_app_registers_them(bool autofac, bool dashboardFirst)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        if (dashboardFirst) { Dashboard(s); AppCaches(s); }
        else { AppCaches(s); Dashboard(s); }
        s.AddDebugDashboardCache();

        using var sp = (IDisposable)Build(s, autofac);
        var p = (IServiceProvider)sp;

        p.GetRequiredService<IMemoryCache>().Should().BeOfType<DebugMemoryCache>();
        var dist = p.GetRequiredService<IDistributedCache>();
        dist.Should().BeAssignableTo<DebugDistributedCache>();
        DebugDistributedCache.ProviderName(((DebugDistributedCache)dist).Inner).Should().Be("redis");
#if NET9_0_OR_GREATER
        p.GetRequiredService<HybridCache>().Should().BeOfType<DebugHybridCache>();
#endif
    }

    [Fact]
    public void Calling_it_twice_wraps_once()
    {
        var s = new ServiceCollection();
        AppCaches(s);
        s.AddDebugDashboardCache();
        var count = s.Count;
        s.AddDebugDashboardCache();

        s.Count.Should().Be(count);
        using var sp = s.BuildServiceProvider();
        var mem = sp.GetRequiredService<IMemoryCache>().Should().BeOfType<DebugMemoryCache>().Subject;
        mem.Inner.Should().BeOfType<MemoryCache>();
    }

    [Fact]
    public void Calling_it_before_the_registrations_wraps_nothing()
    {
        var s = new ServiceCollection();
        s.AddDebugDashboardCache();
        AppCaches(s);

        using var sp = s.BuildServiceProvider();
        sp.GetRequiredService<IMemoryCache>().Should().BeOfType<MemoryCache>();
        sp.GetRequiredService<IDistributedCache>().Should().NotBeAssignableTo<DebugDistributedCache>();
    }

    [Fact]
    public void Keyed_services_are_left_alone()
    {
        var s = new ServiceCollection();
        s.AddKeyedSingleton<IMemoryCache>("k", (_, _) => new MemoryCache(new MemoryCacheOptions()));
        s.AddMemoryCache();
        s.AddDebugDashboardCache();

        using var sp = s.BuildServiceProvider();
        sp.GetRequiredService<IMemoryCache>().Should().BeOfType<DebugMemoryCache>();
        sp.GetRequiredKeyedService<IMemoryCache>("k").Should().BeOfType<MemoryCache>();
    }

    [Fact]
    public void Lifetimes_are_kept()
    {
        var s = new ServiceCollection();
        s.AddScoped<IDistributedCache>(_ => new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        s.AddTransient<IMemoryCache>(_ => new MemoryCache(new MemoryCacheOptions()));
        s.AddDebugDashboardCache();

        s.Last(d => d.ServiceType == typeof(IDistributedCache)).Lifetime.Should().Be(ServiceLifetime.Scoped);
        s.Last(d => d.ServiceType == typeof(IMemoryCache)).Lifetime.Should().Be(ServiceLifetime.Transient);

        using var sp = s.BuildServiceProvider();
        using var a = sp.CreateScope();
        using var b = sp.CreateScope();
        var d1 = a.ServiceProvider.GetRequiredService<IDistributedCache>();
        d1.Should().BeSameAs(a.ServiceProvider.GetRequiredService<IDistributedCache>());
        d1.Should().NotBeSameAs(b.ServiceProvider.GetRequiredService<IDistributedCache>());
        sp.GetRequiredService<IMemoryCache>().Should().NotBeSameAs(sp.GetRequiredService<IMemoryCache>());
    }

    private sealed class Tracked : IMemoryCache
    {
        public bool Disposed;
        public bool TryGetValue(object key, out object? value) { value = null; return false; }
        public ICacheEntry CreateEntry(object key) => throw new NotSupportedException();
        public void Remove(object key) { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void The_container_disposes_what_it_built_but_not_an_instance_the_app_supplied()
    {
        var mine = new Tracked();
        var s1 = new ServiceCollection();
        s1.AddSingleton<IMemoryCache>(mine);
        s1.AddDebugDashboardCache();
        var sp1 = s1.BuildServiceProvider();
        sp1.GetRequiredService<IMemoryCache>().Should().BeOfType<DebugMemoryCache>();
        sp1.Dispose();
        mine.Disposed.Should().BeFalse();

        Tracked? built = null;
        var s2 = new ServiceCollection();
        s2.AddSingleton<IMemoryCache>(_ => built = new Tracked());
        s2.AddDebugDashboardCache();
        var sp2 = s2.BuildServiceProvider();
        sp2.GetRequiredService<IMemoryCache>();
        sp2.Dispose();
        built!.Disposed.Should().BeTrue();

        var s3 = new ServiceCollection();
        s3.AddOptions();
        s3.AddLogging();
        s3.AddSingleton<IMemoryCache, MemoryCache>();
        s3.AddDebugDashboardCache();
        var sp3 = s3.BuildServiceProvider();
        var typed = (MemoryCache)((DebugMemoryCache)sp3.GetRequiredService<IMemoryCache>()).Inner;
        sp3.Dispose();
        typed.Invoking(c => c.Set("k", 1)).Should().Throw<ObjectDisposedException>();
    }

    // The stock HybridCache gets the raw one through RawProvider, so the app's own calls can be
    // wrapped. A custom HybridCache would see the wrapper and switch its L2 on.
    [Fact]
    public void A_memory_distributed_cache_stays_unwrapped_only_next_to_a_custom_hybrid()
    {
        var stock = new ServiceCollection();
        stock.AddDistributedMemoryCache();
        stock.AddHybridCache();
        stock.AddDebugDashboardCache();
        using (var sp = stock.BuildServiceProvider())
            sp.GetRequiredService<IDistributedCache>().Should().BeAssignableTo<DebugDistributedCache>();

        var custom = new ServiceCollection();
        custom.AddDistributedMemoryCache();
        custom.AddHybridCache();
        custom.AddSingleton<HybridCache>(sp => ActivatorUtilities.CreateInstance<FakeHybrid>(sp));
        custom.AddDebugDashboardCache();
        using (var sp = custom.BuildServiceProvider())
            sp.GetRequiredService<IDistributedCache>().Should().BeOfType<MemoryDistributedCache>();
    }

    private sealed class FakeHybrid : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory,
            HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) => factory(state, cancellationToken);
        public override ValueTask SetAsync<T>(string key, T value, HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) => default;
        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) => default;
        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) => default;
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    public void With_the_dashboard_off_the_app_gets_its_own_caches_back(string envName, bool captureCache)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns(envName);
        s.AddSingleton(env.Object);
        s.Configure<DebugConfiguration>(c => c.CaptureCache = captureCache);
        AppCaches(s);
        s.AddDebugDashboardCache();

        using var sp = s.BuildServiceProvider();
        sp.GetRequiredService<IMemoryCache>().Should().BeOfType<MemoryCache>();
        sp.GetRequiredService<IDistributedCache>().Should().NotBeAssignableTo<DebugDistributedCache>();
#if NET9_0_OR_GREATER
        sp.GetRequiredService<HybridCache>().Should().NotBeOfType<DebugHybridCache>();
#endif
    }

    // MVC always registers a MemoryDistributedCache. HybridCache only keeps its L2 off while it
    // sees exactly that type, so wrapping the pair would turn L2 on and change app behavior.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hybrid_keeps_its_L2_off_in_an_mvc_app_without_redis(bool autofac)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddControllersWithViews();
        s.AddHybridCache();
        s.AddSingleton<AspNetDebugDashboard.Core.Services.DebugContext>();
        s.AddDebugDashboardCache();

        using var events = new HybridL2Events();
        var sp = Build(s, autofac);
        var hybrid = sp.GetRequiredService<HybridCache>();
        for (var i = 0; i < 3; i++)
            await hybrid.GetOrCreateAsync("k", _ => ValueTask.FromResult(i));
        await hybrid.RemoveAsync("k");

        events.L2.Should().Be(0);
        ((IDisposable)sp).Dispose();
    }

    private sealed class FakeL2 : IDistributedCache
    {
        private readonly Dictionary<string, byte[]> _d = new();
        public byte[]? Get(string key) => _d.GetValueOrDefault(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _d[key] = value;
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) { Set(key, value, options); return Task.CompletedTask; }
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => _d.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) { Remove(key); return Task.CompletedTask; }
    }

    [Fact]
    public async Task Hybrid_uses_a_real_L2_when_the_app_has_one()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddControllersWithViews();
        s.AddSingleton<IDistributedCache, FakeL2>();
        s.AddHybridCache();
        s.AddSingleton<AspNetDebugDashboard.Core.Services.DebugContext>();
        s.AddDebugDashboardCache();

        using var events = new HybridL2Events();
        using var sp = s.BuildServiceProvider();
        await sp.GetRequiredService<HybridCache>().GetOrCreateAsync("k", _ => ValueTask.FromResult(1));

        events.L2.Should().BeGreaterThan(0);
    }

    private sealed class Logs : ILogger<CacheCaptureCheck>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }

    private static List<string> RunCheck(IServiceCollection s, bool captureCache = true)
    {
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Development");
        var logs = new Logs();
        var cfg = Options.Create(new DebugConfiguration { CaptureCache = captureCache });
        new CacheCaptureCheck(new CacheCaptureState(s), cfg, env.Object, logs).StartAsync(default).GetAwaiter().GetResult();
        return logs.Lines;
    }

    [Fact]
    public void Startup_check_warns_once_when_it_was_called_too_early()
    {
        var s = new ServiceCollection();
        s.AddDebugDashboardCache();
        AppCaches(s);

        var lines = RunCheck(s);
        lines.Should().ContainSingle();
        lines[0].Should().StartWith("Warning").And.Contain("IMemoryCache").And.Contain("IDistributedCache").And.Contain("after");
    }

    [Fact]
    public void Startup_check_is_quiet_when_the_order_is_right_or_capture_is_off()
    {
        var ok = new ServiceCollection();
        AppCaches(ok);
        ok.AddDebugDashboardCache();
        RunCheck(ok).Should().BeEmpty();

        var early = new ServiceCollection();
        early.AddDebugDashboardCache();
        AppCaches(early);
        RunCheck(early, captureCache: false).Should().BeEmpty();
    }

    [Fact]
    public void Startup_check_does_not_flag_the_memory_L2_hybrid_relies_on()
    {
        var s = new ServiceCollection();
        s.AddControllersWithViews();
        s.AddHybridCache();
        s.AddDebugDashboardCache();
        RunCheck(s).Should().BeEmpty();
    }

    private sealed class CustomHybrid : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory, HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) => factory(state, cancellationToken);
        public override ValueTask SetAsync<T>(string key, T value, HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) => default;
        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) => default;
        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) => default;
    }

#if NET9_0_OR_GREATER
    [Fact]
    public void A_custom_hybrid_registered_by_factory_is_wrapped_as_is()
    {
        var s = new ServiceCollection();
        s.AddSingleton<HybridCache>(_ => new CustomHybrid());
        s.AddDebugDashboardCache();
        using var sp = s.BuildServiceProvider();
        sp.GetRequiredService<HybridCache>().Should().BeOfType<DebugHybridCache>().Which.Inner.Should().BeOfType<CustomHybrid>();
    }
#endif
}
