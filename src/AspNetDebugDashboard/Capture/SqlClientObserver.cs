using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AspNetDebugDashboard.Capture;

// Listens to SqlClient's "SqlClientDiagnosticListener", which fires for every command run
// on a SqlConnection in the process: Dapper, raw ADO.NET, and EF Core too (EF's are
// claimed by the interceptor first and skipped here). Event names carry the package's
// namespace (Microsoft.Data.SqlClient.WriteCommandBefore, System.Data.SqlClient.*), so
// they're matched on the suffix. Payloads are read by key, since SqlClient 6 sends typed
// payloads that are lists of key/value pairs, and by reflection for the older anonymous
// ones, so nothing here references SqlClient itself.
public sealed class SqlClientObserver : IHostedService, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    internal const string ListenerName = "SqlClientDiagnosticListener";

    private readonly IServiceProvider _serviceProvider;
    private readonly DebugContext _debugContext;
    private readonly IOptions<DebugConfiguration> _config;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<SqlClientObserver>? _logger;

    // keyed by the command: a SqlCommand runs one thing at a time, and an entry for a
    // command whose After never fires goes away with the command. Per instance, since two
    // hosts in one process (tests, WebApplicationFactory) each get every event.
    private readonly ConditionalWeakTable<DbCommand, Pending> _inFlight = new();
    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Props = new();

    private readonly object _gate = new();
    private IDisposable? _allListenersSubscription;
    private readonly List<IDisposable> _listenerSubscriptions = new();

    public SqlClientObserver(IServiceProvider serviceProvider, DebugContext debugContext,
        IOptions<DebugConfiguration> config, IWebHostEnvironment env, ILogger<SqlClientObserver>? logger = null)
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
        _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _allListenersSubscription?.Dispose();

        IDisposable[] subs;
        lock (_gate)
        {
            subs = _listenerSubscriptions.ToArray();
            _listenerSubscriptions.Clear();
        }
        foreach (var sub in subs) sub.Dispose();

        return Task.CompletedTask;
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name == ListenerName)
        {
            var sub = listener.Subscribe(this);
            lock (_gate) _listenerSubscriptions.Add(sub);
        }
    }

    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> ev)
    {
        try
        {
            if (ev.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal))
                OnBefore(ev.Value);
            else if (ev.Key.EndsWith("WriteCommandAfter", StringComparison.Ordinal))
                OnDone(ev.Value, null);
            else if (ev.Key.EndsWith("WriteCommandError", StringComparison.Ordinal))
                OnDone(ev.Value, Get(ev.Value, "Exception") as Exception ?? new Exception("command failed"));
        }
        catch
        {
            // capture must never take the app's command down with it
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }

    // Before fires on the caller's flow, so the request scope is still there. The text
    // and parameters are copied now; the command can be changed and run again later.
    private void OnBefore(object? payload)
    {
        if (Get(payload, "Command") is not DbCommand command || SqlCapture.IsClaimed(command)) return;

        // a request another host in the process is serving is that host's to record
        var scope = DebugContext.Current.Value;
        if (scope is not null && _debugContext.GetActiveRequest(scope.RequestId) is null) return;

        _inFlight.AddOrUpdate(command, new Pending(
            Stopwatch.GetTimestamp(), scope?.RequestId, _debugContext.OffsetMs(scope),
            command.CommandText, SqlCapture.Parameters(command), command.Connection?.Database));
    }

    private void OnDone(object? payload, Exception? error)
    {
        if (Get(payload, "Command") is not DbCommand command) return;
        if (!_inFlight.TryGetValue(command, out var p)) return;
        _inFlight.Remove(command);

        var duration = Stopwatch.GetElapsedTime(p.Start);
        var config = _config.Value;
        var entry = SqlCapture.Entry(config, p.RequestId, p.Text, p.Parameters, duration, p.Offset,
            error is null, error?.Message, null, p.Database);

        SqlCapture.Record(entry, _debugContext, _serviceProvider.GetRequiredService<IDebugStorage>(), _logger, config.EmitActivities);
    }

    internal static object? Get(object? payload, string key)
    {
        switch (payload)
        {
            case null:
                return null;
            case IEnumerable<KeyValuePair<string, object>> pairs:
                foreach (var kv in pairs)
                    if (kv.Key == key) return kv.Value;
                return null;
        }
        var prop = Props.GetOrAdd((payload.GetType(), key),
            k => k.Item1.GetProperty(k.Item2, BindingFlags.Public | BindingFlags.Instance));
        return prop?.GetValue(payload);
    }

    private sealed record Pending(long Start, string? RequestId, double? Offset, string Text,
        Dictionary<string, object> Parameters, string? Database);
}
