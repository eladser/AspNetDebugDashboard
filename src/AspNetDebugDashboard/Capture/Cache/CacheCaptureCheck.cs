using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AspNetDebugDashboard.Capture.Cache;

// Keeps the collection AddDebugDashboardCache was called on, so the startup check can read
// the final descriptors without resolving (and constructing) any cache.
internal sealed class CacheCaptureState(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;
}

// Logs once when AddDebugDashboardCache ran before the app's cache registrations and a
// cache ended up unwrapped.
internal sealed class CacheCaptureCheck(CacheCaptureState state, IOptions<DebugConfiguration> config,
    IWebHostEnvironment env, ILogger<CacheCaptureCheck>? logger = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var cfg = config.Value;
        if (!DebugDashboardAccess.IsActive(cfg, env) || !cfg.CaptureCache) return Task.CompletedTask;

        var s = state.Services;
        var missed = new List<string>();
        Check(s, typeof(IMemoryCache), "IMemoryCache", missed);

        if (!CacheServiceCollectionExtensions.KeepsMemoryL2(s)) Check(s, typeof(IDistributedCache), "IDistributedCache", missed);

#if NET9_0_OR_GREATER
        Check(s, typeof(Microsoft.Extensions.Caching.Hybrid.HybridCache), "HybridCache", missed);
#endif

        if (missed.Count > 0)
        {
            logger?.LogWarning(
                "AddDebugDashboardCache() ran before the app's cache registrations, so {Caches} won't show in the dashboard. Call it after AddStackExchangeRedisCache, AddHybridCache and the other cache setup.",
                string.Join(", ", missed));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void Check(IServiceCollection s, Type type, string name, List<string> missed)
    {
        var i = CacheServiceCollectionExtensions.LastIndex(s, type);
        if (i >= 0 && !CacheServiceCollectionExtensions.IsWrapped(s[i])) missed.Add(name);
    }
}
