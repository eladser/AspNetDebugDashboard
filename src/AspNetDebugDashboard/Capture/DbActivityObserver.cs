using System.Diagnostics;
using System.Runtime.CompilerServices;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AspNetDebugDashboard.Capture;

// Npgsql and MySqlConnector report each command as an Activity on their own ActivitySource.
// There's no DbCommand and no parameters in it, only the text, so this records what ran and
// how long it took; WithDebugDashboard() is still the way to get parameter values. The span
// ends when the reader is disposed, so the duration includes reading the rows.
public sealed class DbActivityObserver : IHostedService
{
    private static readonly string[] Sources = ["Npgsql", "MySqlConnector"];

    private readonly IServiceProvider _serviceProvider;
    private readonly DebugContext _debugContext;
    private readonly IOptions<DebugConfiguration> _config;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<DbActivityObserver>? _logger;

    // per instance, since two hosts in one process each get every activity
    private readonly ConditionalWeakTable<Activity, Pending> _inFlight = new();
    private ActivityListener? _listener;

    public DbActivityObserver(IServiceProvider serviceProvider, DebugContext debugContext,
        IOptions<DebugConfiguration> config, IWebHostEnvironment env, ILogger<DbActivityObserver>? logger = null)
    {
        _serviceProvider = serviceProvider;
        _debugContext = debugContext;
        _config = config;
        _env = env;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var config = _config.Value;
        if (!DebugDashboardAccess.IsActive(config, _env) || !config.LogSqlQueries || !config.CaptureAdoNet)
            return Task.CompletedTask;

        SqlCapture.Active = true;
        _listener = new ActivityListener
        {
            ShouldListenTo = src => Array.IndexOf(Sources, src.Name) >= 0,
            // AllData, not AllDataAndRecorded: the activity gets created for us, but the
            // app's own OpenTelemetry export doesn't start picking it up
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

    // Only ask for the span when it would be recorded: in a request this host serves, with no
    // EF command of its own running. Everything else (background work, EF's commands) is left
    // exactly as it was without this listener.
    internal ActivitySamplingResult Sample()
    {
        var scope = DebugContext.Current.Value;
        return scope is not null && _debugContext.GetActiveRequest(scope.RequestId) is not null && !SqlCapture.InFlight(scope)
            ? ActivitySamplingResult.AllData
            : ActivitySamplingResult.None;
    }

    // Runs on the caller's flow, so the request scope is still there. The text tag may not
    // be set yet (providers add it after the span starts), so it's read again at the end.
    private void OnStarted(Activity activity)
    {
        try
        {
            var scope = DebugContext.Current.Value;
            if (scope is null || _debugContext.GetActiveRequest(scope.RequestId) is null) return;

            // EF is running a command in this request and records that one itself. A Dapper
            // query running at the same time as an EF one in the same request is skipped too.
            if (SqlCapture.InFlight(scope)) return;

            _inFlight.AddOrUpdate(activity, new Pending(scope.RequestId, _debugContext.OffsetMs(scope)));
        }
        catch (Exception ex)
        {
            // capture must never take the app's command down with it
            _logger?.LogDebug(ex, "Could not track a database span");
        }
    }

    private void OnStopped(Activity activity)
    {
        try
        {
            if (!_inFlight.TryGetValue(activity, out var p)) return;
            _inFlight.Remove(activity);

            // connection and other spans from the same sources carry no command text
            var text = Tag(activity, "db.query.text") ?? Tag(activity, "db.statement");
            if (string.IsNullOrEmpty(text)) return;

            var failed = activity.Status == ActivityStatusCode.Error;
            var error = failed
                ? activity.StatusDescription ?? Tag(activity, "error.type") ?? "command failed"
                : null;
            var db = Tag(activity, "db.namespace") ?? Tag(activity, "db.name");

            var config = _config.Value;
            var entry = SqlCapture.Entry(config, p.RequestId, text, new Dictionary<string, object>(),
                activity.Duration, p.Offset, !failed, error, null, db);

            SqlCapture.Record(entry, _debugContext, _serviceProvider.GetRequiredService<IDebugStorage>(), _logger, config.EmitActivities);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not record a database span");
        }
    }

    private static string? Tag(Activity a, string key) => a.GetTagItem(key)?.ToString();

    private sealed record Pending(string RequestId, double? Offset);
}
