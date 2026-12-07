using System.Buffers;
using Microsoft.Extensions.Caching.Distributed;

namespace AspNetDebugDashboard.Capture.Cache;

internal class DebugDistributedCache : IDistributedCache, IDisposable, IAsyncDisposable
{
    private readonly bool _owns;
    private readonly string _provider;
    protected readonly IDistributedCache _inner;
    protected readonly CacheRecorder _rec;

    public IDistributedCache Inner => _inner;

    public DebugDistributedCache(IDistributedCache inner, CacheRecorder rec, bool owns)
    {
        _inner = inner;
        _rec = rec;
        _owns = owns;
        _provider = ProviderName(inner);
    }

    public static IDistributedCache Create(IDistributedCache inner, CacheRecorder rec, bool owns)
    {
#if NET9_0_OR_GREATER
        if (inner is IBufferDistributedCache) return new Buffered(inner, rec, owns);
#endif
        return new DebugDistributedCache(inner, rec, owns);
    }

    internal static string ProviderName(IDistributedCache c)
    {
        var n = c.GetType().Name;
        if (n.StartsWith("Redis", StringComparison.Ordinal)) return "redis";
        if (n.Contains("SqlServer", StringComparison.Ordinal)) return "sqlserver";
        if (n.StartsWith("MemoryDistributed", StringComparison.Ordinal)) return "memory";
        return n;
    }

    protected T Run<T>(string op, string key, Func<T, bool?> hit, Func<T> call)
    {
        var m = _rec.Begin();
        if (!m.IsActive) return call();
        try
        {
            var r = call();
            _rec.End(m, "distributed", _provider, op, key, hit(r));
            return r;
        }
        catch (Exception ex)
        {
            _rec.End(m, "distributed", _provider, op, key, null, ex);
            throw;
        }
    }

    protected async ValueTask<T> RunAsync<T>(string op, string key, Func<T, bool?> hit, Func<ValueTask<T>> call)
    {
        var m = _rec.Begin();
        if (!m.IsActive) return await call().ConfigureAwait(false);
        try
        {
            var r = await call().ConfigureAwait(false);
            _rec.End(m, "distributed", _provider, op, key, hit(r));
            return r;
        }
        catch (Exception ex)
        {
            _rec.End(m, "distributed", _provider, op, key, null, ex);
            throw;
        }
    }

    public byte[]? Get(string key) => Run("get", key, r => (bool?)(r is not null), () => _inner.Get(key));

    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
        RunAsync("get", key, r => (bool?)(r is not null), () => new ValueTask<byte[]?>(_inner.GetAsync(key, token))).AsTask();

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
        Run<object?>("set", key, _ => null, () => { _inner.Set(key, value, options); return null; });

    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
        RunAsync<object?>("set", key, _ => null, async () => { await _inner.SetAsync(key, value, options, token).ConfigureAwait(false); return null; }).AsTask();

    // the session middleware refreshes on every request, which is noise
    public void Refresh(string key) => _inner.Refresh(key);

    public Task RefreshAsync(string key, CancellationToken token = default) => _inner.RefreshAsync(key, token);

    public void Remove(string key) =>
        Run<object?>("remove", key, _ => null, () => { _inner.Remove(key); return null; });

    public Task RemoveAsync(string key, CancellationToken token = default) =>
        RunAsync<object?>("remove", key, _ => null, async () => { await _inner.RemoveAsync(key, token).ConfigureAwait(false); return null; }).AsTask();

    public void Dispose()
    {
        if (_owns && _inner is IDisposable d) d.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_owns) return;
        if (_inner is IAsyncDisposable a) await a.DisposeAsync().ConfigureAwait(false);
        else if (_inner is IDisposable d) d.Dispose();
    }

#if NET9_0_OR_GREATER
    // Keeps the buffer path (what HybridCache uses) alive when the real cache has one
    private sealed class Buffered(IDistributedCache inner, CacheRecorder rec, bool owns)
        : DebugDistributedCache(inner, rec, owns), IBufferDistributedCache
    {
        private IBufferDistributedCache B => (IBufferDistributedCache)_inner;

        public bool TryGet(string key, IBufferWriter<byte> destination) =>
            Run("get", key, r => (bool?)r, () => B.TryGet(key, destination));

        public ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default) =>
            RunAsync("get", key, r => (bool?)r, () => B.TryGetAsync(key, destination, token));

        public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options) =>
            Run<object?>("set", key, _ => null, () => { B.Set(key, value, options); return null; });

        public ValueTask SetAsync(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
            new(RunAsync<object?>("set", key, _ => null, async () => { await B.SetAsync(key, value, options, token).ConfigureAwait(false); return null; }).AsTask());
    }
#endif
}
