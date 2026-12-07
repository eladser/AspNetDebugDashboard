using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace AspNetDebugDashboard.Capture.Cache;

internal sealed class DebugMemoryCache(IMemoryCache inner, CacheRecorder rec, bool owns) : IMemoryCache
{
    public IMemoryCache Inner => inner;

    // Non-string keys are EF Core's own model and query caches, which would drown out the app's.
    public bool TryGetValue(object key, out object? value)
    {
        if (key is not string k) return inner.TryGetValue(key, out value);
        var m = rec.Begin();
        if (!m.IsActive) return inner.TryGetValue(key, out value);
        try
        {
            var hit = inner.TryGetValue(key, out value);
            rec.End(m, "memory", "memory", "get", k, hit);
            return hit;
        }
        catch (Exception ex)
        {
            rec.End(m, "memory", "memory", "get", k, null, ex);
            throw;
        }
    }

    public ICacheEntry CreateEntry(object key) =>
        key is string ? new Entry(inner.CreateEntry(key), rec) : inner.CreateEntry(key);

    public void Remove(object key)
    {
        if (key is not string k) { inner.Remove(key); return; }
        var m = rec.Begin();
        if (!m.IsActive) { inner.Remove(key); return; }
        try
        {
            inner.Remove(key);
            rec.End(m, "memory", "memory", "remove", k, null);
        }
        catch (Exception ex)
        {
            rec.End(m, "memory", "memory", "remove", k, null, ex);
            throw;
        }
    }

    public MemoryCacheStatistics? GetCurrentStatistics() => inner.GetCurrentStatistics();

    public void Dispose()
    {
        if (owns) inner.Dispose();
    }

    // A Set is only committed when the entry is disposed, so that's what gets timed.
    private sealed class Entry(ICacheEntry entry, CacheRecorder rec) : ICacheEntry
    {
        public object Key => entry.Key;
        public object? Value { get => entry.Value; set => entry.Value = value; }
        public DateTimeOffset? AbsoluteExpiration { get => entry.AbsoluteExpiration; set => entry.AbsoluteExpiration = value; }
        public TimeSpan? AbsoluteExpirationRelativeToNow { get => entry.AbsoluteExpirationRelativeToNow; set => entry.AbsoluteExpirationRelativeToNow = value; }
        public TimeSpan? SlidingExpiration { get => entry.SlidingExpiration; set => entry.SlidingExpiration = value; }
        public IList<IChangeToken> ExpirationTokens => entry.ExpirationTokens;
        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => entry.PostEvictionCallbacks;
        public CacheItemPriority Priority { get => entry.Priority; set => entry.Priority = value; }
        public long? Size { get => entry.Size; set => entry.Size = value; }

        public void Dispose()
        {
            var m = rec.Begin();
            if (!m.IsActive) { entry.Dispose(); return; }
            var key = (string)entry.Key;
            try
            {
                entry.Dispose();
                rec.End(m, "memory", "memory", "set", key, null);
            }
            catch (Exception ex)
            {
                rec.End(m, "memory", "memory", "set", key, null, ex);
                throw;
            }
        }
    }
}
