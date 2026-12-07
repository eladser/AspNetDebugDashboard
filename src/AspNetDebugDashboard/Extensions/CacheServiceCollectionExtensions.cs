using AspNetDebugDashboard.Capture.Cache;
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
    // MemoryDistributedCache (the one MVC registers). A wrapper would make it use that as a
    // real L2, so it stays as it is while a HybridCache is registered.
    internal static bool KeepsMemoryL2(IServiceCollection s)
    {
        var dist = LastIndex(s, typeof(IDistributedCache));
        return dist >= 0 && s[dist].ImplementationType == typeof(MemoryDistributedCache) && HybridIndex(s) >= 0;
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
            facade: i >= 0 && services[i].ImplementationType is not null);
#else
        // No HybridCache type to decorate here. The service is still rebuilt on the unwrapped
        // caches so wrapping the other two doesn't change how it behaves.
        var t = services.LastOrDefault(d => !d.IsKeyedService && d.ServiceType.FullName == HybridCacheTypeName)?.ServiceType;
        if (t is not null) Wrap(services, t, (inner, _, _) => inner, facade: true, facadeOnly: true);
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
        bool facade = false, bool facadeOnly = false)
    {
        var i = LastIndex(services, type);
        if (i < 0 || IsWrapped(services[i])) return;

        var d = services[i];
        Func<IServiceProvider, object> make;
        var owns = true;
        if (facadeOnly && d.ImplementationType is null) return;

        if (d.ImplementationInstance is { } inst) { make = _ => inst; owns = false; }
        else if (d.ImplementationFactory is { } f) make = f;
        else if (d.ImplementationType is { } it)
            make = facade ? sp => ActivatorUtilities.CreateInstance(new RawProvider(sp), it) : sp => ActivatorUtilities.CreateInstance(sp, it);
        else return;

        var o = owns;
        services[i] = new ServiceDescriptor(type, new Marker(sp => wrap(make(sp), o, sp)).Create, d.Lifetime);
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
