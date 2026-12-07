using System.Diagnostics;
using System.Diagnostics.Tracing;
using Autofac.Extensions.DependencyInjection;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AspNetDebugDashboard.Tests;

// A request scope without a web host: what DebugRequestMiddleware sets up, minus the pipeline.
internal sealed class CacheReq : IDisposable
{
    private readonly DebugContext _ctx;
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public CacheReq(DebugContext ctx)
    {
        _ctx = ctx;
        ctx.StartRequest(Id, new RequestEntry { Id = Id });
        DebugContext.Current.Value = new RequestScope(Id, null) { StartTimestamp = Stopwatch.GetTimestamp() };
    }

    public List<CacheEntry> Done() => _ctx.CompleteRequest(Id)!.CacheOperations;

    public void Dispose() => DebugContext.Current.Value = null;
}

internal static class CacheKit
{
    public static IServiceProvider Build(Action<IServiceCollection> setup, bool autofac = false, Action<DebugConfiguration>? config = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<DebugContext>();
        s.Configure<DebugConfiguration>(c => config?.Invoke(c));
        setup(s);
        if (!autofac) return s.BuildServiceProvider();
        var f = new AutofacServiceProviderFactory();
        return f.CreateServiceProvider(f.CreateBuilder(s));
    }

    public static DebugContext Ctx(this IServiceProvider sp) => sp.GetRequiredService<DebugContext>();
}

// Counts the HybridCache EventSource's distributed-cache events, which only fire when its
// L2 is in use: DistributedCacheGet/Hit/Miss (3-5) and DistributedCacheWrite (11).
internal sealed class HybridL2Events : EventListener
{
    private int _l2;
    public int L2 => _l2;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Extensions-HybridCache") EnableEvents(source, EventLevel.Verbose);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventId is 3 or 4 or 5 or 11) Interlocked.Increment(ref _l2);
    }
}

// A distributed cache that isn't a MemoryDistributedCache, so HybridCache and FusionCache treat it as a real L2
internal sealed class DictL2 : Microsoft.Extensions.Caching.Distributed.IDistributedCache
{
    private readonly Dictionary<string, byte[]> _d = new();
    public byte[]? Get(string key) { lock (_d) return _d.GetValueOrDefault(key); }
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
    public void Set(string key, byte[] value, Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions options) { lock (_d) _d[key] = value; }
    public Task SetAsync(string key, byte[] value, Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions options, CancellationToken token = default) { Set(key, value, options); return Task.CompletedTask; }
    public void Refresh(string key) { }
    public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
    public void Remove(string key) { lock (_d) _d.Remove(key); }
    public Task RemoveAsync(string key, CancellationToken token = default) { Remove(key); return Task.CompletedTask; }
}

// Needs a real Redis: CI starts one and sets REDIS_CONNECTION.
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REDIS_CONNECTION")))
            Skip = "REDIS_CONNECTION not set";
    }
}
