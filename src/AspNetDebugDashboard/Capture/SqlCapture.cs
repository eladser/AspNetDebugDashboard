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

    internal static void Claim(DbCommand command) => Claimed.AddOrUpdate(command, Mark);

    internal static bool IsClaimed(DbCommand command) => Claimed.TryGetValue(command, out _);

    // Wired by UseDebugDashboard when the dashboard is active, for the static
    // WithDebugDashboard() extension, which has no service provider to ask.
    internal static Sink? Current => _sink;

    internal static void Attach(IDebugStorage storage, DebugContext context, DebugConfiguration config, ILogger? logger)
        => _sink = new Sink(storage, context, config, logger);

    internal static void Detach() => _sink = null;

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
