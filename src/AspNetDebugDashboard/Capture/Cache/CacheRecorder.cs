using System.Diagnostics;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AspNetDebugDashboard.Capture.Cache;

internal readonly struct CacheMark(long ts, RequestScope? scope)
{
    public long Timestamp { get; } = ts;
    public RequestScope? Scope { get; } = scope;
    public bool IsActive => Scope is not null;
}

// What every cache decorator reports through. Begin() is the only thing that runs on the
// app's hot path outside a request, and it bails out on an AsyncLocal read before anything
// is allocated or timestamped.
internal sealed class CacheRecorder
{
    private const int MaxKey = 200;

    // Set while a HybridCache or FusionCache call is in flight, so the L1/L2 calls they make
    // on the DI caches aren't recorded a second time. Their user factories turn it back off.
    internal static readonly AsyncLocal<QuietFlag?> Quiet = new();

    // never mutated, for the decorators that set and restore it within one call
    internal static readonly QuietFlag Hidden = new() { On = true };

    internal static bool IsQuiet => Quiet.Value is { On: true };

    private readonly DebugContext? _context;
    private readonly IOptions<DebugConfiguration>? _config;

    public CacheRecorder(IServiceProvider sp)
    {
        _context = sp.GetService<DebugContext>();
        _config = sp.GetService<IOptions<DebugConfiguration>>();
    }

    public bool Active(RequestScope scope) =>
        _context is not null && _config?.Value.CaptureCache == true && _context.GetActiveRequest(scope.RequestId) is not null;

    public CacheMark Begin()
    {
        var scope = DebugContext.Current.Value;
        if (scope is null || IsQuiet || !Active(scope)) return default;
        return new CacheMark(Stopwatch.GetTimestamp(), scope);
    }

    public void End(in CacheMark mark, string cache, string? provider, string op, string key, bool? hit, Exception? error = null)
    {
        if (mark.Scope is not { } scope) return;
        var now = Stopwatch.GetTimestamp();
        Add(scope, new CacheEntry
        {
            Cache = cache,
            Provider = provider,
            Operation = op,
            Key = key,
            Hit = hit,
            DurationMs = DebugContext.RoundMs(Stopwatch.GetElapsedTime(mark.Timestamp, now).TotalMilliseconds),
            StartOffsetMs = _context!.OffsetMs(scope, mark.Timestamp),
            Error = error is null ? null : Trim($"{error.GetType().Name}: {error.Message}"),
        });
    }

    public void Add(RequestScope scope, CacheEntry entry)
    {
        if (_context is null) return;
        entry.Type = "cache";
        entry.RequestId = scope.RequestId;
        entry.Key = Trim(entry.Key);
        _context.AddCache(scope.RequestId, entry, _config?.Value.MaxCacheEntriesPerRequest ?? 500);
    }

    internal double? OffsetMs(RequestScope scope, long timestamp) => _context?.OffsetMs(scope, timestamp);

    private static string Trim(string s) => s.Length > MaxKey ? s[..MaxKey] : s;
}

// A reference, so a flag flipped in a nested async call (FusionCache starts and stops its
// factory span in different frames) is seen by the frame that called it.
internal sealed class QuietFlag
{
    public volatile bool On;
}
