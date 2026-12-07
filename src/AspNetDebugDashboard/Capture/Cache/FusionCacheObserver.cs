using System.Diagnostics;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AspNetDebugDashboard.Capture.Cache;

// FusionCache reports each operation as an Activity, so there's nothing to wrap and no setup
// call. The listener costs nothing when FusionCache isn't in the app: the source never exists.
internal sealed class FusionCacheObserver : IHostedService
{
    private const string Source = "ZiggyCreatures.Caching.Fusion";
    private const string Factory = "execute factory";
    private const string Prefix = "__fc:";

    private readonly CacheRecorder _rec;
    private readonly DebugContext _context;
    private readonly IOptions<DebugConfiguration> _config;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<FusionCacheObserver>? _logger;
    private ActivityListener? _listener;

    public FusionCacheObserver(CacheRecorder rec, DebugContext context, IOptions<DebugConfiguration> config,
        IWebHostEnvironment env, ILogger<FusionCacheObserver>? logger = null)
    {
        _rec = rec;
        _context = context;
        _config = config;
        _env = env;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var config = _config.Value;
        if (!DebugDashboardAccess.IsActive(config, _env) || !config.CaptureCache) return Task.CompletedTask;

        _listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == Source,
            // AllData, not AllDataAndRecorded: the app's own OpenTelemetry export is left alone
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Sample(),
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => Sample(),
            ActivityStarted = OnStarted,
            ActivityStopped = OnStopped,
        };
        ActivitySource.AddActivityListener(_listener);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _listener?.Dispose();
        _listener = null;
        return Task.CompletedTask;
    }

    private ActivitySamplingResult Sample()
    {
        var scope = DebugContext.Current.Value;
        return scope is not null && _rec.Active(scope) ? ActivitySamplingResult.AllData : ActivitySamplingResult.None;
    }

    private static string? Op(string name) => name switch
    {
        "get or set from cache" => "get-or-create",
        "get from cache" => "get",
        "set to cache" => "set",
        "remove from cache" => "remove",
        _ => null,
    };

    // Fusion's own L2 goes through the DI IDistributedCache, which would show up a second time
    // next to the fusion entry. Quiet hides it, except inside the app's factory.
    private void OnStarted(Activity a)
    {
        try
        {
            var scope = DebugContext.Current.Value;
            if (scope is null) return;

            if (a.OperationName == Factory)
            {
                var flag = CacheRecorder.Quiet.Value;
                a.SetCustomProperty("dd", new State(flag, 0, null));
                if (flag is not null) flag.On = false;
            }
            else if (Op(a.OperationName) is not null)
            {
                a.SetCustomProperty("dd", new State(CacheRecorder.Quiet.Value, Stopwatch.GetTimestamp(), scope));
                CacheRecorder.Quiet.Value = new QuietFlag { On = true };
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not track a FusionCache span");
        }
    }

    private void OnStopped(Activity a)
    {
        try
        {
            if (a.GetCustomProperty("dd") is not State s) return;
            if (s.Scope is null)
            {
                // the factory span: Fusion's own calls are quiet again
                if (s.Flag is not null) s.Flag.On = true;
                return;
            }
            CacheRecorder.Quiet.Value = s.Flag;

            var key = a.GetTagItem("fusioncache.operation.key")?.ToString();
            if (string.IsNullOrEmpty(key) || key.StartsWith(Prefix, StringComparison.Ordinal)) return;

            var op = Op(a.OperationName)!;
            var failed = a.Status == ActivityStatusCode.Error;
            _rec.Add(s.Scope, new CacheEntry
            {
                Cache = "fusion",
                Provider = a.GetTagItem("fusioncache.cache.name")?.ToString(),
                Operation = op,
                Key = key,
                Hit = op is "get" or "get-or-create" && bool.TryParse(a.GetTagItem("fusioncache.hit")?.ToString(), out var hit) ? hit : null,
                DurationMs = DebugContext.RoundMs(a.Duration.TotalMilliseconds),
                StartOffsetMs = _rec.OffsetMs(s.Scope, s.Start),
                Error = failed ? a.StatusDescription ?? a.GetTagItem("error.type")?.ToString() ?? "operation failed" : null,
            });
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not record a FusionCache span");
        }
    }

    // Flag is the factory's enclosing operation flag for a factory span, and the flag that was
    // current before the operation started for an operation span
    private sealed record State(QuietFlag? Flag, long Start, RequestScope? Scope);
}
