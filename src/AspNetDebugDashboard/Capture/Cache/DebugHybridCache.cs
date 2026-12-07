#if NET9_0_OR_GREATER
using Microsoft.Extensions.Caching.Hybrid;

namespace AspNetDebugDashboard.Capture.Cache;

// Only the four abstract members are overridden: the span, interpolated and IEnumerable
// overloads are virtual and route into them.
internal sealed class DebugHybridCache(HybridCache inner, CacheRecorder rec, bool owns) : HybridCache, IDisposable, IAsyncDisposable
{
    public HybridCache Inner => inner;

    private sealed class Ran { public bool Value; }

    private sealed class FactoryCall<TState, T>(TState state, Func<TState, CancellationToken, ValueTask<T>> factory, Ran ran, ExecutionContext? ec)
    {
        private ValueTask<T> _task;
        private CancellationToken _ct;

        public ValueTask<T> Invoke(CancellationToken ct)
        {
            ran.Value = true;
            if (ec is null) return factory(state, ct);
            _ct = ct;
            // the factory's continuations keep the context it started in
            ExecutionContext.Run(ec, static o => ((FactoryCall<TState, T>)o!).Run(), this);
            return _task;
        }

        private void Run() => _task = factory(state, _ct);
    }

    public override async ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state,
        Func<TState, CancellationToken, ValueTask<T>> factory, HybridCacheEntryOptions? options = null,
        IEnumerable<string>? tags = null, CancellationToken cancellationToken = default)
    {
        var m = rec.Begin();
        if (!m.IsActive) return await inner.GetOrCreateAsync(key, state, factory, options, tags, cancellationToken).ConfigureAwait(false);

        var ran = new Ran();
        // HybridCache runs the factory on a work item that doesn't carry the caller's
        // ExecutionContext, so the SQL, logs and HTTP calls inside it would lose their request.
        // Captured before Quiet goes on, so the factory's own cache calls are recorded too.
        var call = new FactoryCall<TState, T>(state, factory, ran, ExecutionContext.Capture());
        var prev = CacheRecorder.Quiet.Value;
        CacheRecorder.Quiet.Value = CacheRecorder.Hidden;
        try
        {
            var r = await inner.GetOrCreateAsync(key, call, static (c, ct) => c.Invoke(ct),
                options, tags, cancellationToken).ConfigureAwait(false);
            CacheRecorder.Quiet.Value = prev;
            rec.End(m, "hybrid", null, "get-or-create", key, !ran.Value);
            return r;
        }
        catch (Exception ex)
        {
            CacheRecorder.Quiet.Value = prev;
            rec.End(m, "hybrid", null, "get-or-create", key, null, ex);
            throw;
        }
    }

    public override async ValueTask SetAsync<T>(string key, T value, HybridCacheEntryOptions? options = null,
        IEnumerable<string>? tags = null, CancellationToken cancellationToken = default)
    {
        var m = rec.Begin();
        if (!m.IsActive) { await inner.SetAsync(key, value, options, tags, cancellationToken).ConfigureAwait(false); return; }
        await Timed(m, "set", key, () => inner.SetAsync(key, value, options, tags, cancellationToken)).ConfigureAwait(false);
    }

    public override async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        var m = rec.Begin();
        if (!m.IsActive) { await inner.RemoveAsync(key, cancellationToken).ConfigureAwait(false); return; }
        await Timed(m, "remove", key, () => inner.RemoveAsync(key, cancellationToken)).ConfigureAwait(false);
    }

    public override async ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        var m = rec.Begin();
        if (!m.IsActive) { await inner.RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false); return; }
        await Timed(m, "remove-tag", tag, () => inner.RemoveByTagAsync(tag, cancellationToken)).ConfigureAwait(false);
    }

    private async ValueTask Timed(CacheMark m, string op, string key, Func<ValueTask> call)
    {
        var prev = CacheRecorder.Quiet.Value;
        CacheRecorder.Quiet.Value = CacheRecorder.Hidden;
        try
        {
            await call().ConfigureAwait(false);
            CacheRecorder.Quiet.Value = prev;
            rec.End(m, "hybrid", null, op, key, null);
        }
        catch (Exception ex)
        {
            CacheRecorder.Quiet.Value = prev;
            rec.End(m, "hybrid", null, op, key, null, ex);
            throw;
        }
    }

    public void Dispose()
    {
        if (owns && inner is IDisposable d) d.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (!owns) return;
        if (inner is IAsyncDisposable a) await a.DisposeAsync().ConfigureAwait(false);
        else if (inner is IDisposable d) d.Dispose();
    }
}
#endif
