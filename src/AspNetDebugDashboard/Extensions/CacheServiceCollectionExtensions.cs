using AspNetDebugDashboard.Capture.Cache;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
#if NET9_0_OR_GREATER
using Microsoft.Extensions.Caching.Hybrid;
#endif

namespace AspNetDebugDashboard.Extensions;

public static class CacheServiceCollectionExtensions
{
    internal const string HybridCacheTypeName = "Microsoft.Extensions.Caching.Hybrid.HybridCache";

    // Call this after the app's own cache registrations. AddStackExchangeRedisCache adds its
    // registration on top of whatever is there, so a wrapper put in earlier would be shadowed,
    // and an early wrap of IMemoryCache makes HybridCache switch its L2 on.
    public static IServiceCollection AddDebugDashboardCache(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => new CacheRecorder(sp));
        services.TryAddSingleton(new CacheCaptureState(services));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, CacheCaptureCheck>());

        Wrap(services, typeof(IMemoryCache), (inner, owns, sp) =>
            new DebugMemoryCache((IMemoryCache)inner, sp.GetRequiredService<CacheRecorder>(), owns));

        if (!KeepsMemoryL2(services))
        {
            Wrap(services, typeof(IDistributedCache), (inner, owns, sp) =>
                DebugDistributedCache.Create((IDistributedCache)inner, sp.GetRequiredService<CacheRecorder>(), owns));
        }

        WrapHybrid(services);
        return services;
    }

    // HybridCache skips its L2 when the distributed cache it finds is exactly a
    // MemoryDistributedCache (the one MVC registers). The stock one is built through RawProvider
    // and still finds it, but a custom one would see the wrapper and use it as a real L2, so
    // the memory cache stays as it is next to a custom HybridCache.
    internal static bool KeepsMemoryL2(IServiceCollection s)
    {
        var dist = LastIndex(s, typeof(IDistributedCache));
        var h = HybridIndex(s);
        return dist >= 0 && s[dist].ImplementationType == typeof(MemoryDistributedCache) && h >= 0 && !IsStockHybrid(s[h]);
    }

    internal static bool IsStockHybrid(ServiceDescriptor d) =>
        d.ImplementationType?.FullName == "Microsoft.Extensions.Caching.Hybrid.Internal.DefaultHybridCache";

    // Decided on first resolve, once options are bound. With the dashboard off (production, or
    // CaptureCache = false) the app gets its own cache back instead of a wrapper. Without a web
    // host there's nothing to ask, so it wraps.
    private static bool CaptureOff(IServiceProvider sp)
    {
        var env = sp.GetService<IWebHostEnvironment>();
        var cfg = sp.GetService<IOptions<DebugConfiguration>>()?.Value;
        return env is not null && cfg is not null && !(cfg.CaptureCache && DebugDashboardAccess.IsActive(cfg, env));
    }

    // by name, since net8 has no HybridCache type to compile against
    internal static int HybridIndex(IServiceCollection s)
    {
        for (var i = s.Count - 1; i >= 0; i--)
            if (!s[i].IsKeyedService && s[i].ServiceType.FullName == HybridCacheTypeName) return i;
        return -1;
    }

    private static void WrapHybrid(IServiceCollection services)
    {
#if NET9_0_OR_GREATER
        var i = LastIndex(services, typeof(HybridCache));
        // a stock AddHybridCache is rebuilt on top of the unwrapped caches, a custom one is
        // wrapped as it is and relies on the Quiet flag
        Wrap(services, typeof(HybridCache), (inner, owns, sp) =>
            new DebugHybridCache((HybridCache)inner, sp.GetRequiredService<CacheRecorder>(), owns),
            facade: i >= 0 && IsStockHybrid(services[i]));
#else
        // No HybridCache type to decorate here. The stock service is still rebuilt on the
        // unwrapped caches so wrapping the other two doesn't change how it behaves.
        var i = HybridIndex(services);
        if (i >= 0 && IsStockHybrid(services[i]))
            Wrap(services, services[i].ServiceType, (inner, _, _) => inner, facade: true);
#endif
    }

    internal static int LastIndex(IServiceCollection s, Type? t)
    {
        if (t is null) return -1;
        for (var i = s.Count - 1; i >= 0; i--)
            if (s[i].ServiceType == t && !s[i].IsKeyedService) return i;
        return -1;
    }

    internal static bool IsWrapped(ServiceDescriptor d) => d.ImplementationFactory?.Target is Marker;

    private static void Wrap(IServiceCollection services, Type type, Func<object, bool, IServiceProvider, object> wrap,
        bool facade = false)
    {
        var i = LastIndex(services, type);
        if (i < 0 || IsWrapped(services[i])) return;

        var d = services[i];
        Func<IServiceProvider, object> plain, make;
        var owns = true;

        if (d.ImplementationInstance is { } inst) { plain = _ => inst; owns = false; }
        else if (d.ImplementationFactory is { } f) plain = f;
        else if (d.ImplementationType is { } it) plain = sp => ActivatorUtilities.CreateInstance(sp, it);
        else return;
        make = facade ? sp => ActivatorUtilities.CreateInstance(new RawProvider(sp), d.ImplementationType!) : plain;

        var o = owns;
        services[i] = new ServiceDescriptor(type, new Marker(sp => CaptureOff(sp) ? plain(sp) : wrap(make(sp), o, sp)).Create, d.Lifetime);
    }

    private sealed class Marker(Func<IServiceProvider, object> create)
    {
        public object Create(IServiceProvider sp) => create(sp);
    }
}

// What the stock HybridCache is built from: the same container, except IMemoryCache and
// IDistributedCache come back unwrapped. That keeps its own L1/L2 type checks passing and
// its internal calls out of the capture.
internal sealed class RawProvider(IServiceProvider sp) : IServiceProvider
{
    public object? GetService(Type t)
    {
        if (t == typeof(IServiceProvider)) return this;
        var o = sp.GetService(t);
        return o switch
        {
            DebugMemoryCache m when t == typeof(IMemoryCache) => m.Inner,
            DebugDistributedCache d when t == typeof(IDistributedCache) => d.Inner,
            _ => o,
        };
    }
}
