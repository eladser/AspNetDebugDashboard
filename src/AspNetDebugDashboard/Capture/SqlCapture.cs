using System.Data.Common;
using System.Runtime.CompilerServices;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.Extensions.Logging;

namespace AspNetDebugDashboard.Capture;

// What the three SQL capture paths share: the EF interceptor, the SqlClient listener and
// connections wrapped with WithDebugDashboard(). Each command is recorded by exactly one
// of them; the first to see it claims it.
internal static class SqlCapture
{
    private static readonly ConditionalWeakTable<DbCommand, object> Claimed = new();
    private static readonly object Mark = new();
    private static Sink? _sink;

    // Claims only matter once something else could record the same command (the SqlClient
    // listener, or a wrapped connection under EF), so until then EF's commands skip the table.
    internal static volatile bool Active;

    internal static void Claim(DbCommand command)
    {
        if (Active) Claimed.AddOrUpdate(command, Mark);
    }

    internal static bool IsClaimed(DbCommand command) => Claimed.TryGetValue(command, out _);

    // Commands EF (or a wrapped connection) is running right now in a request. Npgsql and
    // MySqlConnector report through activities that carry no command to claim, so the
    // activity observer skips anything that starts while this is above zero.
    private static readonly ConditionalWeakTable<RequestScope, Flight> Flights = new();

    private sealed class Flight { public int N; }

    internal static void Enter(RequestScope? scope)
    {
        if (scope is null || !Active) return;
        var f = Flights.GetValue(scope, _ => new Flight());
        Interlocked.Increment(ref f.N);
    }

    internal static void Leave(RequestScope? scope)
    {
        if (scope is null || !Flights.TryGetValue(scope, out var f)) return;
        int n;
        do n = f.N; while (n > 0 && Interlocked.CompareExchange(ref f.N, n - 1, n) != n);
    }

    internal static bool InFlight(RequestScope scope) => Flights.TryGetValue(scope, out var f) && f.N > 0;

    // EF's Executed/Failed/Canceled callbacks can't be trusted to see the same ambient scope
    // as Executing did, so the scope a command entered under is kept with the command, and a
    // second Leave for it finds nothing instead of taking another command's count.
    private static readonly ConditionalWeakTable<DbCommand, RequestScope> Entered = new();

    internal static void Enter(DbCommand command)
    {
        var scope = DebugContext.Current.Value;
        if (scope is null || !Active) return;
        Entered.AddOrUpdate(command, scope);
        Enter(scope);
    }

    internal static void Leave(DbCommand command)
    {
        if (Entered.TryGetValue(command, out var scope) && Entered.Remove(command)) Leave(scope);
    }

    // Wired by UseDebugDashboard when the dashboard is active, for the static
    // WithDebugDashboard() extension, which has no service provider to ask.
    internal static Sink? Current => _sink;

    internal static Sink Attach(IDebugStorage storage, DebugContext context, DebugConfiguration config, ILogger? logger)
    {
        Active = true;
        return _sink = new Sink(storage, context, config, logger);
    }

    internal static void Detach() => _sink = null;

    // a host shutting down only takes its own sink with it
    internal static void Detach(Sink sink) => Interlocked.CompareExchange(ref _sink, null, sink);

    internal sealed record Sink(IDebugStorage Storage, DebugContext Context, DebugConfiguration Config, ILogger? Logger);

    internal static Dictionary<string, object> Parameters(DbCommand command)
    {
        var parameters = new Dictionary<string, object>();
        foreach (DbParameter p in command.Parameters)
        {
            parameters[p.ParameterName] = p.Value == null || p.Value == DBNull.Value ? "NULL" : p.Value;
        }
        return parameters;
    }

    // startOffset is ms from the start of the request when the command began, null outside one
    internal static SqlQueryEntry Entry(DebugConfiguration config, string? requestId, string text,
        Dictionary<string, object> parameters, TimeSpan duration, double? startOffset,
        bool success, string? error, int? rowsAffected, string? database)
    {
        var ms = (long)duration.TotalMilliseconds;
        return new SqlQueryEntry
        {
            Query = text,
            Parameters = parameters,
            ExecutionTimeMs = ms,
            DurationMs = DebugContext.RoundMs(duration.TotalMilliseconds),
            StartOffsetMs = startOffset is double o ? DebugContext.RoundMs(o) : null,
            RowsAffected = rowsAffected ?? 0,
            RequestId = requestId ?? string.Empty,
            Database = database,
            IsSuccessful = success,
            Error = error,
            IsSlowQuery = ms >= config.SlowQueryThresholdMs,
        };
    }

    // Attach synchronously so the entry is on the request before it completes; the
    // storage write runs in the background and never holds up the app's command.
    internal static void Record(SqlQueryEntry entry, DebugContext? context, IDebugStorage storage, ILogger? logger, bool emit)
    {
        if (!string.IsNullOrEmpty(entry.RequestId))
        {
            context?.AddSqlQuery(entry.RequestId, entry);
        }

        _ = Task.Run(() => StoreAsync(storage, logger, emit, entry));
    }

    private static async Task StoreAsync(IDebugStorage storage, ILogger? logger, bool emit, SqlQueryEntry entry)
    {
        try
        {
            await storage.StoreSqlQueryAsync(entry);

            if (emit) DebugTelemetry.RecordQuery(entry);
        }
        catch (Exception ex)
        {
            // a failure to record a query must never take the app down with it
            try { logger?.LogWarning(ex, "Could not store SQL query"); }
            catch { }
        }
    }
}
